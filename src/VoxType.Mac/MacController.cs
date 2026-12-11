using System.Diagnostics;
using Avalonia.Threading;
using SharpHook.Data;
using VoxType.Core.Audio;
using VoxType.Core.Context;
using VoxType.Core.Diagnostics;
using VoxType.Core.Input;
using VoxType.Core.Settings;
using VoxType.Core.Text;
using VoxType.Core.Transcription;
using VoxType.Core.Usage;
using VoxType.Local;
using VoxType.Mac.Platform;
using VoxType.Mac.UI;

namespace VoxType.Mac;

/// <summary>
/// The Mac's dictation loop: trigger key → microphone + speech engine → pill → paste into the app in front. The same rules
/// as the Windows app's DictationController, which has more around the paste (screen hints, spoken edits, learning,
/// history): the recording is kept from the first moment, Live's dropped words are pasted as heard, a failed engine gets
/// a second opinion, and text from a quiet room is never pasted. Runs on the UI thread; key events arrive on the hook's
/// thread, so the gesture lives behind <see cref="_gate"/>.
/// </summary>
internal sealed class MacController : IDisposable
{
    private static readonly TimeSpan TailCapture = TimeSpan.FromMilliseconds(150); // people let go a beat early
    private static readonly TimeSpan PreRoll = TimeSpan.FromMilliseconds(300); // a word started with the key press
    private static readonly TimeSpan HandsFreeSilence = TimeSpan.FromSeconds(30);
    private const int RecentCapacity = 10;

    private readonly SettingsStore _store;
    private readonly UsageStore _usageStore = new();
    private readonly MetricsStore _metricsStore = new();
    private readonly GlobalKeys _keys = new();
    private readonly Microphone _mic = new();
    private readonly PillWindow _pill = new();
    private readonly Lock _gate = new();
    private readonly HotkeyGesture _gesture = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _gestureTimer;
    private readonly DispatcherTimer _lengthTimer;
    private readonly List<RecentDictation> _recent = [];
    private KeyCode _trigger; // under _gate
    private bool _pasteLastPress; // under _gate: Shift went down with the key, so this press pastes the last dictation
    private Dictation? _active;
    private int _lastStartedId;
    private Task _pasteTurn = Task.CompletedTask;

