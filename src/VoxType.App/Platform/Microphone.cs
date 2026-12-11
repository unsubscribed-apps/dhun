using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoxType.Core.Audio;
using VoxType.Core.Settings;

namespace VoxType.App.Platform;

internal delegate void AudioChunkHandler(ReadOnlySpan<byte> pcm16);

/// <summary>
/// The microphone, shared by dictations, Voice check and the level meter, in the format Gemini expects (16 kHz mono 16-bit).
/// A cold Realtek array took 0.25 to 0.4 s to open and then sent near-silence for another 0.45 s, through WinMM and WASAPI
/// alike (probe, 2026-10-17): the first words of every dictation were lost. Kept open between dictations, it starts at once,
/// and the moment before the key press is still in memory to catch a word started with it. Audio only ever goes to a
/// listener; with nobody listening it lives a second in memory and is overwritten.
/// </summary>
internal sealed class Microphone : IDisposable
{
    public const int BytesPerSecond = 32_000;
    private const int RingBytes = BytesPerSecond; // the last second, for the moment before the key press
    private const double LiveDb = -85; // a cold device sends -97 dBFS while it warms up; real rooms are -80 and up

    /// <summary>"Only while you dictate" still gives a quick second try a warm start.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan AfterUse = TimeSpan.FromMinutes(10);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _opening = new(1, 1); // one device open at a time, and never inside _gate: it can take a while
    private readonly List<MicListener> _listeners = [];
    private readonly byte[] _ring = new byte[RingBytes];
    private readonly MMDeviceEnumerator? _enumerator;
    private readonly MMDeviceNotificationClient? _notifications;
    private int _ringEnd;
    private volatile int _ringLive; // bytes of real audio in the ring since the device woke up
    private volatile ICapture? _capture;
    private Timer? _closeTimer;
    private string _wantedId = "";
    private MicrophoneReady _readiness = MicrophoneReady.AfterUse;
    private bool _stale; // the open device is no longer the one wanted: closed when nobody is listening
    private bool _disposed;

    public Microphone()
    {
        try
        {
            // Following the Windows default means following its changes too: a headset plugged in while the mic is kept ready.
            _enumerator = new MMDeviceEnumerator();
            _notifications = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
            _notifications.DefaultDeviceChanged += (_, e) =>
            {
                if (e.Flow == DataFlow.Capture && e.Role == Role.Console) OnDefaultChanged();
            };
        }
        catch (Exception ex)
        {
            Log.Error("Can't watch for microphone changes", ex);
        }
    }

    /// <summary>Capture stopped with an error (a mic unplugged mid-dictation) while someone was listening. Raised off the UI thread.</summary>
    public event Action<string>? Failed;

    /// <summary>The device the stream is open on, for the log and Settings.</summary>
    public string? OpenDeviceName => _capture?.Name;

    /// <summary>Open and already sending real sound: a dictation starting now hears its first word. Never waits.</summary>
    public bool IsWarm => _capture is not null && _ringLive > 0;

