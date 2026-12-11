using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using VoxType.App.Platform;
using VoxType.App.UI;
using VoxType.Core.Audio;
using VoxType.Core.Context;
using VoxType.Core.Editing;
using VoxType.Core.History;
using VoxType.Core.Input;
using VoxType.Core.Learning;
using VoxType.Core.Settings;
using VoxType.Core.Transcription;
using VoxType.Core.Usage;
using VoxType.Local;

namespace VoxType.App;

internal enum DictationState
{
    Idle,
    Listening,
    Finishing,
}

/// <summary>The dictation Dhun pasted last, which a spoken edit can still change.</summary>
/// <param name="Text">The transcript as styled, before shaping.</param>
/// <param name="Shaped">Exactly what went into the field.</param>
/// <param name="KeysTyped">The user's key count as Ctrl+V went out: any typing since means the text may have moved.</param>
/// <param name="Audio">The recording, for "try that again".</param>
internal sealed record LastPaste(FieldContext Field, string Text, string Shaped, bool SingleLine, DateTime At, long KeysTyped, byte[]? Audio, SessionHints Hints);

/// <summary>A recent dictation, kept in memory whatever became of it, so its words and audio can always be recovered.</summary>
internal sealed class RecentDictation
{
    public required DateTime At { get; init; }

    public required byte[] Audio { get; init; }

    public required SessionHints Hints { get; set; }

    /// <summary>What Dhun made of it; null when transcription failed.</summary>
    public string? Text { get; set; }

    public bool Pasted { get; set; }
}

/// <summary>
/// Trigger key → microphone + Gemini session → overlay → paste, plus what happens around a paste:
/// spelling hints from the screen, per-app styles, spoken edits, learning from fixes, history.
/// Runs on the UI thread; audio callbacks and session events are marshaled back to it.
/// Key events arrive on the hook thread, so the gesture and the trigger key live behind <see cref="_gate"/>.
/// Nothing a user says is lost: the audio is kept from the first moment, a failed engine is retried on the other one, and
/// text that can't be pasted is left on the clipboard.
/// </summary>
internal sealed class DictationController : IDisposable
{
    private static readonly TimeSpan TailCapture = TimeSpan.FromMilliseconds(150); // people release the key a beat early
    private static readonly TimeSpan AnnounceDelay = TimeSpan.FromMilliseconds(120); // quick Ctrl+C presses never flash the UI
    private static readonly TimeSpan EditWindow = TimeSpan.FromSeconds(60); // how long "scratch that" still applies
    private static readonly TimeSpan PreRoll = TimeSpan.FromMilliseconds(300); // a word started with the key press
    private static readonly TimeSpan HandsFreeSilence = TimeSpan.FromSeconds(30); // a forgotten hands-free dictation ends
    private const int PromptMinWords = 12; // shorter than this is already a fine prompt
    private const int RecentCapacity = 10;
    private const int VkEscape = 0x1B;
    private const int VkLeftControl = 0xA2;
    private const int VkRightControl = 0xA3;
    private const int VkRightAlt = 0xA5;
    private const int AltGrFakeControlScanCode = 0x21D;

    private readonly SettingsStore _store;
    private readonly UsageStore _usageStore = new();
    private readonly MetricsStore _metricsStore = new();
    private readonly HistoryStore _history = new();
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly KeyboardHook _hook = new();
    private readonly Lock _gate = new();
    private readonly HotkeyGesture _gesture = new();
    private readonly TextInserter _inserter = new();
    private readonly OverlayWindow _overlay = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _gestureTimer;
    private readonly DispatcherTimer _announceTimer;
    private readonly DispatcherTimer _lengthTimer;
    private readonly List<RecentDictation> _recent = [];

    private Dictation? _active;
    private int _lastStartedId;
    private (string Message, OverlayTone Tone)? _deferredNotice; // what an earlier dictation couldn't say while another was recording
    private Task _pasteTurn = Task.CompletedTask; // pastes happen in the order dictations were spoken
    private int _triggerVk;
    private bool _swallowTrigger;
    private long _keysTyped; // keys the user pressed, other than the dictation key; Dhun's own keys never reach the hook handler
    private bool _pasteLastPress; // the dictation key went down with Alt: this press pastes the last dictation

    private LastPaste? _lastPaste;
    private CorrectionWatcher? _watcher;

    public DictationController(SettingsStore store)
    {
        _store = store;
        Settings = store.Load();
        Usage = _usageStore.Load();
        Metrics = _metricsStore.Load();
        ApplyTrigger();
        _hook.Handler = OnKey;
        _hook.MouseHandler = OnMouse;
        _hook.WatchMouse = Settings.Trigger == TriggerKey.RightCtrl;
        _inserter.TriggerCtrlHeld = () =>
        {
            lock (_gate) return _triggerVk == VkRightControl && _gesture.IsTriggerDown;
        };
        Microphone.Configure(Settings.MicrophoneId, Settings.MicrophoneReady);
        Microphone.Failed += message => _ui.BeginInvoke(() => OnMicrophoneLost(message));

        _gestureTimer = new DispatcherTimer(DispatcherPriority.Normal, _ui);
        _gestureTimer.Tick += (_, _) =>
        {
            _gestureTimer.Stop();
            GestureAction action;
            lock (_gate) action = _gesture.Timeout(_clock.Elapsed);
            if (action != GestureAction.Cancel)
            {
                Handle(action);
                return;
            }

            // A lone short tap. Whoever did it probably expected tap-to-talk, so show how it works.
            CancelDictation("single tap", announce: false);
            _overlay.ShowHint(TriggerName);
        };
        _announceTimer = new DispatcherTimer(DispatcherPriority.Normal, _ui) { Interval = AnnounceDelay };
        _announceTimer.Tick += (_, _) => Announce();
        _lengthTimer = new DispatcherTimer(DispatcherPriority.Normal, _ui) { Interval = TimeSpan.FromSeconds(1) };
        _lengthTimer.Tick += (_, _) => CheckLength();
    }

    public event Action<DictationState>? StateChanged;

    public event Action? SettingsNeeded;

    /// <summary>Raised on the UI thread after a dictation adds to <see cref="Usage"/>.</summary>
    public event Action? UsageChanged;

    /// <summary>Raised on the UI thread when Dhun changes the settings itself (a learned word).</summary>
    public event Action<AppSettings>? SettingsLearned;

    /// <summary>Raised on the UI thread when a dictation joins the history.</summary>
    public event Action? HistoryChanged;

    public AppSettings Settings { get; private set; }

    /// <summary>Daily counts and estimated cost. Numbers only, never words.</summary>
    public UsageLog Usage { get; }

    /// <summary>How each recent dictation went: speed, mic, outcome. Numbers only, never words.</summary>
    public MetricsLog Metrics { get; }

    /// <summary>Shared by dictations, the level meter and Voice check.</summary>
    public Microphone Microphone { get; } = new();

    /// <summary>The newest text Dhun produced, pasted or not, for Copy last dictation.</summary>
    public string? LastTranscript { get; private set; }

    /// <summary>True when a recent dictation's audio is still in memory for a retry.</summary>
    public bool CanRetry => _recent.Count > 0;