    public MacController(SettingsStore store)
    {
        _store = store;
        var firstRun = !File.Exists(store.FilePath);
        Settings = store.Load();
        Settings.Trigger = GlobalKeys.ForMac(Settings.Trigger);
        // A new Mac without a Gemini key starts on Private, which needs none; saving a key in Settings switches to Live.
        if (firstRun && SettingsStore.ResolveApiKey(Settings) is null) Settings.Model = SpeechEngines.Private.Model;
        Usage = _usageStore.Load();
        Metrics = _metricsStore.Load();
        _trigger = GlobalKeys.KeyFor(Settings.Trigger);
        _keys.Handler = OnKey;
        _keys.Stopped += why => Dispatcher.UIThread.Post(() => KeysStopped?.Invoke(why));

        _gestureTimer = new DispatcherTimer();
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
            // A lone short tap: whoever did it probably expected tap-to-talk, so say how it works.
            CancelDictation("single tap", announce: false);
            _pill.ShowMessage($"Hold {TriggerName} and talk. Double-tap it for hands-free.", Tone.Neutral);
        };
        _lengthTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _lengthTimer.Tick += (_, _) => CheckLength();
    }

    /// <summary>True while Dhun listens, for the menu bar icon. Raised on the UI thread.</summary>
    public event Action<bool>? ListeningChanged;

    public event Action? SettingsNeeded;

    /// <summary>The key hook stopped, usually because Accessibility isn't allowed. Raised on the UI thread.</summary>
    public event Action<string>? KeysStopped;

    public AppSettings Settings { get; private set; }

    public UsageLog Usage { get; }

    public MetricsLog Metrics { get; }

    /// <summary>The newest text Dhun produced, pasted or not, for Copy last dictation.</summary>
    public string? LastTranscript { get; private set; }

    public string TriggerName => GlobalKeys.DisplayName(Settings.Trigger);

    public string? SettingsProblem => _store.LoadProblem;

    public bool KeysRunning => _keys.IsRunning;

    /// <summary>The chosen engine can run: Private mode's models are installed, or there is a key for Gemini.</summary>
    public bool ReadyToDictate =>
        SpeechEngines.For(Settings.Model).IsLocal ? LocalModels.Installed : SettingsStore.ResolveApiKey(Settings) is not null;

    /// <summary>Start listening for the key. Without the Accessibility permission this fails and <see cref="KeysStopped"/> says so.</summary>
    public void StartKeys()
    {
        if (!GlobalKeys.Allowed(prompt: false))
        {
            KeysStopped?.Invoke("Accessibility not allowed");
            return;
        }
        _keys.Start();
        Log.Info($"listening for {Settings.Trigger}");
    }

    public void ApplySettings(AppSettings settings)
    {
        var previous = Settings;
        settings.Trigger = GlobalKeys.ForMac(settings.Trigger);
        Settings = settings;
        try
        {
            _store.Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Settings not saved", ex);
            _pill.ShowMessage("Dhun couldn't save your settings. They apply until you quit.", Tone.Error);
        }
        lock (_gate) _trigger = GlobalKeys.KeyFor(settings.Trigger);
        if (previous.StartWithWindows != settings.StartWithWindows) MacSystem.StartAtLogin(settings.StartWithWindows);

        var wasLocal = SpeechEngines.For(previous.Model).IsLocal;
        var isLocal = SpeechEngines.For(settings.Model).IsLocal;
        if (isLocal && !wasLocal) PrivateMode.WarmUp();
        else if (wasLocal && !isLocal) _ = Task.Run(LocalEngine.Shared.Unload);
    }

    public void ShowReady() => _pill.ShowMessage($"Dhun is ready. Hold {TriggerName} and talk.", Tone.Neutral);

    public void ShowMessage(string message, bool error) => _pill.ShowMessage(message, error ? Tone.Error : Tone.Neutral);

    public void CopyLastTranscript()
    {
        if (LastTranscript is null)
        {
            _pill.ShowMessage("Nothing to copy yet. Dictate something first.", Tone.Neutral);
            return;
        }
        Paster.Copy(LastTranscript);
        _pill.ShowMessage("Copied. Paste it with ⌘V.", Tone.Success);
    }

    /// <summary>
    /// The last dictation again, where the cursor is now (Shift + the dictation key, or the menu bar). Works with history
    /// off: the last few dictations stay in memory while Dhun runs. One that failed is transcribed again first.
    /// </summary>
    public async Task PasteLastAsync()
    {
        if (_active is not null) return;
        var target = FrontApp.Current();
        var recent = _recent.FirstOrDefault();
        var text = recent is null ? LastTranscript : recent.Text;
        if (text is null && recent is not null)
        {
            var engine = SpeechEngines.For(Settings.Model).IsLocal ? SpeechEngines.Private : SpeechEngines.Live;
            _pill.ShowWorking($"Transcribing your last dictation with {engine.Name}");
            text = (await TranscribeAsync(recent.Audio, engine, showErrors: true))?.Text;
            if (text is null) return;
            recent.Text = text;
            LastTranscript = text;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            _pill.ShowMessage("Nothing to paste yet. Dictate something first.", Tone.Neutral);
            return;
        }
        var (result, why) = await Paster.PasteAsync(Shape(text, target), target);
        Log.Info($"last dictation pasted again: outcome={result}");
        if (result == PasteResult.Pasted) _pill.HideNow();
        else _pill.ShowMessage(why!, Tone.Error);
    }

    public void Dispose()
    {
        _keys.Dispose();
        _gestureTimer.Stop();
        _lengthTimer.Stop();
        _active?.Session.Cancel();
        _mic.Dispose();
        _pill.Close();
    }

    // On the hook's thread: decide fast, post the work.
    private bool OnKey(KeyEvent key)
    {
        var now = _clock.Elapsed;
        lock (_gate)
        {
            // Dhun's own Cmd+V.
            if (DateTime.UtcNow < Paster.PostingUntil && key.Key is KeyCode.VcLeftMeta or KeyCode.VcV) return false;

            if (key.Key == _trigger)
            {
                if (key.IsDown && !_pasteLastPress && _gesture.Phase == GesturePhase.Idle && key.Shift)
                {
                    _pasteLastPress = true;
                    Dispatcher.UIThread.Post(() => _ = PasteLastAsync());
                    return false;
                }
                if (_pasteLastPress)
                {
                    if (!key.IsDown) _pasteLastPress = false;
                    return false;
                }
                if (key.IsDown && _gesture.ReleaseWasLost(now)) Post(_gesture.TriggerUp(_gesture.LastTriggerEvent));
                Post(key.IsDown ? _gesture.TriggerDown(now) : _gesture.TriggerUp(now));
                if (_gesture.Deadline is not null) Dispatcher.UIThread.Post(ScheduleGestureTimeout);
                return false; // modifier keys pass through: alone they do nothing in apps
            }

            if (!key.IsDown || _gesture.Phase == GesturePhase.Idle) return false;
            if (key.Key == KeyCode.VcEscape)
            {
                Post(_gesture.Escape(), "Esc", announceCancel: true);
                return true; // while recording, Esc belongs to Dhun
            }
            Post(_gesture.OtherKeyDown(), $"another key, {key.Key}");
            return false;
        }
    }

    private void Post(GestureAction action, string? cancelReason = null, bool announceCancel = false)
    {
        if (action == GestureAction.None) return;
        Dispatcher.UIThread.Post(() => Handle(action, cancelReason, announceCancel));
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
                    if (_active is { } dictation)
                    {
                        dictation.HandsFree = true;
                        _pill.ShowListening($"Hands-free. Tap {TriggerName} to finish.");
                    }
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
            _pill.ShowMessage("Something went wrong starting that dictation. Try again.", Tone.Error);
            ListeningChanged?.Invoke(false);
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

    private void ResetGesture()
    {
        lock (_gate) _gesture.Reset();
    }

    private void BeginDictation()
    {
        var engine = SpeechEngines.For(Settings.Model);
        var apiKey = SettingsStore.ResolveApiKey(Settings);
        if (engine.IsLocal ? !LocalModels.Installed : apiKey is null)
        {
            ResetGesture();
            Log.Info(engine.IsLocal ? "dictation not started: Private mode isn't downloaded" : "dictation not started: no API key");
            _pill.ShowMessage(engine.IsLocal ? "Download Private mode in Settings first." : "Add your Gemini API key in Settings first.", Tone.Error);
            SettingsNeeded?.Invoke();
            return;
        }
        if (engine.IsLocal) PrivateMode.WarmUp(); // usually loaded already; if not, it loads while the speaker talks
        if (_active is not null) CancelDictation("a new dictation started", announce: false);

        var target = FrontApp.Current();
        var app = AppCatalog.Classify(target?.Name, null);
        var hints = SessionHints.For(Settings, app, null, null);
        var options = BuildOptions(apiKey ?? "") with { Hints = Task.FromResult(hints) };
        var dictation = new Dictation
        {
            Id = ++_lastStartedId,
            Session = TranscriptionSessions.Start(options),
            Engine = engine,
            Hints = hints,
            StartedAt = _clock.Elapsed,
            MaxLength = TranscriptionSessions.MaxDuration(options.Model),
            MicWasWarm = _mic.IsOpen,
            StartedIn = target?.Pid,
        };
        dictation.Sink = pcm =>
        {
            dictation.Session.AddAudio(pcm);
            double level;
            lock (dictation.Audio)
            {
                dictation.Audio.Write(pcm);
                dictation.Tracker.Add(pcm);
                level = Level(pcm);
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (_active == dictation) _pill.SetLevel(level);
            });
        };
        if (dictation.Session is LocalTranscriptionSession local) local.Trace += line => Log.Info($"private: {line}"); // timings and counts, never words
        dictation.Session.TranscriptChanged += text => Dispatcher.UIThread.Post(() =>
        {
            if (_active == dictation) _pill.ShowTranscript(text);
        });
        _active = dictation;
        dictation.Listener = Task.Run(() => OpenMicrophone(dictation));
        Log.Info($"dictation started, trigger={Settings.Trigger}, engine={engine.Name}, app={app}, mic={(dictation.MicWasWarm ? "warm" : "cold")}");

        _pill.ShowListening();
        _lengthTimer.Start();
        ListeningChanged?.Invoke(true);
    }

    private bool OpenMicrophone(Dictation dictation)
    {
        try
        {
            _mic.Start(dictation.Sink, PreRoll);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Microphone failed to start", ex);
            Dispatcher.UIThread.Post(() =>
            {
                if (_active != dictation) return;
                CancelDictation("no microphone", announce: false);
                _pill.ShowMessage("Dhun couldn't open the microphone. Check System Settings > Sound > Input.", Tone.Error);
            });
            return false;
        }
    }

    // RMS of the chunk on a 60 dB scale: -60 dBFS is silent, 0 dBFS is full.
    private static double Level(byte[] pcm)
    {
        double sum = 0;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            var sample = (short)(pcm[i] | pcm[i + 1] << 8) / 32768.0;
            sum += sample * sample;
        }
        var rms = Math.Sqrt(sum / Math.Max(1, pcm.Length / 2));
        return rms <= 0 ? 0 : Math.Clamp((20 * Math.Log10(rms) + 60) / 60, 0, 1);
    }

    private void EndDictation(bool automatic)
    {
        if (_active is not { } dictation) return;
        _active = null;
        _lengthTimer.Stop();
        var target = FrontApp.Current(); // the app in front at release is the destination
        _pill.ShowWorking(dictation.Engine.IsLocal ? "Writing" : "Finishing");
        ListeningChanged?.Invoke(false);

        var previous = _pasteTurn;
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pasteTurn = turn.Task;
        _ = FinishAsync(dictation, target, automatic, previous, turn);
    }

    private async Task FinishAsync(Dictation dictation, FrontApp.Info? target, bool automatic, Task previousTurn, TaskCompletionSource turn)
    {
        RecentDictation? recent = null;
        var released = Stopwatch.StartNew();
        string engineName = dictation.Engine.Name, outcome = "Failed";
        var secondOpinion = false;
        SpeechStats? heard = null;
        int? pasteMs = null;
        try
        {
            await Task.Delay(TailCapture);
            if (dictation.Listener is { } opening)
            {
                try
                {
                    await opening.WaitAsync(TimeSpan.FromSeconds(4)); // a stuck audio service must not hold up every later paste
                }
                catch (TimeoutException)
                {
                    Log.Error("The microphone took over 4 s to open");
                }
                _mic.Stop(dictation.Sink);
            }

            // The recording is kept before anything else can fail, so these words can always be tried again.
            byte[] audio;
            lock (dictation.Audio) audio = dictation.Audio.ToArray();
            heard = SpeechDetector.Analyze(audio);
            recent = Remember(audio);
            Log.Info($"heard {heard.Length.TotalSeconds:F1}s: speech {heard.Speech.TotalSeconds:F1}s, floor {heard.NoiseFloorDb:F0} dBFS, voice {heard.SpeechLevelDb:F0} dBFS");

            TranscriptionResult? result = null;
            TranscriptionException? failure = null;
            try
            {
                result = await dictation.Session.FinishAsync();
                RecordUsage(result, dictation.Engine);
            }
            catch (TranscriptionException ex)
            {
                failure = ex;
            }
            finally
            {
                await dictation.Session.DisposeAsync();
            }

            // Live's cleanup sometimes drops words the speaker meant, but its own raw guess still has them: pasted tidied,
            // they score as well as asking Economy again, with no wait (DictationController has the measurements).
            if (result is { IsPartial: false, RawText: { } guess } && Settings.SmartCleanup && !dictation.Engine.IsLocal
                && UsageLog.CountWords(guess) >= UsageLog.CountWords(result.Text) * 0.9 && !WriterCheck.Keeps(guess, result.Text))
            {
                Log.Info($"the cleanup dropped {WriterCheck.MissingRun(guess, result.Text)} words in a row: pasting the words as heard, tidied");
                secondOpinion = true;
                result = result with { Text = WriterCheck.Tidy(guess) };
            }

            if (SecondOpinionReason(dictation.Engine, result, failure, heard) is { } why)
            {
                var fallback = failure?.Kind is TranscriptionErrorKind.Network or TranscriptionErrorKind.Timeout && LocalModels.Installed
                    ? SpeechEngines.Private
                    : dictation.Engine == SpeechEngines.Live ? SpeechEngines.Economy : SpeechEngines.Live;
                Log.Info($"second opinion from {fallback.Name}: {why}");
                secondOpinion = true;
                if (Visible(dictation)) _pill.ShowWorking(result is null ? "Trying the other engine" : "Checking every word made it");
                if (await TranscribeAsync(audio, fallback) is { } second && (result is null || result.IsPartial && second.Text.Length >= result.Text.Length * 0.8))
                {
                    Log.Info($"using {fallback.Name}'s answer");
                    result = second;
                    failure = null;
                    engineName = fallback.Name;
                }
            }

            if (result is null)
            {
                var kind = failure?.Kind ?? TranscriptionErrorKind.Protocol;
                outcome = kind == TranscriptionErrorKind.NoSpeech || !heard.HasSpeech ? "NoSpeech" : "Failed";
                Log.Error($"Transcription failed ({kind})", failure);
                if (Visible(dictation))
                    _pill.ShowMessage(heard.IsDigitalSilence ? MicSilentMessage
                        : !heard.HasSpeech ? "Nothing was heard. Speak up, or move closer to the mic."
                        : failure?.UserMessage ?? "That dictation couldn't be transcribed. Paste last dictation in the menu bar tries again.", Tone.Error);
                return;
            }

            var verdict = SpeechGate.Judge(heard, result.Text);
            if (verdict != SpeechVerdict.Speech)
            {
                outcome = "NoSpeech";
                // Text from a quiet room is invented, however sure the model sounds: never pasted, kept for Copy last dictation.
                Log.Info($"dictation not pasted: {verdict} ({UsageLog.CountWords(result.Text)} words in {heard.Length.TotalSeconds:F1}s)");
                if (verdict == SpeechVerdict.Doubtful)
                {
                    recent.Text = result.Text;
                    LastTranscript = result.Text;
                }
                if (Visible(dictation))
                    _pill.ShowMessage(verdict == SpeechVerdict.MicSilent ? MicSilentMessage : "Nothing was heard, so nothing was pasted.", Tone.Neutral);
                return;
            }

            await previousTurn; // an earlier dictation still finishing pastes first
            var text = await StyleAsync(result.Text, dictation);
            recent.Text = text;
            LastTranscript = text;

            if (automatic && dictation.HandsFree && target?.Pid != dictation.StartedIn)
            {
                Paster.Copy(text);
                outcome = "OnClipboard";
                if (Visible(dictation)) _pill.ShowMessage("Hands-free ended by itself after you'd moved on. It's on your clipboard: press ⌘V.", Tone.Neutral);
                return;
            }

            var (pasted, whyNot) = await Paster.PasteAsync(Shape(text, target), target);
            outcome = pasted.ToString();
            if (pasted == PasteResult.Pasted)
            {
                pasteMs = (int)released.ElapsedMilliseconds;
                recent.Pasted = true;
            }
            Log.Info($"dictation audio={result.AudioDuration.TotalSeconds:F1}s finalize={result.FinalizeLatency.TotalMilliseconds:F0}ms " +
                     $"partial={result.IsPartial} engine={engineName} app={dictation.Hints.App} outcome={outcome}");
            if (!Visible(dictation)) return;
            if (pasted == PasteResult.Pasted && !result.IsPartial) _pill.HideNow();
            else if (pasted == PasteResult.Pasted) _pill.ShowMessage("Pasted, but the end may be missing.", Tone.Neutral);
            else _pill.ShowMessage(whyNot!, Tone.Error);
        }
        catch (Exception ex)
        {
            Log.Error("Dictation failed", ex);
            if (Visible(dictation))
                _pill.ShowMessage(recent?.Text is null
                    ? "Something went wrong. Your recording is kept: Paste last dictation in the menu bar tries again."
                    : "Something went wrong. Copy last dictation in the menu bar has your text.", Tone.Error);
        }
        finally
        {
            turn.TrySetResult();
            if (heard is not null) RecordMetric(engineName, dictation.MicWasWarm, heard, (int)released.ElapsedMilliseconds, pasteMs, outcome, secondOpinion);
        }
    }

    private const string MicSilentMessage =
        "Dhun hears only silence. Allow the microphone for Dhun in System Settings > Privacy & Security > Microphone.";

    // Only the newest dictation, with nobody recording, may speak through the pill.
    private bool Visible(Dictation dictation) => _active is null && dictation.Id == _lastStartedId;

    private static string? SecondOpinionReason(SpeechEngine engine, TranscriptionResult? result, TranscriptionException? failure, SpeechStats heard)
    {
        if (engine.IsLocal) return null; // Private mode checks its own writing, and never sends the audio anywhere
        if (result is { IsPartial: true }) return "the first answer may be incomplete";
        if (failure is null || !heard.HasSpeech) return null;
        return failure.Kind switch
        {
            TranscriptionErrorKind.NoSpeech => "no words came back, but there was speech",
            TranscriptionErrorKind.InvalidKey => null, // the same key fails everywhere
            _ => $"{failure.Kind}",
        };
    }

    // Casual and lowercase are punctuation rules. The prompt style (AI chats) is a quick text-only Flash-Lite pass, skipped
    // in Private mode, which keeps the text on this Mac.
    private async Task<string> StyleAsync(string text, Dictation dictation)
    {
        if (dictation.Hints.Style != WritingStyle.Prompt) return StyleRules.Apply(text, dictation.Hints.Style, Settings.Vocabulary);
        if (dictation.Engine.IsLocal || UsageLog.CountWords(text) < 12 || SettingsStore.ResolveApiKey(Settings) is not { } apiKey) return text;
        if (Visible(dictation)) _pill.ShowWorking("Writing the prompt");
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

    // One line in a terminal, where a newline would run the command; a space after, so the next dictation doesn't run on.
    private string Shape(string text, FrontApp.Info? target) =>
        TextShaper.ForInsertion(text, Settings.TerminalSingleLine && AppCatalog.Classify(target?.Name, null) == AppKind.Terminal, Settings.TrailingSpace);

    private void CancelDictation(string reason, bool announce)
    {
        var dictation = _active;
        _active = null;
        _lengthTimer.Stop();
        if (dictation is not null)
        {
            _mic.Stop(dictation.Sink);
            dictation.Session.Cancel();
            _ = dictation.Session.DisposeAsync().AsTask();
            Log.Info($"dictation cancelled ({reason})");
            // Cancelled isn't forgotten: words already said stay in memory for Paste last dictation, never pasted.
            byte[]? said = null;
            lock (dictation.Audio)
            {
                if (dictation.Tracker.HasSpeech) said = dictation.Audio.ToArray();
            }
            if (said is not null) Remember(said);
        }
        if (announce) _pill.ShowMessage("Cancelled. Nothing was pasted.", Tone.Neutral);
        else _pill.HideNow();
        ListeningChanged?.Invoke(false);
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
        if (spoke) EndDictation(automatic: true);
        else
        {
            CancelDictation("hands-free with nothing said", announce: false);
            _pill.ShowMessage("Hands-free stopped: nothing was said for 30 seconds.", Tone.Neutral);
        }
    }

    private RecentDictation Remember(byte[] audio)
    {
        var recent = new RecentDictation { Audio = audio };
        _recent.Insert(0, recent);
        if (_recent.Count > RecentCapacity) _recent.RemoveAt(_recent.Count - 1);
        return recent;
    }

    // The kept audio through an engine of choice: for a second opinion, and for Paste last dictation after a failure.
    private async Task<TranscriptionResult?> TranscribeAsync(byte[] pcm, SpeechEngine engine, bool showErrors = false)
    {
        var apiKey = SettingsStore.ResolveApiKey(Settings);
        if (apiKey is null && !engine.IsLocal) return null;
        try
        {
            var options = BuildOptions(apiKey ?? "") with { Model = engine.Model };
            await using var session = TranscriptionSessions.Start(options);
            const int chunk = 2048;
            for (var offset = 0; offset < pcm.Length; offset += chunk) session.AddAudio(pcm.AsSpan(offset, Math.Min(chunk, pcm.Length - offset)));
            var result = await session.FinishAsync(TimeSpan.FromSeconds(20 + pcm.Length / 32_000.0 / 4));
            RecordUsage(result, engine);
            return result;
        }
        catch (TranscriptionException ex)
        {
            Log.Error($"{engine.Name} transcription failed ({ex.Kind})", ex);
            if (showErrors) _pill.ShowMessage(ex.UserMessage, Tone.Error);
            return null;
        }
    }

    // Counts only, never words.
    private void RecordUsage(TranscriptionResult result, SpeechEngine engine)
    {
        Usage.Add(DateOnly.FromDateTime(DateTime.Now), result.AudioDuration, UsageLog.CountWords(result.Text),
            engine.EstimateCost(result.AudioDuration, result.PromptTokens, result.OutputTokens));
        try
        {
            _usageStore.Save(Usage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Usage counts not saved", ex);
        }
    }

    private void RecordMetric(string engine, bool micWarm, SpeechStats heard, int readyMs, int? pasteMs, string outcome, bool secondOpinion)
    {
        Metrics.Add(new DictationMetric(
            DateTimeOffset.Now, engine, Math.Round(heard.Length.TotalSeconds, 1), readyMs, pasteMs, micWarm,
            heard.HasSpeech && double.IsFinite(heard.SpeechLevelDb) ? Math.Round(heard.SpeechLevelDb) : null,
            double.IsFinite(heard.NoiseFloorDb) ? Math.Round(heard.NoiseFloorDb) : null,
            outcome, secondOpinion));
        try
        {
            _metricsStore.Save(Metrics);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Metrics not saved", ex);
        }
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

    private sealed class RecentDictation
    {
        public required byte[] Audio { get; init; }

        /// <summary>What Dhun made of it; null when transcription failed.</summary>
        public string? Text { get; set; }

        public bool Pasted { get; set; }
    }

    /// <summary>One press of the key, from the first sound to the paste.</summary>
    private sealed class Dictation
    {
        public required int Id { get; init; }

        public required ITranscriptionSession Session { get; init; }

        public required SpeechEngine Engine { get; init; }

        public required SessionHints Hints { get; init; }

        public required TimeSpan StartedAt { get; init; }

        public required TimeSpan MaxLength { get; init; }

        public required bool MicWasWarm { get; init; }

        /// <summary>The app in front at the key press: hands-free that ends by itself pastes only there.</summary>
        public required int? StartedIn { get; init; }

        /// <summary>Every byte the mic delivered, kept so the dictation can be retried whatever happens. Lock it to touch it.</summary>
        public MemoryStream Audio { get; } = new();

        /// <summary>Speech and silence as they happen, for ending a forgotten hands-free dictation. Guarded by <see cref="Audio"/>.</summary>
        public SpeechTracker Tracker { get; } = new();

        public Task<bool>? Listener { get; set; }

        /// <summary>Where the mic delivers this dictation's audio, on Core Audio's thread; also its ticket to stop it.</summary>
        public Action<byte[]> Sink { get; set; } = _ => { };

        public bool HandsFree { get; set; }
    }
}
