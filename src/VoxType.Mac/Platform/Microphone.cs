using System.Runtime.InteropServices;
using PortAudioSharp;
using VoxType.Core.Audio;
using VoxType.Core.Diagnostics;
using Stream = PortAudioSharp.Stream;

namespace VoxType.Mac.Platform;

/// <summary>
/// The default input through PortAudio on Core Audio, as 16 kHz mono PCM. Opened at the first key press and kept open a
/// minute after each dictation, so the next one starts at once with the moment before its key press; then closed, since
/// macOS shows its orange dot while any app has the mic. A device change (AirPods in) is picked up at the next opening.
/// </summary>
internal sealed class Microphone : IDisposable
{
    public static readonly TimeSpan KeepOpen = TimeSpan.FromMinutes(1);
    private const int KeptBytes = 32_000; // the last second, for the moment before a key press

    private readonly Lock _audio = new(); // the sink and the recent audio; the audio thread takes it
    private readonly Lock _device = new(); // opening and closing; never held while waiting on the audio thread's lock
    private readonly Queue<byte[]> _recent = new();
    private readonly Timer _closer;
    private Stream? _stream;
    private Stream.Callback? _callback; // must outlive the stream: the native side calls it
    private Resampler? _resampler;
    private Action<byte[]>? _sink;
    private int _recentBytes;
    private bool _loaded;
    private bool _initialized;

    public Microphone() => _closer = new Timer(_ => CloseIfIdle(), null, Timeout.Infinite, Timeout.Infinite);

    public bool IsOpen
    {
        get
        {
            lock (_device) return _stream is not null;
        }
    }

    /// <summary>
    /// Send the mic's audio to <paramref name="sink"/> (on the audio thread), starting with up to <paramref name="preRoll"/>
    /// from before this call when the mic was already open. Opens it if needed, which can take a few hundred milliseconds:
    /// call it off the UI thread. Throws when there is no microphone or macOS won't open it.
    /// </summary>
    public void Start(Action<byte[]> sink, TimeSpan preRoll)
    {
        _closer.Change(Timeout.Infinite, Timeout.Infinite);
        lock (_device)
        {
            if (_stream is null) Open();
        }
        lock (_audio)
        {
            var wanted = (int)(preRoll.TotalSeconds * 32_000) & ~1;
            var recent = _recent.SelectMany(chunk => chunk).ToArray();
            if (wanted > 0 && recent.Length > 0) sink(recent[Math.Max(0, recent.Length - wanted)..]);
            _sink = sink;
        }
    }

    /// <summary>
    /// Stop sending audio to <paramref name="sink"/>; the mic stays open for <see cref="KeepOpen"/> in case another
    /// dictation follows. A dictation that started since keeps its audio.
    /// </summary>
    public void Stop(Action<byte[]> sink)
    {
        lock (_audio)
        {
            if (_sink != sink) return;
            _sink = null;
        }
        _closer.Change(KeepOpen, Timeout.InfiniteTimeSpan);
    }

    public void Close(string why)
    {
        Stream? stream;
        lock (_device)
        {
            stream = _stream;
            _stream = null;
        }
        lock (_audio)
        {
            _sink = null;
            _recent.Clear();
            _recentBytes = 0;
        }
        if (stream is null) return;
        try
        {
            stream.Stop();
            stream.Dispose();
            Log.Info($"microphone closed ({why})");
        }
        catch (Exception ex)
        {
            Log.Error("Microphone didn't close cleanly", ex);
        }
    }

    public void Dispose()
    {
        _closer.Dispose();
        Close("quit");
    }

    private void CloseIfIdle()
    {
        lock (_audio)
        {
            if (_sink is not null) return; // a dictation began as the timer fired
        }
        Close("idle");
    }

    // Under _device.
    private void Open()
    {
        if (!_loaded)
        {
            PortAudio.LoadNativeLibrary();
            _loaded = true;
        }
        // PortAudio lists devices once per initialization: start it afresh so a newly plugged mic is the default one.
        if (_initialized) PortAudio.Terminate();
        PortAudio.Initialize();
        _initialized = true;

        var device = PortAudio.DefaultInputDevice;
        if (device == PortAudio.NoDevice) throw new InvalidOperationException("No microphone found.");
        var info = PortAudio.GetDeviceInfo(device);
        var rate = (int)info.defaultSampleRate;
        var parameters = new StreamParameters
        {
            device = device,
            channelCount = 1,
            sampleFormat = SampleFormat.Float32,
            suggestedLatency = info.defaultLowInputLatency,
            hostApiSpecificStreamInfo = IntPtr.Zero,
        };
        lock (_audio) _resampler = new Resampler(rate);
        _callback = OnAudio;
        var stream = new Stream(parameters, null, rate, (uint)(rate / 50), StreamFlags.ClipOff, _callback, null);
        stream.Start();
        _stream = stream;
        Log.Info($"microphone opened at {rate} Hz, {info.maxInputChannels} channel(s)");
    }

    // On Core Audio's thread: copy, convert, hand over, return.
    private StreamCallbackResult OnAudio(IntPtr input, IntPtr output, uint frames, ref StreamCallbackTimeInfo time, StreamCallbackFlags flags, IntPtr user)
    {
        if (input == IntPtr.Zero || frames == 0) return StreamCallbackResult.Continue;
        var samples = new float[frames];
        Marshal.Copy(input, samples, 0, (int)frames);
        lock (_audio)
        {
            if (_resampler is null) return StreamCallbackResult.Continue;
            var pcm = _resampler.Process(samples);
            if (pcm.Length == 0) return StreamCallbackResult.Continue;
            _recent.Enqueue(pcm);
            _recentBytes += pcm.Length;
            while (_recentBytes - _recent.Peek().Length >= KeptBytes) _recentBytes -= _recent.Dequeue().Length;
            try
            {
                _sink?.Invoke(pcm);
            }
            catch (Exception ex)
            {
                Log.Error("Audio handling failed", ex);
            }
        }
        return StreamCallbackResult.Continue;
    }
}