    /// <summary>Who hears a retry: Private stays on this PC, the Gemini engines retry with Live.</summary>
    public string RetryEngineName => SpeechEngines.For(BuildOptions("").Model).IsLocal ? SpeechEngines.Private.Name : SpeechEngines.Live.Name;

    public string TriggerName => TriggerKeys.DisplayName(Settings.Trigger);

    /// <summary>Why the settings didn't load as saved, for a message at startup; null when they did.</summary>
    public string? SettingsProblem => _store.LoadProblem;

    public void Start()
    {
        _overlay.Prepare();
        _hook.Install();
        Log.Info($"keyboard hook installed, trigger={Settings.Trigger}");
    }

    public void ApplySettings(AppSettings settings)
    {
        var previous = Settings;
        Settings = settings;
        try
        {
            _store.Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Settings not saved", ex);
            _overlay.ShowMessage("Dhun couldn't save your settings. They apply until you quit.", OverlayTone.Error);
        }
        ApplyTrigger();
        if ((previous.Trigger == TriggerKey.RightCtrl) != (settings.Trigger == TriggerKey.RightCtrl))
        {
            _hook.WatchMouse = settings.Trigger == TriggerKey.RightCtrl; // Ctrl+click and Ctrl+scroll only clash with Right Ctrl
            try
            {
                _hook.Reinstall();
            }
            catch (Exception ex)
            {
                Log.Error("Keyboard hook could not be reinstalled", ex);
            }
        }
        if (previous.StartWithWindows != settings.StartWithWindows) StartupRegistration.Apply(settings.StartWithWindows);
        if (previous.MicrophoneId != settings.MicrophoneId || previous.MicrophoneReady != settings.MicrophoneReady)
            Microphone.Configure(settings.MicrophoneId, settings.MicrophoneReady);
        if (previous.KeepHistory && !settings.KeepHistory) ClearHistory(); // off means gone, not paused

        // Private mode's models load as soon as it's picked, and give their memory back when it's dropped.
        var wasLocal = SpeechEngines.For(previous.Model).IsLocal;
        var isLocal = SpeechEngines.For(settings.Model).IsLocal;
        if (isLocal && !wasLocal) PrivateMode.WarmUp();
        else if (wasLocal && !isLocal) _ = Task.Run(LocalEngine.Shared.Unload);
    }

    public IReadOnlyList<HistoryEntry> LoadHistory() => Settings.KeepHistory ? _history.Load() : [];

    public void ClearHistory()
    {
        try
        {
            _history.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("History not cleared", ex);
            _overlay.ShowMessage("Dhun couldn't delete the history file. Close any app using it and try again.", OverlayTone.Error);
        }
        HistoryChanged?.Invoke();
    }

    /// <summary>A short confirmation after a manual start: Dhun lives in the tray, so otherwise nothing shows.</summary>
    public void ShowReady() => _overlay.ShowReady(TriggerName);

    public void ShowStartupProblem(string message) => _overlay.ShowMessage(message, OverlayTone.Error);

    /// <summary>
    /// Alt + the dictation key: the last dictation again, where the cursor is now, for one that went to the wrong place or
    /// didn't paste. It works with history off: the last few dictations stay in memory (never on disk) while Dhun runs. One
    /// that failed, or was cancelled after words were said, is transcribed again from its recording first.
    /// </summary>
    private async Task PasteLastAsync()
    {
        KeyboardInput.SendMenuMask(); // Alt is still down: without this, letting go of it opens the app's menu over the paste
        if (_active is not null) return;
        var target = _inserter.CaptureTarget();
        _overlay.Anchor(null);

        var recent = _recent.FirstOrDefault();
        var text = recent is null ? LastTranscript : recent.Text;
        if (text is null && recent is not null)
        {
            var engine = SpeechEngines.For(BuildOptions("").Model).IsLocal ? SpeechEngines.Private : SpeechEngines.Live;
            _overlay.ShowWorking($"Transcribing your last dictation with {engine.Name}");
            text = await TranscribeAsync(recent.Audio, engine, recent.Hints, "paste last");
            if (text is null) return; // TranscribeAsync said why
            recent.Text = text;
            LastTranscript = text;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            _overlay.ShowMessage("Nothing to paste yet. Dictate something first.", OverlayTone.Neutral);
            return;
        }

        var outcome = await _inserter.InsertAsync(text, target, Settings, () => KeysTyped);
        Log.Info($"last dictation pasted again: outcome={outcome.Kind}");
        if (recent is not null && outcome.Kind == InsertOutcomeKind.Pasted) recent.Pasted = true;
        _overlay.ShowOutcome(outcome, text, false);
    }

    public void CopyLastTranscript()
    {
        if (LastTranscript is null) return;
        if (_inserter.OfferForManualPaste(LastTranscript))
            _overlay.ShowMessage("Copied. Paste it with Ctrl+V.", OverlayTone.Success);
    }

    /// <summary>
    /// The newest dictation's audio again, through Live, and the new text on the clipboard. From the tray or Settings, where
    /// the app it went into no longer has focus; "try that again" by voice replaces it in place instead. Works for a
    /// dictation that failed too: its audio was kept.
    /// </summary>
    public async Task<string?> RetryToClipboardAsync()
    {
        _overlay.Anchor(null);
        if (_recent.FirstOrDefault() is not { } recent)
        {
            _overlay.ShowMessage("Nothing to try again yet.", OverlayTone.Neutral);
            return null;
        }
        // Private mode tries again on this PC (the audio never leaves it); a recording it couldn't finish gets another go.
        var engine = SpeechEngines.For(BuildOptions("").Model).IsLocal ? SpeechEngines.Private : SpeechEngines.Live;
        _overlay.ShowWorking($"Trying again with {engine.Name}");
        var text = await TranscribeAsync(recent.Audio, engine, recent.Hints, "retry");
        if (text is null) return null;
        recent.Text = text;
        LastTranscript = text;
        if (_inserter.OfferForManualPaste(text)) _overlay.ShowMessage($"{engine.Name}'s version is on the clipboard. Paste it with Ctrl+V.", OverlayTone.Success);
        return text;
    }

    /// <summary>
    /// The Windows session locked, or the PC is going to sleep: nothing is recorded or pasted behind the lock screen. Words
    /// already said aren't thrown away: they are transcribed and left on the clipboard, and the pill says so after unlock.
    /// </summary>
    public void OnSessionLocked()
    {
        if (_active is { } dictation)
        {
            bool spoke;
            lock (dictation.Audio) spoke = dictation.Tracker.HasSpeech;
            if (spoke)
            {
                dictation.Locked = true;
                ResetGesture();
                EndDictation(automatic: true);
            }
            else CancelDictation("session locked", announce: false);
        }
        lock (_gate) _gesture.ResetAll(); // the trigger's release will never arrive
        Microphone.CloseNow("session locked");
    }

    /// <summary>Back from the lock screen or from sleep: the keyboard hook may have been dropped, and the mic needs reopening.</summary>
    public void OnSessionResumed(string why)
    {
        try
        {
            _hook.Reinstall();
            Log.Info($"keyboard hook reinstalled ({why})");
        }
        catch (Exception ex)
        {
            Log.Error("Keyboard hook could not be reinstalled", ex);
            _overlay.ShowMessage($"Dhun lost the {TriggerName} key. Quit and start Dhun again.", OverlayTone.Error);
        }
        if (Settings.MicrophoneReady == MicrophoneReady.Always) Microphone.WarmUp();
        ShowDeferredNotice();
    }