    /// <summary>Active capture devices: endpoint ID (stable across reboots and replugs) and name.</summary>
    public static IReadOnlyList<(string Id, string Name)> Devices()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                .Select(device =>
                {
                    using (device) return (device.ID, device.FriendlyName);
                })
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Error("Could not list microphones", ex);
            return [];
        }
    }

    public void Configure(string deviceId, MicrophoneReady readiness)
    {
        ICapture? closed = null;
        lock (_gate)
        {
            var deviceChanged = !string.Equals(deviceId, _wantedId, StringComparison.Ordinal);
            _wantedId = deviceId;
            _readiness = readiness;
            if (deviceChanged && _listeners.Count > 0) _stale = true; // applied when this dictation or test is over
            else if (deviceChanged) closed = DetachLocked("microphone changed");
            if (_listeners.Count == 0) ScheduleCloseLocked();
        }
        Close(closed);
        if (readiness == MicrophoneReady.Always) WarmUp();
    }

    /// <summary>Open the stream ahead of the next dictation, off the calling thread.</summary>
    public void WarmUp() => _ = Task.Run(() =>
    {
        try
        {
            _opening.Wait();
            try
            {
                lock (_gate)
                {
                    if (_disposed || _capture is not null) return;
                }
                var capture = OpenCapture();
                lock (_gate)
                {
                    if (_disposed || _capture is not null)
                    {
                        Close(capture);
                        return;
                    }
                    AttachLocked(capture);
                    ScheduleCloseLocked();
                }
            }
            finally
            {
                _opening.Release();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Microphone warm-up failed", ex);
        }
    });

    /// <summary>
    /// Start receiving audio. Opens the device when it is closed, which blocks for a few hundred milliseconds, so call it off
    /// the UI thread. When the stream was already open, the last <paramref name="preRoll"/> arrives first.
    /// <paramref name="onLive"/> runs once, when real sound (not a waking device's silence) first reaches this listener.
    /// </summary>
    public MicListener Listen(AudioChunkHandler onAudio, Action<float>? onLevel, Action? onLive, TimeSpan preRoll)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_capture is not null) return AddListenerLocked(onAudio, onLevel, onLive, preRoll, warm: true);
        }

        // Opening is slow (and on a stuck audio service, slower): only this thread waits for it, nothing behind _gate does.
        _opening.Wait();
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_capture is not null) return AddListenerLocked(onAudio, onLevel, onLive, preRoll, warm: true); // opened meanwhile
            }
            var capture = OpenCapture();
            lock (_gate)
            {
                if (_disposed)
                {
                    Close(capture);
                    throw new ObjectDisposedException(nameof(Microphone));
                }
                AttachLocked(capture);
                return AddListenerLocked(onAudio, onLevel, onLive, preRoll, warm: false);
            }
        }
        finally
        {
            _opening.Release();
        }
    }

    private MicListener AddListenerLocked(AudioChunkHandler onAudio, Action<float>? onLevel, Action? onLive, TimeSpan preRoll, bool warm)
    {
        _closeTimer?.Dispose();
        _closeTimer = null;
        var listener = new MicListener(this, onAudio, onLevel, onLive, warm);
        var pre = Math.Min(_ringLive, (int)(preRoll.TotalSeconds * BytesPerSecond)) & ~1;
        if (pre > 0) listener.Deliver(RingTail(pre));
        _listeners.Add(listener);
        return listener;
    }

    private void AttachLocked(ICapture capture)
    {
        _capture = capture;
        _ringLive = 0;
        _stale = false;
    }

    // The Windows default changed. A chosen mic stays; the default one is swapped as soon as nobody is listening.
    private void OnDefaultChanged()
    {
        ICapture? closed = null;
        lock (_gate)
        {
            if (_wantedId.Length > 0 || _capture is null) return;
            if (_listeners.Count > 0) _stale = true;
            else closed = DetachLocked("the Windows default microphone changed");
        }
        Close(closed);
        if (closed is not null && _readiness == MicrophoneReady.Always) WarmUp();
    }

    /// <summary>Close the stream now, whoever is listening: the session locked, or Dhun is quitting.</summary>
    public void CloseNow(string reason)
    {
        ICapture? closed;
        lock (_gate)
        {
            _listeners.Clear();
            closed = DetachLocked(reason);
        }
        Close(closed);
    }

    public void Dispose()
    {
        ICapture? closed;
        lock (_gate)
        {
            _disposed = true;
            _listeners.Clear();
            closed = DetachLocked("quitting");
        }
        Close(closed, wait: true);
        try
        {
            _notifications?.Dispose();
            _enumerator?.Dispose();
        }
        catch (Exception)
        {
            // Quitting anyway.
        }
    }

    internal void Remove(MicListener listener)
    {
        ICapture? closed = null;
        lock (_gate)
        {
            if (!_listeners.Remove(listener) || _listeners.Count > 0) return;
            if (_stale) closed = DetachLocked("microphone changed"); // a change that waited for this listener
            else ScheduleCloseLocked();
        }
        Close(closed);
        if (closed is not null && _readiness == MicrophoneReady.Always) WarmUp();
    }

    private void ScheduleCloseLocked()
    {
        _closeTimer?.Dispose();
        _closeTimer = null;
        if (_capture is null || _listeners.Count > 0) return;
        var keep = _capture.Kind == "test audio" ? TimeSpan.Zero // every test dictation hears its own file from the start
            : !_capture.KeepWarm ? Grace
            : _readiness switch
            {
                MicrophoneReady.Always => Timeout.InfiniteTimeSpan,
                MicrophoneReady.AfterUse => AfterUse,
                _ => Grace,
            };
        if (keep == Timeout.InfiniteTimeSpan) return;
        _closeTimer = new Timer(_ =>
        {
            ICapture? closed = null;
            lock (_gate)
            {
                if (_listeners.Count == 0) closed = DetachLocked("idle");
            }
            Close(closed);
        }, null, keep, Timeout.InfiniteTimeSpan);
    }

    // Outside _gate. Packets that arrive before the capture is attached are dropped (a waking device's silence anyway).
    private ICapture OpenCapture()
    {
        var watch = Stopwatch.StartNew();
        string wanted;
        lock (_gate) wanted = _wantedId;
#if DEBUG
        if (TestCapture.ControlFile() is { } wav) return new TestCapture(wav, OnData);
#endif
        ICapture capture;
        try
        {
            capture = new WasapiSource(wanted, OnData, OnStopped);
        }
        catch (Exception ex)
        {
            Log.Error("WASAPI capture failed, falling back to WinMM", ex);
            capture = new WinMmSource(OnData, OnStopped);
        }
        Log.Info($"mic opened in {watch.ElapsedMilliseconds} ms ({capture.Kind}{(capture.KeepWarm ? "" : ", not kept warm")})");
        return capture;
    }

    // Detach under the lock; stop the device outside it, because stopping waits for the capture thread, which needs the lock.
    private ICapture? DetachLocked(string reason)
    {
        _closeTimer?.Dispose();
        _closeTimer = null;
        if (_capture is null) return null;
        var capture = _capture;
        _capture = null;
        _ringLive = 0;
        _stale = false;
        Log.Info($"mic closed ({reason})");
        return capture;
    }

    private static void Close(ICapture? capture, bool wait = false)
    {
        if (capture is null) return;
        var closing = Task.Run(() =>
        {
            try
            {
                capture.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error("Could not close the microphone", ex);
            }
        });
        if (wait) closing.Wait(TimeSpan.FromSeconds(1));
    }

    // On the capture thread. Packets from a stream that was just closed are dropped.
    private void OnData(ICapture source, ReadOnlySpan<byte> pcm, bool silent)
    {
        if (pcm.IsEmpty) return;
        if (silent) pcm = new byte[pcm.Length]; // WASAPI says the packet's values are meaningless: silence
        lock (_gate)
        {
            if (!ReferenceEquals(_capture, source)) return;
            if (_ringLive > 0 || SpeechDetector.LevelDb(pcm) > LiveDb) WriteRing(pcm);
            foreach (var listener in _listeners) listener.Deliver(pcm);
        }
    }

    // On the capture thread, or a pool thread for WinMM.
    private void OnStopped(ICapture source, Exception? error)
    {
        MicListener[] orphaned;
        lock (_gate)
        {
            if (!ReferenceEquals(_capture, source)) return; // closed on purpose
            _capture = null;
            _ringLive = 0;
            orphaned = [.. _listeners];
            _listeners.Clear();
        }
        Close(source);
        Log.Error("Microphone stopped", error);
        if (orphaned.Length > 0) Failed?.Invoke(error?.Message ?? "The microphone stopped.");
    }

    private void WriteRing(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length >= RingBytes) pcm = pcm[^RingBytes..];
        var first = Math.Min(pcm.Length, RingBytes - _ringEnd);
        pcm[..first].CopyTo(_ring.AsSpan(_ringEnd));
        pcm[first..].CopyTo(_ring);
        _ringEnd = (_ringEnd + pcm.Length) % RingBytes;
        _ringLive = Math.Min(RingBytes, _ringLive + pcm.Length);
    }

    private byte[] RingTail(int bytes)
    {
        var tail = new byte[bytes];
        var start = (_ringEnd - bytes + RingBytes) % RingBytes;
        var first = Math.Min(bytes, RingBytes - start);
        _ring.AsSpan(start, first).CopyTo(tail);
        _ring.AsSpan(0, bytes - first).CopyTo(tail.AsSpan(first));
        return tail;
    }

    internal static float Loudness(ReadOnlySpan<byte> pcm)
    {
        var samples = MemoryMarshal.Cast<byte, short>(pcm);
        if (samples.IsEmpty) return 0;
        double sum = 0;
        foreach (var sample in samples) sum += (double)sample * sample;
        return (float)Math.Min(1.0, Math.Sqrt(sum / samples.Length) / 5000.0);
    }

    private delegate void DataHandler(ICapture source, ReadOnlySpan<byte> pcm, bool silent);

    private interface ICapture : IDisposable
    {
        string Kind { get; }

        string Name { get; }

        /// <summary>
        /// False for Bluetooth headsets: an open microphone holds them in hands-free mode, which turns the user's music
        /// and calls into phone-quality mono. They close a few seconds after each dictation instead.
        /// </summary>
        bool KeepWarm { get; }
    }

    private sealed class WasapiSource : ICapture
    {
        private static readonly PropertyKey EnumeratorName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);

        private readonly MMDeviceEnumerator _enumerator = new();
        private readonly MMDevice _device;
        private readonly WasapiRecorder _recorder;

        public WasapiSource(string wantedId, DataHandler onData, Action<ICapture, Exception?> onStopped)
        {
            try
            {
                _device = Resolve(wantedId);
                Name = _device.FriendlyName;
                KeepWarm = !IsBluetooth(_device);
                _recorder = new WasapiRecorderBuilder()
                    .WithDevice(_device)
                    .WithFormat(new WaveFormat(16_000, 16, 1)) // the audio engine converts from the device format
                    .WithBufferLength(40)
                    .Build();
                _recorder.DataAvailable += (buffer, flags, _, _) => onData(this, buffer, (flags & AudioClientBufferFlags.Silent) != 0);
                _recorder.RecordingStopped += (_, e) => onStopped(this, e.Exception);
                _recorder.StartRecording();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public string Kind => "WASAPI";

        public string Name { get; } = "";

        public bool KeepWarm { get; }

        public void Dispose()
        {
            try
            {
                _recorder?.Dispose();
            }
            finally
            {
                _device?.Dispose();
                _enumerator.Dispose();
            }
        }

        private MMDevice Resolve(string wantedId)
        {
            if (wantedId.Length > 0)
            {
                try
                {
                    var chosen = _enumerator.GetDevice(wantedId);
                    if (chosen.State == DeviceState.Active) return chosen;
                    chosen.Dispose();
                }
                catch (Exception)
                {
                    // Unplugged or removed: use the Windows default instead.
                }
                Log.Info("the chosen microphone isn't available; using the Windows default");
            }
            return _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        }

        private static bool IsBluetooth(MMDevice device)
        {
            try
            {
                if (device.Properties.Contains(EnumeratorName) && device.Properties[EnumeratorName].Value is string bus)
                    return bus.StartsWith("BTH", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                // Some drivers don't expose it; fall back to the name.
            }
            var name = device.FriendlyName;
            return name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) || name.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase);
        }
    }

    // Older machines and odd drivers where WASAPI won't open: the classic API, Windows default device only.
    private sealed class WinMmSource : ICapture
    {
        private readonly WaveIn _waveIn;

        public WinMmSource(DataHandler onData, Action<ICapture, Exception?> onStopped)
        {
            _waveIn = new WaveIn { DeviceNumber = -1, WaveFormat = new WaveFormat(16_000, 16, 1), BufferMilliseconds = 40, NumberOfBuffers = 5 };
            _waveIn.DataAvailable += (_, e) => onData(this, e.BufferSpan, false);
            _waveIn.RecordingStopped += (_, e) =>
            {
                if (e.Exception is not null) onStopped(this, e.Exception);
            };
            try
            {
                _waveIn.StartRecording();
            }
            catch
            {
                _waveIn.Dispose();
                throw;
            }
        }

        public string Kind => "WinMM";

        public string Name => "Windows default";

        public bool KeepWarm => true;

        public void Dispose()
        {
            try
            {
                _waveIn.StopRecording();
            }
            catch (Exception)
            {
                // Already stopped.
            }
            _waveIn.Dispose();
        }
    }