    public void Dispose()
    {
        _hook.Dispose();
        _gestureTimer.Stop();
        _announceTimer.Stop();
        _lengthTimer.Stop();
        _watcher?.Dispose();
        _active?.Session.Cancel();
        Microphone.Dispose();
        _inserter.Dispose();
        _overlay.Close();
    }

    private void ApplyTrigger()
    {
        lock (_gate)
        {
            _triggerVk = TriggerKeys.VirtualKey(Settings.Trigger);
            _swallowTrigger = TriggerKeys.Swallow(Settings.Trigger);
        }
    }

    // Runs on the hook thread: decide fast, defer the work.
    private bool OnKey(KeyEvent key)
    {
        var now = _clock.Elapsed;
        lock (_gate)
        {
            if (key.VirtualKey == _triggerVk)
            {
                // Alt + the dictation key pastes the last dictation again. The whole press is the shortcut's, release included.
                // Alt is asked of Windows, not tracked here, so a release Dhun missed can never leave Alt "stuck".
                if (key.IsDown && !_pasteLastPress && _gesture.Phase == GesturePhase.Idle && KeyboardInput.AltHeld(rightAltCounts: _triggerVk != VkRightAlt))
                {
                    _pasteLastPress = true;
                    _ui.BeginInvoke(() => _ = PasteLastAsync());
                    return true;
                }
                if (_pasteLastPress)
                {
                    if (!key.IsDown) _pasteLastPress = false;
                    return true;
                }

                if (key.IsDown && _gesture.ReleaseWasLost(now)) Post(_gesture.TriggerUp(_gesture.LastTriggerEvent)); // Win+L took the release
                Post(key.IsDown ? _gesture.TriggerDown(now) : _gesture.TriggerUp(now));
                // A tap leaves a deadline without an action: the timer must be armed anyway, or the mic stays open.
                if (_gesture.Deadline is not null) _ui.BeginInvoke(ScheduleGestureTimeout);
                return _swallowTrigger;
            }

            // AltGr sends a fake Left Ctrl with Right Alt. It is part of the trigger, not typing; kept from apps with it.
            if (key.VirtualKey == VkLeftControl && key.ScanCode == AltGrFakeControlScanCode)
                return _triggerVk == VkRightAlt && _swallowTrigger;

            if (key.IsDown) _keysTyped++; // the text may have changed since the last paste

            if (!key.IsDown || _gesture.Phase == GesturePhase.Idle) return false;

            if (key.VirtualKey == VkEscape)
            {
                Post(_gesture.Escape(), "Esc", announceCancel: true);
                return true; // while recording, Esc belongs to Dhun
            }

            // The key code says what interrupted the hold (a shortcut, a remapper) without logging what was typed.
            Post(_gesture.OtherKeyDown(), $"another key, vk=0x{key.VirtualKey:X2}{(key.Injected ? " injected" : "")}");
            return false;
        }
    }

    // Runs on the hook thread, for clicks and the wheel while Right Ctrl is the trigger: Ctrl+click opens a link in a new
    // tab and Ctrl+scroll zooms. Holding the key for those is not a dictation.
    private void OnMouse()
    {
        lock (_gate)
        {
            if (_gesture.Phase is GesturePhase.Holding or GesturePhase.AwaitingSecondTap)
                Post(_gesture.OtherKeyDown(), "the mouse, with the key held");
        }
    }

    private long KeysTyped
    {
        get
        {
            lock (_gate) return _keysTyped;
        }
    }

    private void Post(GestureAction action, string? cancelReason = null, bool announceCancel = false)
    {
        if (action == GestureAction.None) return;
        _ui.BeginInvoke(() => Handle(action, cancelReason, announceCancel));
    }

    private void Handle(GestureAction action, string? cancelReason = null, bool announceCancel = false)
    {
        try
        {
            switch (action)
            {
                case GestureAction.Start:
                    BeginDictation();
                    break;
                case GestureAction.Restart:
                    CancelDictation("tap timed out", announce: false);
                    BeginDictation();
                    break;
                case GestureAction.EnterHandsFree:
                    EnterHandsFree();
                    break;
                case GestureAction.Stop:
                    EndDictation(automatic: false);
                    break;
                case GestureAction.Cancel:
                    CancelDictation(cancelReason ?? "cancelled", announceCancel);
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Could not handle {action}", ex);
            ResetGesture();
            _overlay.ShowMessage("Something went wrong starting that dictation. Try again.", OverlayTone.Error);
            StateChanged?.Invoke(DictationState.Idle);
        }
        ScheduleGestureTimeout();
    }

    private void ScheduleGestureTimeout()
    {
        _gestureTimer.Stop();
        TimeSpan? next;
        lock (_gate) next = _gesture.Deadline;
        if (next is not { } deadline) return;
        var wait = deadline - _clock.Elapsed;
        _gestureTimer.Interval = wait > TimeSpan.Zero ? wait : TimeSpan.FromMilliseconds(1);
        _gestureTimer.Start();
    }

    /// <summary>The chosen engine can run: Private mode's models are installed, or there is a key for Gemini.</summary>
    public bool ReadyToDictate =>
        SpeechEngines.For(BuildOptions("").Model).IsLocal ? LocalModels.Installed : SettingsStore.ResolveApiKey(Settings) is not null;

    private void BeginDictation()
    {
        var local = SpeechEngines.For(BuildOptions("").Model).IsLocal;
        var apiKey = SettingsStore.ResolveApiKey(Settings);
        if (local ? !LocalModels.Installed : apiKey is null)
        {
            ResetGesture();
            Log.Info(local ? "dictation not started: Private mode isn't downloaded" : "dictation not started: no API key");
            _overlay.ShowMessage(local ? "Download Private mode in Settings > Dictation first." : "Add your Gemini API key in Settings first.", OverlayTone.Error);
            SettingsNeeded?.Invoke();
            return;
        }
        if (local) PrivateMode.WarmUp(); // usually loaded already; if not, it loads while the speaker talks
        if (_active is not null) CancelDictation("a new dictation started", announce: false);

        // Where the words are going: the window and cursor now, the text around the cursor (UI Automation) a moment later.
        var settings = Settings;
        var quick = FieldReader.Quick();
        var field = FieldReader.ReadAsync(quick, TimeSpan.FromMilliseconds(400));
        var hints = field.ContinueWith(
            read => SessionHints.For(settings, AppCatalog.Classify(read.Result.ProcessName, read.Result.Title), read.Result.NearCursor, read.Result.Title,
                privateField: read.Result.IsPassword || ScreenTerms.IsPrivateWindow(read.Result.ProcessName, read.Result.Title)),
            TaskScheduler.Default);

        var options = BuildOptions(apiKey ?? "") with { Hints = hints };
        var dictation = new Dictation
        {
            Id = ++_lastStartedId,
            Session = TranscriptionSessions.Start(options),
            Engine = SpeechEngines.For(options.Model),
            Hints = hints,
            Field = field,
            Quick = quick,
            StartedAt = _clock.Elapsed,
            MaxLength = TranscriptionSessions.MaxDuration(options.Model),
            MicWasWarm = Microphone.IsWarm,
        };
        if (dictation.Session is LocalTranscriptionSession localSession) localSession.Trace += line => Log.Info($"private: {line}"); // timings and counts, never words
        dictation.Session.TranscriptChanged += text => _ui.BeginInvoke(() =>
        {
            if (_active == dictation) _overlay.ShowTranscript(text);
        });
        _active = dictation;
        dictation.Listener = OpenMicrophone(dictation);
        Log.Info($"dictation started, trigger={Settings.Trigger}, engine={dictation.Engine.Name}, mic={(dictation.MicWasWarm ? "warm" : "cold")}");

        _overlay.BeginSession(liveText: dictation.Engine.LiveText);
        _lengthTimer.Start();

        // Right Ctrl waits a beat so Ctrl+C never flashes the overlay. Caps Lock and Right Alt have no such clash.
        if (_swallowTrigger) Announce();
        else _announceTimer.Start();
    }

    // A cold mic takes a few hundred milliseconds to open: off the UI thread, so the overlay shows at once.
    private Task<MicListener?> OpenMicrophone(Dictation dictation) => Task.Run(() =>
    {
        try
        {
            return Microphone.Listen(
                pcm =>
                {
                    dictation.Session.AddAudio(pcm);
                    lock (dictation.Audio)
                    {
                        dictation.Audio.Write(pcm);
                        dictation.Tracker.Add(pcm);
                    }
                },
                level => _ui.BeginInvoke(() =>
                {
                    if (_active == dictation) _overlay.SetLevel(level);
                }),
                () => _ui.BeginInvoke(() => OnMicrophoneLive(dictation)),
                PreRoll);
        }
        catch (Exception ex)
        {
            Log.Error("Microphone failed to start", ex);
            _ui.BeginInvoke(() => OnMicrophoneFailed(dictation));
            return (MicListener?)null;
        }
    });

    // Real sound has arrived. Until now the pill said to wait; a cold mic drops what is said before this.
    private void OnMicrophoneLive(Dictation dictation)
    {
        if (_active != dictation || dictation.Live) return;
        dictation.Live = true;
        if (!dictation.MicWasWarm && Settings.ReadySound) Sounds.Ready();
        if (dictation.Announced) ShowRecording(dictation);
    }

    private void OnMicrophoneFailed(Dictation dictation)
    {
        if (_active != dictation) return; // already ended or cancelled
        _active = null;
        _announceTimer.Stop();
        _lengthTimer.Stop();
        dictation.Session.Cancel();
        _ = dictation.Session.DisposeAsync().AsTask();
        ResetGesture();
        _overlay.ShowMessage("Microphone unavailable. Check Windows privacy settings or pick another mic in Settings.", OverlayTone.Error);
        StateChanged?.Invoke(DictationState.Idle);
    }

    // The mic went away mid-dictation (unplugged, driver reset): keep what was said before it did.
    private void OnMicrophoneLost(string reason)
    {
        if (_active is not { } dictation) return;
        Log.Info($"microphone lost mid-dictation: {reason}");
        dictation.MicLost = true;
        ResetGesture();
        EndDictation(automatic: true);
    }

    private async void Announce()
    {
        _announceTimer.Stop();
        if (_active is not { } dictation) return;

        // By the text cursor when the app says where it is; the Win32 caret is instant, UI Automation takes a moment.
        Rect? caret = null;
        if (Settings.PillAtCursor)
        {
            caret = dictation.Quick.Caret;
            if (caret is null && await Task.WhenAny(dictation.Field, Task.Delay(80)) == dictation.Field) caret = dictation.Field.Result.Caret;
            if (_active != dictation) return;
        }
        _overlay.Anchor(caret);
        dictation.Announced = true;
        ShowRecording(dictation);
        StateChanged?.Invoke(DictationState.Listening);
    }

    private void ShowRecording(Dictation dictation)
    {
        if (!dictation.Live && !dictation.MicWasWarm) _overlay.ShowWaitingForMic();
        else if (dictation.HandsFree) _overlay.ShowHandsFree(TriggerName);
        else _overlay.ShowListening();
    }

    private void EnterHandsFree()
    {
        if (_active is not { } dictation) return;
        dictation.HandsFree = true;
        dictation.HandsFreeWindow = NativeMethods.GetForegroundWindow();
        dictation.HandsFreeField = FieldReader.FocusedIdAsync(TimeSpan.FromMilliseconds(400));
        ShowRecording(dictation);
    }

    // Where a hands-free dictation that ended by itself may paste: the very field it began in. Another tab or channel in the
    // same window has the same window handle, so the field's UI Automation id decides; unknown means no.
    private static async Task<bool> StillWhereItBeganAsync(Dictation dictation, InsertTarget target)
    {
        if (target.Window != dictation.HandsFreeWindow) return false;
        var then = dictation.HandsFreeField is { } read ? await read : null;
        var now = await target.FieldId;
        return then is not null && now is not null && Automation.Compare(then, now);
    }

    private void ResetGesture()
    {
        lock (_gate) _gesture.Reset();
    }

    /// <param name="automatic">Dhun ended it (length cap, long silence, lost mic), not the user's key.</param>
    private void EndDictation(bool automatic)
    {
        if (_active is not { } dictation) return;
        _active = null;
        _announceTimer.Stop();
        _lengthTimer.Stop();

        var target = _inserter.CaptureTarget(); // the window focused at release is the destination
        _overlay.ShowFinishing();
        StateChanged?.Invoke(DictationState.Finishing);

        var previous = _pasteTurn;
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pasteTurn = turn.Task;
        _ = FinishAsync(dictation, target, automatic, previous, turn);
    }

    private async Task FinishAsync(Dictation dictation, InsertTarget target, bool automatic, Task previousTurn, TaskCompletionSource turn)
    {
        RecentDictation? recent = null;
        var released = Stopwatch.StartNew();
        var metric = new MetricDraft(dictation.Engine.Name, dictation.MicWasWarm);
        try
        {
            await Task.Delay(TailCapture);
            if (dictation.Listener is { } opening)
            {
                MicListener? listener = null;
                try
                {
                    listener = await opening.WaitAsync(TimeSpan.FromSeconds(4)); // a stuck audio service must not hold up every later paste
                }
                catch (TimeoutException)
                {
                    Log.Error("The microphone took over 4 s to open");
                    _ = opening.ContinueWith(late => late.Result?.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                }
                if (listener is not null) await listener.StopAsync();
            }

            // The recording is kept before anything else can fail, so these words can always be tried again.
            byte[] audio;
            lock (dictation.Audio) audio = dictation.Audio.ToArray();
            var heard = SpeechDetector.Analyze(audio);
            recent = Remember(audio);
            metric.Heard = heard;
            Log.Info($"heard {heard.Length.TotalSeconds:F1}s: speech {heard.Speech.TotalSeconds:F1}s, floor {heard.NoiseFloorDb:F0} dBFS, " +
                     $"voice {heard.SpeechLevelDb:F0} dBFS, mic warm-up {heard.LeadingSilence.TotalMilliseconds:F0} ms");

            var (result, failure) = await FinishSessionAsync(dictation);
            if (result is not null) RecordUsage(result, dictation.Engine);

            // Live's cleanup sometimes drops words the speaker meant (a phrase in 1 of 5 of one user's dictations,
            // 2026-10-23), but its own raw guess still has them. Pasted tidied, those score as well as asking Economy again
            // (Dhun Bench v2 replay: 1.2% WER on dictation either way, 13.2% against 14.2% on every set) and cost no wait,
            // where Economy's answer took about 2 s more. WriterCheck, unlike DeletionGuard, doesn't mistake false starts
            // and spoken corrections for lost words (on dictation: 3 alarms, all real, against 6). A raw guess much shorter
            // than the final may not cover the whole turn: then the other engine is still asked.
            if (result is { IsPartial: false, RawText: { } guess } && Settings.SmartCleanup && !dictation.Engine.IsLocal
                && UsageLog.CountWords(guess) >= UsageLog.CountWords(result.Text) * 0.9 && !WriterCheck.Keeps(guess, result.Text))
            {
                Log.Info($"the cleanup dropped {WriterCheck.MissingRun(guess, result.Text)} words in a row: pasting the words as heard, tidied");
                metric.SecondOpinion = true;
                result = result with { Text = WriterCheck.Tidy(guess) };
            }

            // The other engine gets the same audio when the first failed, heard nothing while there was speech, lost the end,
            // or (Live) cleaned away a sentence the speaker said.
            if (NeedsSecondOpinion(dictation.Engine, result, failure, heard, Settings.SmartCleanup) is { } why)
            {
                // No connection: Private mode, if it's installed, hears the same audio on this PC. Otherwise the other Gemini engine.
                var fallback = failure?.Kind is TranscriptionErrorKind.Network or TranscriptionErrorKind.Timeout && LocalModels.Installed
                    ? SpeechEngines.Private
                    : dictation.Engine == SpeechEngines.Live ? SpeechEngines.Economy : SpeechEngines.Live;
                Log.Info($"second opinion from {fallback.Name}: {why}");
                metric.SecondOpinion = true;
                if (Visible(dictation)) _overlay.ShowWorking(result is null ? "Trying the other engine" : "Checking every word made it");
                var hints = await dictation.Hints;
                var second = await TranscribeResultAsync(audio, fallback, hints);
                if (second is not null && Better(second, result))
                {
                    Log.Info($"using {fallback.Name}'s answer");
                    result = second;
                    failure = null;
                }
            }

            metric.ReadyMs = (int)released.ElapsedMilliseconds;
            metric.AudioSeconds = heard.Length.TotalSeconds;
            if (result is null)
            {
                var kind = failure?.Kind ?? TranscriptionErrorKind.Protocol;
                metric.Outcome = kind == TranscriptionErrorKind.NoSpeech || !heard.HasSpeech ? "NoSpeech" : "Failed";
                Log.Error($"Transcription failed ({kind})", failure);
                if (Visible(dictation)) ShowFailure(kind, failure, heard, dictation);
                else if (heard.HasSpeech)
                    _deferredNotice = ("Your previous dictation couldn't be transcribed. Its recording is kept: Try last dictation again in the tray.", OverlayTone.Error);
                return;
            }

            var verdict = SpeechGate.Judge(heard, result.Text);
            if (verdict != SpeechVerdict.Speech)
            {
                metric.Outcome = "NoSpeech";
                // Text from a quiet room is invented, however sure the model sounds. Never paste it; keep it for Copy last dictation.
                Log.Info($"dictation not pasted: {verdict} ({UsageLog.CountWords(result.Text)} words in {heard.Length.TotalSeconds:F1}s)");
                if (verdict == SpeechVerdict.Doubtful)
                {
                    recent.Text = result.Text;
                    LastTranscript = result.Text;
                }
                if (Visible(dictation)) ShowNoSpeech(verdict, heard, dictation);
                return;
            }

            await previousTurn; // an earlier dictation still finishing pastes first
            var context = await dictation.Field;
            var sessionHints = await dictation.Hints;
            recent.Hints = sessionHints;

            // Right after a paste, "scratch that" or "make it shorter" changes that paste instead of typing the words.
            if (Settings.VoiceEdits && _lastPaste is { } last && DateTime.UtcNow - last.At < EditWindow)
            {
                var command = VoiceEdit.Parse(result.Text, last.Text, sessionHints.App);
                var heardRaw = false;
                // The raw guess counts only when it is complete: one that lagged behind the final can look like a command
                // ("change Friday to Monday after lunch because...") when the whole sentence wasn't one.
                if (command is null && result.RawText is { } raw && UsageLog.CountWords(raw) >= UsageLog.CountWords(result.Text)
                    && VoiceEdit.Parse(raw, last.Text, sessionHints.App) is { } rawCommand)
                {
                    command = rawCommand;
                    heardRaw = true;
                }
                if (command is not null)
                {
                    Log.Info($"spoken edit: {command.Kind}");
                    metric.Outcome = "Edited";
                    if (await EditLastAsync(last, command, dictation) || command.Unmistakable) return;
                    Log.Info("spoken edit couldn't apply; pasting the words as dictation");
                    // SMART cleanup mangles a command it took for a self-correction ("Change Monday to Monday."): type what was said.
                    if (heardRaw) result = result with { Text = result.RawText! };
                }
            }

            var text = await StyleAsync(result.Text, sessionHints, dictation);
            recent.Text = text;
            LastTranscript = text;

            InsertOutcome outcome;
            if (dictation.Locked)
                outcome = LeaveForUser(text, "Windows locked while you were dictating, so nothing was pasted.");
            else if (automatic && dictation.HandsFree && !await StillWhereItBeganAsync(dictation, target))
                outcome = LeaveForUser(text, "Hands-free ended by itself after you'd moved on, so it wasn't pasted.");
            else
                outcome = await _inserter.InsertAsync(text, target, Settings, () => KeysTyped);

            Log.Info($"dictation audio={result.AudioDuration.TotalSeconds:F1}s finalize={result.FinalizeLatency.TotalMilliseconds:F0}ms " +
                     $"partial={result.IsPartial} engine={dictation.Engine.Name} app={sessionHints.App} style={sessionHints.Style} " +
                     $"hints={sessionHints.ScreenTerms.Count} tokens={result.PromptTokens?.ToString() ?? "-"}/{result.OutputTokens?.ToString() ?? "-"} outcome={outcome.Kind}");

            metric.Outcome = outcome.Kind.ToString();
            if (outcome.Kind == InsertOutcomeKind.Pasted)
            {
                metric.PasteMs = (int)released.ElapsedMilliseconds;
                recent.Pasted = true;
                await RememberPasteAsync(context, text, outcome, audio, sessionHints);
                AddToHistory(text, context, dictation.Engine, result.AudioDuration);
            }

            if (Visible(dictation) && !dictation.Locked) _overlay.ShowOutcome(outcome, text, result.IsPartial || dictation.MicLost);
            else if (outcome.Kind != InsertOutcomeKind.Pasted) _deferredNotice = (outcome.Message, OverlayTone.Error);
        }
        catch (Exception ex)
        {
            metric.Outcome = "Failed";
            Log.Error("Dictation failed", ex);
            if (Visible(dictation))
                _overlay.ShowMessage(recent?.Text is null
                    ? "Something went wrong. Your recording is kept: Try last dictation again in the tray."
                    : "Something went wrong. Copy last dictation in the tray has your text.", OverlayTone.Error);
        }
        finally
        {
            turn.TrySetResult();
            RecordMetric(metric);
            if (_active is null) StateChanged?.Invoke(DictationState.Idle);
            if (dictation.Id == _lastStartedId) _ = ShowDeferredNoticeSoonAsync();
        }
    }

    private InsertOutcome LeaveForUser(string text, string why) =>
        _inserter.OfferForManualPaste(text)
            ? new(InsertOutcomeKind.OnClipboard, $"{why} It's on your clipboard: press Ctrl+V.")
            : new(InsertOutcomeKind.ClipboardBusy, $"{why} Copy last dictation in the tray has it.");

    // An earlier dictation's problem, held while another was recording: shown once the pill is free, after the newest
    // dictation's own outcome has had a moment.
    private async Task ShowDeferredNoticeSoonAsync()
    {
        if (_deferredNotice is null) return;
        await Task.Delay(1800);
        ShowDeferredNotice();
    }

    private void ShowDeferredNotice()
    {
        if (_active is not null || _deferredNotice is not { } notice) return;
        _deferredNotice = null;
        _overlay.Anchor(null);
        _overlay.ShowMessage(notice.Message, notice.Tone);
    }

    private void RecordMetric(MetricDraft draft)
    {
        if (draft.Heard is not { } heard) return; // never got as far as the audio: nothing to say about it
        Metrics.Add(new DictationMetric(
            DateTimeOffset.Now, draft.Engine, Math.Round(draft.AudioSeconds, 1), draft.ReadyMs, draft.PasteMs, draft.MicWarm,
            heard.HasSpeech && double.IsFinite(heard.SpeechLevelDb) ? Math.Round(heard.SpeechLevelDb) : null,
            double.IsFinite(heard.NoiseFloorDb) ? Math.Round(heard.NoiseFloorDb) : null,
            draft.Outcome, draft.SecondOpinion));
        try
        {
            _metricsStore.Save(Metrics);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Metrics not saved", ex);
        }
        UsageChanged?.Invoke();
    }

    /// <summary>What one dictation's numbers come to, filled in as it goes.</summary>
    private sealed class MetricDraft(string engine, bool micWarm)
    {
        public string Engine { get; } = engine;

        public bool MicWarm { get; } = micWarm;

        public SpeechStats? Heard { get; set; }

        public double AudioSeconds { get; set; }

        public int ReadyMs { get; set; }

        public int? PasteMs { get; set; }

        public string Outcome { get; set; } = "Failed";

        public bool SecondOpinion { get; set; }
    }

    // Only the newest dictation, with nobody recording, may speak through the pill.
    private bool Visible(Dictation dictation) => _active is null && dictation.Id == _lastStartedId;

    private static async Task<(TranscriptionResult? Result, TranscriptionException? Failure)> FinishSessionAsync(Dictation dictation)
    {
        try
        {
            return (await dictation.Session.FinishAsync(), null);
        }
        catch (TranscriptionException ex)
        {
            return (null, ex);
        }
        finally
        {
            await dictation.Session.DisposeAsync();
        }
    }

    private static string? NeedsSecondOpinion(SpeechEngine engine, TranscriptionResult? result, TranscriptionException? failure, SpeechStats heard, bool smartCleanup)
    {
        if (engine.IsLocal) return null; // Private mode checks its own writing, and never sends the audio anywhere
        if (result is { IsPartial: true }) return "the first answer may be incomplete";
        // Reached only when the raw guess couldn't stand in (see FinishAsync): it looked incomplete.
        if (result is { RawText: { } raw } && smartCleanup && !WriterCheck.Keeps(raw, result.Text))
            return $"the cleanup dropped {WriterCheck.MissingRun(raw, result.Text)} words in a row";
        if (failure is null || !heard.HasSpeech) return null; // nobody spoke: nothing worth asking again
        return failure.Kind switch
        {
            TranscriptionErrorKind.NoSpeech => "no words came back, but there was speech",
            TranscriptionErrorKind.InvalidKey => null, // the same key fails everywhere
            _ => $"{failure.Kind}",
        };
    }

    // A second answer wins when there was no first, the first was cut short, or it keeps more of what the speaker said.
    private static bool Better(TranscriptionResult second, TranscriptionResult? first)
    {
        if (first is null) return true;
        if (first.IsPartial) return second.Text.Length >= first.Text.Length * 0.8;
        return first.RawText is { } raw && DeletionGuard.MissingRun(raw, second.Text) < DeletionGuard.MissingRun(raw, first.Text);
    }

    private void ShowFailure(TranscriptionErrorKind kind, TranscriptionException? failure, SpeechStats heard, Dictation dictation)
    {
        // A press too short, or too early for a cold mic, fails in odd ways ("Precondition check failed"): say what happened.
        if (kind == TranscriptionErrorKind.NoSpeech || (!heard.HasSpeech && kind != TranscriptionErrorKind.InvalidKey))
        {
            ShowNoSpeech(heard.IsDigitalSilence ? SpeechVerdict.MicSilent : SpeechVerdict.NoSpeech, heard, dictation);
            return;
        }
        var reason = failure?.UserMessage ?? "Transcription failed.";
        _overlay.ShowMessage(kind == TranscriptionErrorKind.InvalidKey ? reason : $"{reason} Your recording is kept: Try last dictation again in the tray.", OverlayTone.Error);
    }

    private void ShowNoSpeech(SpeechVerdict verdict, SpeechStats heard, Dictation dictation)
    {
        var message = verdict switch
        {
            // A cold mic sends silence for its first half second or so: a quick press ends before it starts.
            SpeechVerdict.MicSilent when !dictation.Live => "The mic hadn't started yet. Hold the key until the pill says Listening, then talk.",
            SpeechVerdict.MicSilent => "Your microphone sent only silence. Check that it isn't muted.",
            SpeechVerdict.Doubtful => "Didn't hear that clearly, so nothing was pasted. Copy last dictation in the tray has it.",
            _ when heard.Length < TimeSpan.FromSeconds(1) => "That was too short to hear anything.",
            _ => "No speech heard.",
        };
        _overlay.ShowMessage(message, verdict == SpeechVerdict.MicSilent ? OverlayTone.Error : OverlayTone.Neutral);
    }

    private RecentDictation Remember(byte[] audio)
    {
        var recent = new RecentDictation { At = DateTime.Now, Audio = audio, Hints = SessionHints.None };
        _recent.Insert(0, recent);
        if (_recent.Count > RecentCapacity) _recent.RemoveAt(_recent.Count - 1);
        return recent;
    }

    // Casual and lowercase are punctuation rules applied here. The prompt style is a quick text-only pass with
    // Flash-Lite on either engine: asking for it inside the audio request only tidied the words (probe, 2026-10-14).
    private async Task<string> StyleAsync(string text, SessionHints hints, Dictation dictation)
    {
        if (hints.Style == WritingStyle.Prompt)
        {
            // Private mode keeps the text on this PC too, so the prompt pass (Flash-Lite) is skipped there.
            if (dictation.Engine.IsLocal || UsageLog.CountWords(text) < PromptMinWords || SettingsStore.ResolveApiKey(Settings) is not { } apiKey) return text;
            if (Visible(dictation)) _overlay.ShowWorking("Writing the prompt");
            try
            {
                return await TextRewriter.RewriteAsync(BuildOptions(apiKey), TextRewriter.PromptInstruction, text, TimeSpan.FromSeconds(6));
            }
            catch (TranscriptionException ex)
            {
                Log.Error($"Prompt style skipped ({ex.Kind})", ex);
                return text;
            }
        }
        return StyleRules.Apply(text, hints.Style, Settings.Vocabulary.Concat(hints.ScreenTerms));
    }

    private async Task RememberPasteAsync(FieldContext context, string text, InsertOutcome outcome, byte[]? audio, SessionHints hints)
    {
        _watcher?.Dispose();
        _watcher = null;
        if (outcome.Shaped.Length == 0)
        {
            _lastPaste = null; // nothing went in, so there is nothing to edit
            return;
        }

        await Task.Delay(120); // let the paste land before reading where the cursor ended up
        var after = await FieldReader.ReadAsync(FieldReader.Quick(), TimeSpan.FromMilliseconds(300));
        var field = after.FieldId is not null ? after : context;
        _lastPaste = new LastPaste(field, text, outcome.Shaped, outcome.SingleLine, DateTime.UtcNow, outcome.KeysAtPaste, audio, hints);

        if (Settings.LearnFromFixes && field.FieldId is { } id && hints.App != AppKind.Terminal)
            _watcher = new CorrectionWatcher(id, outcome.Shaped, fixes => _ui.BeginInvoke(() => Learn(fixes)));
    }

    private void Learn(IReadOnlyList<LearnedCorrection> fixes)
    {
        var updated = Settings.Clone();
        var added = CorrectionMemory.Remember(updated, fixes);
        ApplySettings(updated);
        SettingsLearned?.Invoke(updated);
        Log.Info($"learned {fixes.Count} fix(es), {added.Count} new dictionary word(s)"); // never the words themselves
        if (added.Count > 0 && _active is null) _overlay.ShowLearned(string.Join(", ", added));
    }

    private void AddToHistory(string text, FieldContext context, SpeechEngine engine, TimeSpan audio)
    {
        if (!Settings.KeepHistory) return;
        try
        {
            _history.Add(new HistoryEntry(DateTimeOffset.Now, text, context.ProcessName, engine.Name, audio.TotalSeconds));
            HistoryChanged?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Log.Error("History not saved", ex);
        }
    }

    // "Scratch that", "change X to Y", "make it shorter", "try that again": only when the last paste is still exactly
    // where Dhun left it, so an edit never lands on the wrong text. False when it couldn't be applied at all.
    private async Task<bool> EditLastAsync(LastPaste last, EditCommand command, Dictation dictation)
    {
        if (await WhyNotInPlaceAsync(last) is { } reason)
        {
            Log.Info($"spoken edit skipped: {reason}");
            if (command.Unmistakable) Say(dictation, "Couldn't find your last dictation. Select it and edit it by hand.", OverlayTone.Error);
            return false;
        }

        string? text;
        try
        {
            switch (command.Kind)
            {
                case EditKind.Undo:
                    text = "";
                    break;
                case EditKind.Replace:
                    text = VoiceEdit.ApplyReplace(last.Text, command.Find!, command.Replacement!);
                    break;
                case EditKind.Rewrite or EditKind.Retry when dictation.Engine.IsLocal:
                    // A rewrite would send the text to Gemini; a retry would hear the same audio the same way.
                    Say(dictation, command.Kind == EditKind.Rewrite
                        ? "Private mode keeps your text on this PC, so it doesn't rewrite. Live and Economy do."
                        : "Private mode would hear it the same way. Say \"scratch that\" and dictate it again.", OverlayTone.Neutral);
                    return true;
                case EditKind.Rewrite when SettingsStore.ResolveApiKey(Settings) is { } apiKey:
                    if (Visible(dictation)) _overlay.ShowWorking("Editing");
                    text = await TextRewriter.RewriteAsync(BuildOptions(apiKey), command.Instruction!, last.Text, TimeSpan.FromSeconds(8));
                    break;
                case EditKind.Retry when last.Audio is { } audio:
                    if (Visible(dictation)) _overlay.ShowWorking("Trying again with Live");
                    text = (await TranscribeResultAsync(audio, SpeechEngines.Live, last.Hints))?.Text;
                    if (text is null)
                    {
                        Say(dictation, "Couldn't try that again. Your text is unchanged.", OverlayTone.Error);
                        return true;
                    }
                    text = StyleRules.Apply(text, last.Hints.Style, Settings.Vocabulary);
                    break;
                default:
                    text = null;
                    break;
            }
        }
        catch (TranscriptionException ex)
        {
            Log.Error($"Spoken edit failed ({ex.Kind})", ex);
            Say(dictation, $"{ex.UserMessage} Your text is unchanged.", OverlayTone.Error);
            return true;
        }

        if (text is null)
        {
            Say(dictation, "Nothing to change in your last dictation.", OverlayTone.Neutral);
            return true;
        }
        if (await WhyNotInPlaceAsync(last) is { } moved) // the model took a moment: check again right before touching the text
        {
            Log.Info($"spoken edit skipped after the edit was ready: {moved}");
            Say(dictation, "Couldn't find your last dictation. Select it and edit it by hand.", OverlayTone.Error);
            return true;
        }

        var outcome = await _inserter.ReplaceAsync(last.Shaped, last.Field.FieldId!, last.Field.Window, text, last.SingleLine, Settings, () => KeysTyped);
        if (outcome.Kind != InsertOutcomeKind.Pasted)
        {
            Log.Info($"spoken edit not applied: {outcome.Kind}");
            Say(dictation, outcome.Message, OverlayTone.Error);
            return true;
        }

        LastTranscript = text;
        if (text.Length == 0) _lastPaste = null; // nothing left to edit
        else await RememberPasteAsync(last.Field, text, outcome, last.Audio, last.Hints);
        if (Visible(dictation)) _overlay.ShowEdited(text);
        return true;
    }

    // A message from a finishing dictation: shown now if nothing is recording, kept for later if it matters.
    private void Say(Dictation dictation, string message, OverlayTone tone)
    {
        if (Visible(dictation)) _overlay.ShowMessage(message, tone);
        else if (tone == OverlayTone.Error) _deferredNotice = (message, tone);
    }

    // Null when the last paste is still exactly where Dhun left it: the same window and field, no typing since, and the
    // text right before the cursor still ends with the paste. Fields that can't show the text at the cursor are never
    // edited: the caret staying put proved nothing when a mouse click had moved it. Otherwise the reason, for the log.
    private async Task<string?> WhyNotInPlaceAsync(LastPaste last)
    {
        if (last.Field.FieldId is not { } id) return "can't read the field";
        if (NativeMethods.GetForegroundWindow() != last.Field.Window) return "another window";
        if (KeysTyped != last.KeysTyped) return "keys typed since the paste";
        var now = await FieldReader.ReadAsync(FieldReader.Quick(), TimeSpan.FromMilliseconds(350));
        if (now.FieldId is not { } nowId || !Automation.Compare(id, nowId)) return "another field";
        if (!now.CursorKnown || now.TextBefore is not { } before) return "can't read the text at the cursor";
        return FieldReader.EndsWith(before, last.Shaped) ? null : "text before the cursor changed";
    }

    private async Task<string?> TranscribeAsync(byte[] audio, SpeechEngine engine, SessionHints hints, string why)
    {
        var result = await TranscribeResultAsync(audio, engine, hints, showErrors: true);
        if (result is not null) Log.Info($"{why} with {engine.Name}: audio={result.AudioDuration.TotalSeconds:F1}s finalize={result.FinalizeLatency.TotalMilliseconds:F0}ms");
        return result?.Text;
    }

    // The kept audio through an engine of choice: for retries, and for a second opinion when the first engine failed.
    private async Task<TranscriptionResult?> TranscribeResultAsync(byte[] pcm, SpeechEngine engine, SessionHints hints, bool showErrors = false)
    {
        var apiKey = SettingsStore.ResolveApiKey(Settings);
        if (apiKey is null && !engine.IsLocal) return null;
        try
        {
            var options = BuildOptions(apiKey ?? "") with { Model = engine.Model, Hints = Task.FromResult(hints) };
            await using var session = TranscriptionSessions.Start(options);
            const int chunk = 2048;
            for (var offset = 0; offset < pcm.Length; offset += chunk)
                session.AddAudio(pcm.AsSpan(offset, Math.Min(chunk, pcm.Length - offset)));
            var result = await session.FinishAsync(TimeSpan.FromSeconds(20 + pcm.Length / 32_000.0 / 4));
            RecordUsage(result, engine);
            return result;
        }
        catch (TranscriptionException ex)
        {
            Log.Error($"{engine.Name} transcription failed ({ex.Kind})", ex);
            if (showErrors) _overlay.ShowMessage(ex.UserMessage, OverlayTone.Error);
            return null;
        }
    }

    private void CancelDictation(string reason, bool announce)
    {
        var dictation = _active;
        _active = null;
        _announceTimer.Stop();
        _lengthTimer.Stop();
        if (dictation is not null)
        {
            dictation.Listener?.ContinueWith(opened => opened.Result?.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            dictation.Session.Cancel();
            _ = dictation.Session.DisposeAsync().AsTask();
            Log.Info($"dictation cancelled ({reason})");

            // Cancelled isn't forgotten: words already said stay in memory for Try last dictation again, never pasted.
            byte[]? said = null;
            lock (dictation.Audio)
            {
                if (dictation.Tracker.HasSpeech) said = dictation.Audio.ToArray();
            }
            if (said is not null)
                Remember(said).Hints = dictation.Hints.IsCompletedSuccessfully ? dictation.Hints.Result : SessionHints.None;
        }

        if (announce) _overlay.ShowMessage("Cancelled. Nothing was pasted.", OverlayTone.Neutral);
        else _overlay.HideNow();
        StateChanged?.Invoke(DictationState.Idle);
    }

    private void CheckLength()
    {
        if (_active is not { } dictation)
        {
            _lengthTimer.Stop();
            return;
        }

        var left = dictation.MaxLength - (_clock.Elapsed - dictation.StartedAt);
        if (left <= TimeSpan.Zero)
        {
            Log.Info("dictation reached the length limit");
            ResetGesture();
            EndDictation(automatic: true);
            return;
        }
        if (left <= TimeSpan.FromSeconds(30)) _overlay.ShowTimeLeft(left);

        if (!dictation.HandsFree) return;
        TimeSpan silent;
        bool spoke;
        lock (dictation.Audio)
        {
            silent = dictation.Tracker.SinceSpeech;
            spoke = dictation.Tracker.HasSpeech;
        }
        if (silent < HandsFreeSilence) return;
        ResetGesture();
        if (spoke)
        {
            Log.Info("hands-free ended after a long silence");
            EndDictation(automatic: true);
        }
        else
        {
            CancelDictation("hands-free with nothing said", announce: false);
            _overlay.ShowMessage("Hands-free stopped: nothing was said for 30 seconds.", OverlayTone.Neutral);
        }
    }

    // Counts only, so the Home page can show how much you dictate and roughly what it costs.
    private void RecordUsage(TranscriptionResult result, SpeechEngine engine)
    {
        var cost = engine.EstimateCost(result.AudioDuration, result.PromptTokens, result.OutputTokens);
        Usage.Add(DateOnly.FromDateTime(DateTime.Now), result.AudioDuration, UsageLog.CountWords(result.Text), cost);
        try
        {
            _usageStore.Save(Usage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Usage counts not saved", ex);
        }
        UsageChanged?.Invoke();
    }

    private TranscriptionOptions BuildOptions(string apiKey) => new()
    {
        ApiKey = apiKey,
        Model = string.IsNullOrWhiteSpace(Settings.Model) ? TranscriptionOptions.DefaultModel : Settings.Model,
        Cleanup = Settings.SmartCleanup ? CleanupMode.Smart : CleanupMode.Verbatim,
        LanguageCodes = Settings.LanguageCodes,
        CustomVocabulary = Settings.Vocabulary
            .Where(term => !string.IsNullOrWhiteSpace(term))
            .Select(term => term.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToList(),
    };

    /// <summary>One press of the key, from the first sound to the paste.</summary>
    private sealed class Dictation
    {
        public required int Id { get; init; }

        public required ITranscriptionSession Session { get; init; }

        public required SpeechEngine Engine { get; init; }

        public required Task<SessionHints> Hints { get; init; }

        public required Task<FieldContext> Field { get; init; }

        public required FieldContext Quick { get; init; }

        public required TimeSpan StartedAt { get; init; }

        public required TimeSpan MaxLength { get; init; }

        /// <summary>The mic was already open, so the first word (and the moment before the press) was heard.</summary>
        public required bool MicWasWarm { get; init; }

        /// <summary>Every byte the mic delivered, kept so the dictation can be retried whatever happens. Lock it to touch it.</summary>
        public MemoryStream Audio { get; } = new();

        /// <summary>Speech and silence as they happen, for ending a forgotten hands-free dictation. Guarded by <see cref="Audio"/>.</summary>
        public SpeechTracker Tracker { get; } = new();

        public Task<MicListener?>? Listener { get; set; }

        /// <summary>Real sound has arrived from the mic.</summary>
        public bool Live { get; set; }

        public bool Announced { get; set; }

        public bool HandsFree { get; set; }

        /// <summary>Where hands-free began: if it ends by itself, it pastes only there.</summary>
        public IntPtr HandsFreeWindow { get; set; }

        /// <summary>The field hands-free began in: another tab or channel in the same window is somewhere else.</summary>
        public Task<int[]?>? HandsFreeField { get; set; }

        /// <summary>Windows locked mid-dictation: transcribe it, leave it on the clipboard, paste nothing.</summary>
        public bool Locked { get; set; }

        public bool MicLost { get; set; }
    }
}