#if DEBUG
    // Tests only, in debug builds: DHUN_TEST_AUDIO names a text file whose first line is a WAV path. Each time the stream
    // opens, that file plays at the speed of speech instead of the microphone, then silence, so a test needs no speakers.
    // The stream is never kept warm in this mode, so every dictation hears its own file from the start.
    private sealed class TestCapture : ICapture
    {
        private const int ChunkBytes = 1280; // 40 ms
        private readonly CancellationTokenSource _stop = new();

        public TestCapture(string wav, DataHandler onData)
        {
            var pcm = File.ReadAllBytes(wav).AsSpan(44).ToArray(); // scripts/make-sample.ps1 writes a plain 44-byte header
            var token = _stop.Token;
            _ = Task.Run(async () =>
            {
                var silence = new byte[ChunkBytes];
                for (var offset = 0; !token.IsCancellationRequested; offset += ChunkBytes)
                {
                    var chunk = offset < pcm.Length ? pcm.AsSpan(offset, Math.Min(ChunkBytes, pcm.Length - offset)).ToArray() : silence;
                    onData(this, chunk, false);
                    try
                    {
                        await Task.Delay(40, token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            });
        }

        public string Kind => "test audio";

        public string Name => "test audio";

        public bool KeepWarm => false;

        public static string? ControlFile()
        {
            var control = Environment.GetEnvironmentVariable("DHUN_TEST_AUDIO");
            if (string.IsNullOrEmpty(control) || !File.Exists(control)) return null;
            var wav = File.ReadAllLines(control).FirstOrDefault()?.Trim();
            return !string.IsNullOrEmpty(wav) && File.Exists(wav) ? wav : null;
        }

        public void Dispose() => _stop.Cancel();
    }
#endif
}

/// <summary>One consumer of the microphone. Dispose it to stop receiving audio.</summary>
internal sealed class MicListener : IDisposable
{
    private const double LiveDb = -85;
    private readonly Microphone _owner;
    private readonly AudioChunkHandler _onAudio;
    private readonly Action<float>? _onLevel;
    private Action? _onLive;
    private int _disposed;

    internal MicListener(Microphone owner, AudioChunkHandler onAudio, Action<float>? onLevel, Action? onLive, bool warm)
    {
        _owner = owner;
        _onAudio = onAudio;
        _onLevel = onLevel;
        _onLive = onLive;
        WasWarm = warm;
    }

    /// <summary>The stream was already open, so audio began at once and included the moment before.</summary>
    public bool WasWarm { get; }

    /// <summary>Real sound has reached this listener (not just a waking device's silence).</summary>
    public bool IsLive { get; private set; }

    /// <summary>Stop receiving audio, after giving the last buffer in flight (40 ms) time to arrive.</summary>
    public async Task StopAsync()
    {
        await Task.Delay(50);
        Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _owner.Remove(this);
    }

    // Called under the microphone's lock, on the capture thread (or the caller's, for the moment before).
    internal void Deliver(ReadOnlySpan<byte> pcm)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            _onAudio(pcm);
            _onLevel?.Invoke(Microphone.Loudness(pcm));
            if (!IsLive && SpeechDetector.LevelDb(pcm) > LiveDb)
            {
                IsLive = true;
                var live = _onLive;
                _onLive = null;
                live?.Invoke();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Audio listener failed", ex);
        }
    }
}
