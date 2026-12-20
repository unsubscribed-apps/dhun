using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using VoxType.App.Platform;
using VoxType.Core.Bench;
using VoxType.Core.Context;
using VoxType.Core.History;
using VoxType.Core.Settings;
using VoxType.Core.Transcription;
using VoxType.Core.Usage;
using VoxType.Local;

namespace VoxType.App.UI;

/// <summary>Settings save as you change them: switches at once, typing after a short pause.</summary>
internal partial class SettingsWindow : Window
{
    private const int MaxTerms = 100;
    private const double SidebarWidth = 232;
    private const string AiStudioUrl = "https://aistudio.google.com/apikey";
    private static readonly string[] English = ["en-US"];

    private readonly DictationController _controller;
    private readonly AppSettings _original;
    private readonly UsageLog _usage;
    private readonly bool _mica = DarkFrame.SupportsMica;
    private readonly DispatcherTimer _typingPause = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly DispatcherTimer _micTestTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private MicListener? _micTest;
    private MemoryStream? _micTestAudio;
    private bool _micOpening;
    private bool _loading = true;

    public SettingsWindow(DictationController controller)
    {
        InitializeComponent();
        _controller = controller;
        var settings = controller.Settings;
        _original = settings;
        _usage = controller.Usage;
        Icon = IconFactory.WindowIcon;

        // The frame reaches under the sidebar only where Windows can draw Mica there; elsewhere the sidebar is solid.
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 40,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = _mica ? new Thickness(SidebarWidth, 0, 0, 0) : new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });
        if (_mica)
        {
            Background = Brushes.Transparent;
            Sidebar.Background = Brushes.Transparent;
        }

        if (SettingsStore.Unprotect(settings.ApiKeyProtected) is { } savedKey) ApiKeyBox.Password = savedKey;
        else if (SettingsStore.ResolveApiKey(settings) is not null) ShowKeyStatus(KeyState.Info, "Using GEMINI_API_KEY from your environment.");

        foreach (var option in TriggerOptions) option.IsChecked = (TriggerKey)option.Tag == settings.Trigger;
        foreach (var option in ThemeOptions) option.IsChecked = (ThemePreference)option.Tag == settings.Theme;
        BuildEngineList(settings.Model);
        if (settings.LanguageCodes.Count == 0) LanguageDetect.IsChecked = true;
        else if (settings.LanguageCodes.SequenceEqual(English)) LanguageEnglish.IsChecked = true;

        MicBox.Items.Add(new Choice<string>("", "Windows default"));
        foreach (var (id, name) in Microphone.Devices())
            MicBox.Items.Add(new Choice<string>(id, name));
        MicBox.SelectedItem = MicBox.Items.Cast<Choice<string>>().FirstOrDefault(c => c.Value == settings.MicrophoneId)
            ?? MicBox.Items[0];
        MicReadyDictating.Tag = MicrophoneReady.WhileDictating;
        MicReadyAfterUse.Tag = MicrophoneReady.AfterUse;
        MicReadyAlways.Tag = MicrophoneReady.Always;
        foreach (var option in MicReadyOptions) option.IsChecked = (MicrophoneReady)option.Tag == settings.MicrophoneReady;
        ReadySoundBox.IsChecked = settings.ReadySound;

        SmartBox.IsChecked = settings.SmartCleanup;
        TerminalBox.IsChecked = settings.TerminalSingleLine;
        TrailingSpaceBox.IsChecked = settings.TrailingSpace;
        StartupBox.IsChecked = settings.StartWithWindows;
        VocabBox.Text = string.Join(Environment.NewLine, settings.Vocabulary);

        ChatFormal.Tag = WritingStyle.Formal;
        ChatCasual.Tag = WritingStyle.Casual;
        ChatLowercase.Tag = WritingStyle.Lowercase;
        EmailFormal.Tag = WritingStyle.Formal;
        EmailCasual.Tag = WritingStyle.Casual;
        AiPlain.Tag = WritingStyle.Formal;
        AiPrompt.Tag = WritingStyle.Prompt;
        Check(ChatStyleOptions, settings.ChatStyle);
        Check(EmailStyleOptions, settings.EmailStyle);
        Check(AiStyleOptions, settings.AiChatStyle);
        ScreenHintsBox.IsChecked = settings.ScreenHints;
        LearnBox.IsChecked = settings.LearnFromFixes;
        VoiceEditsBox.IsChecked = settings.VoiceEdits;
        PillAtCursorBox.IsChecked = settings.PillAtCursor;
        KeepHistoryBox.IsChecked = settings.KeepHistory;

        VersionText.Text = $"Version {CrashReport.Version} (preview)";
        NavHome.IsChecked = true;
        UpdateSummary();
        RefreshUsage();
        RefreshHistory();
        RefreshLearned(settings);
        ShowCheckStep();
        _loading = false;

        _typingPause.Tick += (_, _) => Publish();
        _micTestTimer.Tick += (_, _) => StopMicTest(finished: true);
        ThemeManager.Changed += ApplyFrame;
        PrivateMode.Changed += OnPrivateModeChanged;
        Closed += (_, _) =>
        {
            ThemeManager.Changed -= ApplyFrame;
            PrivateMode.Changed -= OnPrivateModeChanged;
            if (_typingPause.IsEnabled) Publish(); // don't lose the last keystrokes
            StopMicTest(finished: false);
            StopCheckRecording(save: false);
        };
    }

    /// <summary>Dhun added a word on its own (learned from a fix): show it without saving over it.</summary>
    public void ReloadFromLearned(AppSettings settings)
    {
        RefreshLearned(settings);
        if (_typingPause.IsEnabled) return; // the user is typing in the dictionary; their next save includes everything
        _loading = true;
        VocabBox.Text = string.Join(Environment.NewLine, settings.Vocabulary);
        _loading = false;
    }

    // What Dhun learned from the user's fixes: visible, and removable one by one, since each goes into every prompt.
    private void RefreshLearned(AppSettings settings)
    {
        LearnedList.Children.Clear();
        foreach (var fix in settings.LearnedCorrections)
        {
            if (LearnedList.Children.Count > 0) LearnedList.Children.Add(new Border { Style = (Style)FindResource("Divider") });
            var row = new Grid { Style = (Style)FindResource("Row") };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 24, 0) };
            text.Children.Add(new TextBlock { Style = (Style)FindResource("RowTitle"), Text = fix.Meant });
            text.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("RowNote"),
                Text = $"Gemini wrote “{fix.Heard}”{(fix.Count > 1 ? $", fixed {fix.Count} times" : "")}",
            });
            row.Children.Add(text);
            var remove = new Button { Style = (Style)FindResource("SecondaryButton"), Content = "Remove", VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(remove, $"Forget {fix.Meant}");
            var heard = fix.Heard;
            var meant = fix.Meant;
            remove.Click += (_, _) => ForgetLearned(fix => fix.Heard == heard && fix.Meant == meant);
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            LearnedList.Children.Add(row);
        }
        LearnedEmpty.Visibility = settings.LearnedCorrections.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ForgetLearnedButton.Visibility = settings.LearnedCorrections.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnForgetLearned(object sender, RoutedEventArgs e) => ForgetLearned(_ => true);

    private void ForgetLearned(Predicate<Core.Learning.LearnedCorrection> which)
    {
        var settings = Collect();
        settings.LearnedCorrections.RemoveAll(which);
        Changed?.Invoke(settings);
        RefreshLearned(settings);
    }

    private static void Check(RadioButton[] options, WritingStyle style)
    {
        foreach (var option in options) option.IsChecked = (WritingStyle)option.Tag == style;
    }

    private static WritingStyle Checked(RadioButton[] options, WritingStyle fallback) =>
        options.FirstOrDefault(option => option.IsChecked == true)?.Tag is WritingStyle style ? style : fallback;

    /// <summary>Raised with the full settings after every change.</summary>
    public event Action<AppSettings>? Changed;

    private enum KeyState
    {
        Info,
        Ok,
        Error,
    }

    private RadioButton[] TriggerOptions => [RightCtrlOption, RightAltOption, CapsLockOption];

    private RadioButton[] ThemeOptions => [ThemeSystem, ThemeLight, ThemeDark];

    private RadioButton[] ChatStyleOptions => [ChatFormal, ChatCasual, ChatLowercase];

    private RadioButton[] EmailStyleOptions => [EmailFormal, EmailCasual];

    private RadioButton[] AiStyleOptions => [AiPlain, AiPrompt];

    private RadioButton[] MicReadyOptions => [MicReadyDictating, MicReadyAfterUse, MicReadyAlways];

    private IEnumerable<RadioButton> EngineOptions => EngineList.Children.OfType<RadioButton>();

    private TriggerKey SelectedTrigger =>
        TriggerOptions.FirstOrDefault(option => option.IsChecked == true)?.Tag is TriggerKey key ? key : _original.Trigger;

    private ThemePreference SelectedTheme =>
        ThemeOptions.FirstOrDefault(option => option.IsChecked == true)?.Tag is ThemePreference theme ? theme : _original.Theme;

    // A model typed into settings.json by hand matches no option; it stays until one is picked.
    private string SelectedModel =>
        EngineOptions.FirstOrDefault(option => option.IsChecked == true)?.Tag is SpeechEngine engine ? engine.Model : _original.Model;

    /// <summary>The Home page's numbers. Call after each dictation.</summary>
    public void RefreshUsage()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var week = _usage.Between(today.AddDays(-6), today);
        StatDictations.Text = week.Dictations.ToString("N0");
        StatWords.Text = week.Words.ToString("N0");
        StatTime.Text = Duration(week.Audio);
        StatCost.Text = Money(week.CostUsd);

        var month = _usage.Between(new DateOnly(today.Year, today.Month, 1), today);
        MonthNote.Text = month.Dictations == 0
            ? "Your dictations add up here: counts and time only, never what you said."
            : $"This month: {month.Dictations:N0} {(month.Dictations == 1 ? "dictation" : "dictations")}, about {Money(month.CostUsd)} at Google's list prices. Your Google bill is the final word.";
        RefreshHealth();
    }

    // Speed, mic, rescues and misses, measured, so problems show up here instead of as a feeling.
    private void RefreshHealth()
    {
        var health = _controller.Metrics.Since(DateTimeOffset.Now.AddDays(-7));
        HealthSpeed.Text = health.TypicalReadyMs is { } typical ? Seconds(typical) : "–";
        HealthSpeedNote.Text = health.SlowReadyMs is { } slow
            ? $"Typical wait. The slowest 1 in 20 took {Seconds(slow)}."
            : "Your typical wait shows here after a few dictations.";
        HealthMic.Text = health.Dictations == 0 ? "–" : $"{health.WarmShare:P0}";
        HealthRescued.Text = health.Rescued.ToString("N0");
        HealthMissed.Text = health.NotPasted.ToString("N0");
        HealthMissedNote.Text = (health.NotPasted, health.NoSpeech) switch
        {
            (0, 0) => "Everything you said was pasted.",
            (0, var quiet) => $"Plus {quiet} with no speech heard.",
            (_, 0) => "The app didn't take the paste: the text was left on your clipboard.",
            (_, var quiet) => $"Left on your clipboard. Plus {quiet} with no speech heard.",
        };
        HealthVoice.Text = health.VoiceDb is { } voice ? $"{voice:F0} dB" : "–";
        HealthVoiceNote.Text = (health.VoiceDb, health.RoomDb) switch
        {
            ({ } voiceDb, { } room) when voiceDb < -48 => $"Quiet. The room is at {room:F0} dB. Raising the mic's input volume in Windows sound settings helps accuracy.",
            (not null, { } room) => $"Clear of the room, which is at {room:F0} dB.",
            _ => "How loud you are, next to the room's own noise.",
        };
    }

    private static string Seconds(double milliseconds) => $"{milliseconds / 1000:0.0} s";

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (_mica) DarkFrame.UseMica(new WindowInteropHelper(this).Handle);
        ApplyFrame();
    }

    // Shadow, corners, border and the Mica tint come from DWM; match them to the palette.
    private void ApplyFrame()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero) DarkFrame.Apply(handle, ThemeManager.IsDark, ((SolidColorBrush)FindResource("ControlBorder")).Color);
    }

    private void BuildEngineList(string model)
    {
        foreach (var engine in SpeechEngines.All)
        {
            if (EngineList.Children.Count > 0) EngineList.Children.Add(new Border { Style = (Style)FindResource("Divider") });

            var text = new StackPanel();
            text.Children.Add(new TextBlock { Style = (Style)FindResource("RowTitle"), Text = engine.Name });
            text.Children.Add(new TextBlock { Style = (Style)FindResource("RowNote"), Text = engine.Summary });
            var price = new TextBlock
            {
                Style = (Style)FindResource("RowNote"),
                Text = engine.IsLocal ? "Free" : $"{PerHour(engine)} / hour",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(20, 0, 0, 0),
            };
            Grid.SetColumn(price, 1);
            var content = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
            content.Children.Add(text);
            content.Children.Add(price);

            var option = new RadioButton
            {
                Style = (Style)FindResource("ListOption"),
                GroupName = "Engine",
                Tag = engine,
                Content = content,
                IsChecked = SpeechEngines.For(model) == engine,
            };
            AutomationProperties.SetName(option, engine.Name);
            option.Checked += OnChanged;
            EngineList.Children.Add(option);
        }
    }

    // Starts from the live settings, so what Dhun learned while this window was open (fixes, words) is kept.
    private AppSettings Collect()
    {
        var settings = _controller.Settings.Clone();
        var key = ApiKeyBox.Password.Trim();
        settings.ApiKeyProtected = key.Length > 0 ? SettingsStore.Protect(key) : null;
        settings.Trigger = SelectedTrigger;
        settings.Theme = SelectedTheme;
        settings.Model = SelectedModel;
        if (LanguageDetect.IsChecked == true) settings.LanguageCodes = [];
        else if (LanguageEnglish.IsChecked == true) settings.LanguageCodes = [.. English];
        settings.MicrophoneId = (MicBox.SelectedItem as Choice<string>)?.Value ?? "";
        settings.MicrophoneReady = MicReadyOptions.FirstOrDefault(option => option.IsChecked == true)?.Tag is MicrophoneReady ready ? ready : settings.MicrophoneReady;
        settings.ReadySound = ReadySoundBox.IsChecked == true;
        settings.SmartCleanup = SmartBox.IsChecked == true;
        settings.TerminalSingleLine = TerminalBox.IsChecked == true;
        settings.TrailingSpace = TrailingSpaceBox.IsChecked == true;
        settings.StartWithWindows = StartupBox.IsChecked == true;
        var vocabulary = Terms(VocabBox.Text).Take(MaxTerms).ToList();
        // A word deleted from the dictionary takes its learned fix with it, or the fix would bring it back.
        var deleted = settings.Vocabulary.Except(vocabulary, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        settings.LearnedCorrections.RemoveAll(fix => deleted.Contains(fix.Meant));
        settings.Vocabulary = vocabulary;
        settings.ChatStyle = Checked(ChatStyleOptions, settings.ChatStyle);
        settings.EmailStyle = Checked(EmailStyleOptions, settings.EmailStyle);
        settings.AiChatStyle = Checked(AiStyleOptions, settings.AiChatStyle);
        settings.ScreenHints = ScreenHintsBox.IsChecked == true;
        settings.LearnFromFixes = LearnBox.IsChecked == true;
        settings.VoiceEdits = VoiceEditsBox.IsChecked == true;
        settings.PillAtCursor = PillAtCursorBox.IsChecked == true;
        settings.KeepHistory = KeepHistoryBox.IsChecked == true;
        return settings;
    }

    private void Publish()
    {
        _typingPause.Stop();
        if (!_loading) Changed?.Invoke(Collect());
    }

    private void PublishAfterTyping()
    {
        if (_loading) return;
        _typingPause.Stop();
        _typingPause.Start();
    }

    private static List<string> Terms(string text) => text
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(term => term.Length <= 100)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    // Everything that names the key or the engine, or depends on having a key.
    private void UpdateSummary()
    {
        var name = TriggerKeys.DisplayName(SelectedTrigger);
        HeroKey.Content = name;
        GestureHoldKey.Content = name;
        GestureTapKey1.Content = name;
        GestureTapKey2.Content = name;
        GesturePasteKey.Content = name;

        var engine = SpeechEngines.For(SelectedModel);
        var ready = engine.IsLocal
            ? LocalModels.Installed
            : ApiKeyBox.Password.Trim().Length > 0 || SettingsStore.ResolveApiKey(new AppSettings()) is not null;
        HomeReady.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        HomeSetup.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;

        HomeEngineName.Text = engine.Name;
        HomeEngineNote.Text = engine.IsLocal ? engine.Summary : $"{engine.Summary} About {PerHour(engine)} an hour.";
        ModelText.Text = engine.Model.Split('/')[^1];
        UpdatePrivatePanel();
    }

    private static string PerHour(SpeechEngine engine) => Money(engine.TypicalCostPerMinute * 60);

    // Private mode's models: shown while it's the chosen engine or downloading.
    private void UpdatePrivatePanel()
    {
        PrivatePanel.Visibility = SpeechEngines.For(SelectedModel).IsLocal || PrivateMode.Downloading ? Visibility.Visible : Visibility.Collapsed;
        if (PrivateMode.Downloading)
        {
            var (done, total) = PrivateMode.Progress;
            PrivateStatus.Text = $"Downloading… {(total > 0 ? (double)done / total : 0):P0}";
            PrivateNote.Text = $"{Size(done)} of {Size(total)}. You can close this window: the download keeps going, and picks up where it stopped if it's interrupted.";
            PrivateDownloadButton.Content = "Stop";
            PrivateDownloadButton.Visibility = Visibility.Visible;
            PrivateRemoveButton.Visibility = Visibility.Collapsed;
        }
        else if (LocalModels.Installed)
        {
            PrivateStatus.Text = LocalEngine.Shared.Loaded ? "Ready on this PC" : "Downloaded";
            PrivateNote.Text = $"{Size(LocalModels.TotalBytes)} in {LocalModels.Root}. It loads in a few seconds when Private is chosen, and frees its memory after half an hour unused.";
            PrivateDownloadButton.Visibility = Visibility.Collapsed;
            PrivateRemoveButton.Visibility = Visibility.Visible;
        }
        else
        {
            PrivateStatus.Text = PrivateMode.Problem is null ? "Not downloaded yet" : "Download stopped";
            PrivateNote.Text = PrivateMode.Problem
                ?? $"A one-time {Size(LocalModels.Missing)} download from Hugging Face, every file checked against its published checksum before it's used.";
            PrivateDownloadButton.Content = LocalModels.Missing < LocalModels.TotalBytes ? "Resume" : "Download";
            PrivateDownloadButton.Visibility = Visibility.Visible;
            PrivateRemoveButton.Visibility = Visibility.Collapsed;
        }
    }

    // The download reports often; the Home page's "ready" depends on it finishing.
    private void OnPrivateModeChanged()
    {
        if (PrivateMode.Downloading) UpdatePrivatePanel();
        else UpdateSummary();
    }

    private void OnPrivateDownload(object sender, RoutedEventArgs e)
    {
        if (PrivateMode.Downloading) PrivateMode.CancelDownload();
        else PrivateMode.StartDownload();
    }

    private void OnPrivateRemove(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this, $"Remove Private mode's models ({Size(LocalModels.TotalBytes)})? You can download them again any time.",
            "Remove Private mode", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.OK) PrivateMode.Remove();
    }

    private static string Size(long bytes) => bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.0} GB" : $"{bytes / 1e6:0} MB";

    // Dictation costs fractions of a cent, so small amounts keep a third decimal instead of rounding to nothing.
    private static string Money(double usd) => usd switch
    {
        <= 0 => "$0",
        < 0.001 => "<$0.001",
        < 0.01 => $"${usd:0.000}",
        _ => $"${usd:0.00}",
    };

    private static string Duration(TimeSpan time) => time.TotalMinutes switch
    {
        0 => "0 min",
        < 1 => $"{time.TotalSeconds:0} s",
        < 60 => $"{time.TotalMinutes:0} min",
        _ => $"{time.TotalHours:0.0} h",
    };

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        UpdateSummary();
        Publish();
        if (sender == KeepHistoryBox) RefreshHistory();
    }

    /// <summary>The History page, newest first, filtered by the search box.</summary>
    public void RefreshHistory()
    {
        var entries = _controller.LoadHistory();
        var query = HistorySearch.Text.Trim();
        var shown = query.Length == 0
            ? entries
            : entries.Where(entry => entry.Text.Contains(query, StringComparison.OrdinalIgnoreCase)
                                     || entry.App.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        HistoryList.Children.Clear();
        foreach (var entry in shown)
        {
            if (HistoryList.Children.Count > 0) HistoryList.Children.Add(new Border { Style = (Style)FindResource("Divider") });
            HistoryList.Children.Add(HistoryRow(entry));
        }

        HistoryGroup.Visibility = shown.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryEmpty.Visibility = shown.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        HistoryEmpty.Text = !_controller.Settings.KeepHistory ? "History is off. Turn on Keep history and your next dictations show up here."
            : entries.Count == 0 ? "Nothing yet. Your next dictation shows up here."
            : "No dictation matches your search.";
        ClearHistoryButton.Visibility = entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HistorySearch.IsEnabled = entries.Count > 0;
        RetryButton.IsEnabled = _controller.CanRetry;
    }

    private Grid HistoryRow(HistoryEntry entry)
    {
        var row = new Grid { Style = (Style)FindResource("Row") };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 24, 0) };
        text.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("RowTitle"),
            Text = entry.Text,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 60, // three lines
        });
        text.Children.Add(new TextBlock { Style = (Style)FindResource("RowNote"), Text = $"{When(entry.Time)}, {AppName(entry.App)}, {entry.Engine}" });
        row.Children.Add(text);

        var copy = new Button { Style = (Style)FindResource("SecondaryButton"), Content = "Copy", VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(copy, "Copy this dictation");
        copy.Click += (_, _) =>
        {
            if (ClipboardTools.TrySetTranscript(entry.Text)) copy.Content = "Copied"; // kept out of Win+V history and cloud sync
        };
        Grid.SetColumn(copy, 1);
        row.Children.Add(copy);
        return row;
    }

    private static string When(DateTimeOffset time)
    {
        var local = time.LocalDateTime;
        var day = local.Date == DateTime.Today ? "Today" : local.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : local.ToString("MMM d");
        return $"{day} {local:HH:mm}";
    }

    private static string AppName(string process) => process.ToLowerInvariant() switch
    {
        "" => "Unknown app",
        "winword" => "Word",
        "olk" or "outlook" => "Outlook",
        "msedge" => "Edge",
        "ms-teams" => "Teams",
        "code" => "VS Code",
        "windowsterminal" => "Terminal",
        var name => char.ToUpperInvariant(name[0]) + name[1..],
    };

    private void OnHistorySearch(object sender, TextChangedEventArgs e) => RefreshHistory();

    private void OnClearHistory(object sender, RoutedEventArgs e)
    {
        _controller.ClearHistory();
        RefreshHistory();
    }

    private async void OnRetry(object sender, RoutedEventArgs e)
    {
        RetryButton.IsEnabled = false;
        RetryNote.Text = "Trying again with Live…";
        var text = await _controller.RetryToClipboardAsync();
        RetryNote.Text = text is null
            ? "Couldn't try again. The message at the bottom of the screen says why."
            : "Done. Live's version is on the clipboard: paste it with Ctrl+V.";
        RetryButton.IsEnabled = _controller.CanRetry;
    }

    // Voice check: the Bench sentences in the user's own voice, through both engines.
    private static string CheckFolder => Path.Combine(Path.GetDirectoryName(Log.Folder)!, "bench");

    private static string CheckFile(BenchCase @case) => Path.Combine(CheckFolder, @case.Id + ".wav");

    private int _checkIndex = -1;
    private MicListener? _checkRecording;
    private MemoryStream? _checkAudio;
    private bool _checkRunning;

    private void ShowCheckStep()
    {
        var cases = Bench.Cases;
        if (_checkIndex < 0) _checkIndex = NextUnrecorded(0);
        var recorded = cases.Count(@case => File.Exists(CheckFile(@case)));

        if (_checkIndex >= cases.Count)
        {
            CheckStep.Text = $"All {cases.Count} sentences recorded";
            CheckSentence.Text = "Run the check to see which engine understands your voice best.";
            CheckRecordButton.Content = "Record again";
        }
        else
        {
            CheckStep.Text = $"Sentence {_checkIndex + 1} of {cases.Count}: read it aloud, then press Stop";
            CheckSentence.Text = cases[_checkIndex].Spoken;
            CheckRecordButton.Content = _checkRecording is not null ? "Stop" : "Record";
        }
        CheckRunButton.IsEnabled = recorded > 0 && !_checkRunning && _checkRecording is null;
        CheckDeleteButton.Visibility = recorded > 0 ? Visibility.Visible : Visibility.Collapsed;
        CheckRecordButton.IsEnabled = !_checkRunning;
    }

    private static int NextUnrecorded(int from)
    {
        var cases = Bench.Cases;
        for (var i = from; i < cases.Count; i++)
            if (!File.Exists(CheckFile(cases[i]))) return i;
        return cases.Count;
    }

    private async void OnCheckRecord(object sender, RoutedEventArgs e)
    {
        if (_checkRecording is not null)
        {
            StopCheckRecording(save: true);
            return;
        }
        if (_checkIndex >= Bench.Cases.Count) _checkIndex = 0; // record the set again from the top

        StopMicTest(finished: false);
        var audio = new MemoryStream();
        CheckRecordButton.IsEnabled = false;
        SetCheckStatus("Starting the mic…", "TextSecondary");
        try
        {
            _checkRecording = await Task.Run(() => _controller.Microphone.Listen(
                pcm =>
                {
                    lock (audio) audio.Write(pcm);
                },
                level => Dispatcher.BeginInvoke(() => ShowCheckLevel(level)),
                null,
                TimeSpan.Zero));
        }
        catch (Exception ex)
        {
            Log.Error("Voice check recording failed", ex);
            SetCheckStatus("That microphone couldn't be opened. Check Settings > Privacy & security > Microphone.", "Danger");
            return;
        }
        finally
        {
            CheckRecordButton.IsEnabled = true;
        }
        _checkAudio = audio;
        SetCheckStatus("Recording… press Stop when you've read the sentence.", "TextSecondary");
        ShowCheckStep();
    }

    private void ShowCheckLevel(float level)
    {
        if (_checkRecording is null) return;
        CheckLevel.BeginAnimation(WidthProperty, new DoubleAnimation(CheckLevelTrack.ActualWidth * Math.Min(1, Math.Sqrt(level)), TimeSpan.FromMilliseconds(80)));
    }

    private void StopCheckRecording(bool save)
    {
        if (_checkRecording is null) return;
        _checkRecording.Dispose();
        _checkRecording = null;
        CheckLevel.BeginAnimation(WidthProperty, null);
        CheckLevel.Width = 0;

        var audio = _checkAudio;
        _checkAudio = null;
        if (save && audio is not null && _checkIndex < Bench.Cases.Count)
        {
            byte[] pcm;
            lock (audio) pcm = audio.ToArray();
            if (pcm.Length < 32_000)
            {
                SetCheckStatus("That was under a second. Press Record and read the whole sentence.", "Danger");
            }
            else
            {
                Directory.CreateDirectory(CheckFolder);
                File.WriteAllBytes(CheckFile(Bench.Cases[_checkIndex]), ClipProtocol.Wav(pcm));
                _checkIndex = NextUnrecorded(_checkIndex + 1);
                SetCheckStatus(_checkIndex >= Bench.Cases.Count ? "All recorded. Run the check when you're ready." : "Saved. On to the next one.", "TextSecondary");
            }
        }
        if (IsLoaded) ShowCheckStep();
    }

    private async void OnCheckRun(object sender, RoutedEventArgs e)
    {
        var settings = Collect();
        var apiKey = SettingsStore.ResolveApiKey(settings);
        SpeechEngine[] cloud = apiKey is null ? [] : [SpeechEngines.Live, SpeechEngines.Economy];
        var local = LocalModels.Installed;
        if (cloud.Length == 0 && !local)
        {
            SetCheckStatus("Add your Gemini API key under General, or download Private mode under Dictation, first.", "Danger");
            return;
        }

        _checkRunning = true;
        ShowCheckStep();
        CheckResults.Visibility = Visibility.Collapsed;
        var options = new TranscriptionOptions
        {
            ApiKey = apiKey ?? "",
            Cleanup = settings.SmartCleanup ? CleanupMode.Smart : CleanupMode.Verbatim,
            LanguageCodes = settings.LanguageCodes,
            CustomVocabulary = settings.Vocabulary,
        };

        var cases = Bench.Cases.Where(@case => File.Exists(CheckFile(@case))).ToList();
        var results = new List<BenchResult>();
        var engines = cloud.Length + (local ? 1 : 0);
        try
        {
            for (var i = 0; i < cases.Count; i++)
            {
                SetCheckStatus($"Checking sentence {i + 1} of {cases.Count} with {(engines == 1 ? "Private mode" : $"{engines} engines")}…", "TextSecondary");
                var pcm = WavPcm(await File.ReadAllBytesAsync(CheckFile(cases[i])));
                results.AddRange(await Task.WhenAll(cloud.Select(engine => Bench.RunAsync(cases[i], pcm, engine, options))));
                if (local) results.Add(await Bench.RunAsync(cases[i], pcm, SpeechEngines.Private, options)); // after the cloud ones: it wants the CPU
            }
            ShowCheckResults(results, settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Voice check failed", ex);
            SetCheckStatus("Couldn't read the recordings. Record them again.", "Danger");
        }
        finally
        {
            _checkRunning = false;
            ShowCheckStep();
        }
    }

    private void ShowCheckResults(List<BenchResult> results, AppSettings settings)
    {
        var summaries = SpeechEngines.All
            .Where(engine => results.Any(result => result.Engine == engine.Name))
            .Select(engine => (Engine: engine, Summary: Bench.Summarize(engine.Name, results.Where(result => result.Engine == engine.Name).ToList())))
            .ToList();

        CheckResults.Children.Clear();
        CheckResults.Children.Add(new Border { Style = (Style)FindResource("Divider") });
        CheckResults.Children.Add(ResultRow("Engine", "Accuracy", "Wait after you let go", "Per hour", header: true));
        foreach (var (engine, summary) in summaries)
        {
            CheckResults.Children.Add(new Border { Style = (Style)FindResource("Divider") });
            var failures = summary.Failures > 0 ? $", {summary.Failures} failed" : "";
            CheckResults.Children.Add(ResultRow(engine.Name, $"{summary.Accuracy:P0}{failures}", $"{summary.MedianWait.TotalSeconds:0.0} s", $"${summary.CostPerHour:0.00}", header: false));
        }

        // The most accurate engine, unless a freer one understood you within two points: Private (on this PC, free), then
        // Economy (a fraction of Live's cost).
        var top = summaries.MaxBy(item => item.Summary.Accuracy);
        var chosen = summaries
            .OrderBy(item => item.Engine == SpeechEngines.Private ? 0 : item.Engine == SpeechEngines.Economy ? 1 : 2)
            .First(item => item.Summary.Accuracy >= top.Summary.Accuracy - 0.02);
        var best = chosen.Engine;
        var current = SpeechEngines.For(settings.Model);
        var verdict = summaries.Count == 1
            ? $"Private understood {chosen.Summary.Accuracy:P0} of your words, on this PC alone."
            : best == top.Engine
                ? $"{best.Name} understood you best ({chosen.Summary.Accuracy:P0}).{(best == SpeechEngines.Private ? " Nothing left this PC." : "")}"
                : $"{best.Name} understood you about as well as {top.Engine.Name} ({chosen.Summary.Accuracy:P0} against {top.Summary.Accuracy:P0}){(best == SpeechEngines.Private ? ", on this PC and for free." : " for a fraction of the cost.")}";

        var footer = new DockPanel { Margin = new Thickness(16, 12, 16, 14) };
        if (best != current)
        {
            var use = new Button { Style = (Style)FindResource("SecondaryButton"), Content = $"Use {best.Name}", Margin = new Thickness(16, 0, 0, 0) };
            use.Click += (_, _) =>
            {
                foreach (var option in EngineOptions) option.IsChecked = option.Tag is SpeechEngine engine && engine == best;
                use.IsEnabled = false;
                use.Content = $"Using {best.Name}";
            };
            DockPanel.SetDock(use, Dock.Right);
            footer.Children.Add(use);
        }
        footer.Children.Add(new TextBlock { Style = (Style)FindResource("RowNote"), Text = verdict, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0) });
        CheckResults.Children.Add(new Border { Style = (Style)FindResource("Divider") });
        CheckResults.Children.Add(footer);
        CheckResults.Visibility = Visibility.Visible;
        SetCheckStatus($"Checked {results.Count / summaries.Count} sentences. Lower wait is better; accuracy counts words that differ from what you read.", "TextSecondary");
    }

    private Grid ResultRow(string engine, string accuracy, string wait, string cost, bool header)
    {
        var row = new Grid { Margin = new Thickness(16, 10, 16, 10) };
        foreach (var width in new[] { 1.2, 1.0, 1.4, 0.8 }) row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
        string[] cells = [engine, accuracy, wait, cost];
        for (var i = 0; i < cells.Length; i++)
        {
            var cell = new TextBlock
            {
                Text = cells[i],
                Style = (Style)FindResource(header ? "RowNote" : "RowTitle"),
                Margin = new Thickness(0),
                FontWeight = header || i > 0 ? FontWeights.Normal : FontWeights.SemiBold,
            };
            if (!header) cell.Typography.NumeralAlignment = FontNumeralAlignment.Tabular;
            Grid.SetColumn(cell, i);
            row.Children.Add(cell);
        }
        return row;
    }

    private void OnCheckDelete(object sender, RoutedEventArgs e)
    {
        StopCheckRecording(save: false);
        try
        {
            if (Directory.Exists(CheckFolder)) Directory.Delete(CheckFolder, recursive: true);
        }
        catch (IOException ex)
        {
            Log.Error("Voice check recordings not deleted", ex);
        }
        _checkIndex = 0;
        CheckResults.Visibility = Visibility.Collapsed;
        SetCheckStatus("Recordings deleted.", "TextSecondary");
        ShowCheckStep();
    }

    private void SetCheckStatus(string text, string brushKey)
    {
        CheckStatus.Text = text;
        CheckStatus.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
    }

    // The samples of a 16 kHz mono WAV: everything in its "data" chunk.
    private static byte[] WavPcm(byte[] wav)
    {
        for (var i = 12; i + 8 <= wav.Length; i++)
        {
            if (wav[i] != 'd' || wav[i + 1] != 'a' || wav[i + 2] != 't' || wav[i + 3] != 'a') continue;
            var length = Math.Min(BitConverter.ToInt32(wav, i + 4), wav.Length - (i + 8));
            return wav.AsSpan(i + 8, length).ToArray();
        }
        return [];
    }

    private void OnNavigate(object sender, RoutedEventArgs e)
    {
        var target = ((FrameworkElement)sender).Name.Replace("Nav", "Page", StringComparison.Ordinal);
        foreach (var page in Pages.Children.OfType<FrameworkElement>())
        {
            var show = page.Name == target;
            page.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) continue;

            // A short rise and fade, like a sheet settling into place.
            var shift = new TranslateTransform(0, 6);
            page.RenderTransform = shift;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        }
        PageScroller.ScrollToTop();
    }

    private void OnPageScrolled(object sender, ScrollChangedEventArgs e) =>
        TitleLine.Opacity = PageScroller.VerticalOffset > 1 ? 1 : 0;

    private void OnGoToKey(object sender, RoutedEventArgs e)
    {
        NavGeneral.IsChecked = true;
        Dispatcher.BeginInvoke(() => ApiKeyBox.Focus(), DispatcherPriority.Input);
    }

    private void OnGoToEngine(object sender, RoutedEventArgs e) => NavDictation.IsChecked = true;

    // First run without a key: Private mode picked and its download started, shown where its progress is.
    private void OnUsePrivate(object sender, RoutedEventArgs e)
    {
        foreach (var option in EngineOptions) option.IsChecked = option.Tag is SpeechEngine { IsLocal: true };
        if (!LocalModels.Installed && !PrivateMode.Downloading) PrivateMode.StartDownload();
        NavDictation.IsChecked = true;
    }

    private void OnKeyChanged(object sender, RoutedEventArgs e)
    {
        KeyStatus.Visibility = Visibility.Collapsed; // a result for the previous key no longer applies
        UpdateSummary();
        PublishAfterTyping();
    }

    private async void OnTestKey(object sender, RoutedEventArgs e)
    {
        var key = ApiKeyBox.Password.Trim();
        if (key.Length == 0) key = SettingsStore.ResolveApiKey(_original) ?? "";
        if (key.Length == 0)
        {
            ShowKeyStatus(KeyState.Error, "Paste a key first.");
            return;
        }

        TestKeyButton.IsEnabled = false;
        ShowKeyStatus(KeyState.Info, "Checking with Gemini…");
        var watch = Stopwatch.StartNew();
        try
        {
            var model = string.IsNullOrWhiteSpace(SelectedModel) ? TranscriptionOptions.DefaultModel : SelectedModel;
            await TranscriptionSessions.TestAsync(new TranscriptionOptions { ApiKey = key, Model = model });
            ShowKeyStatus(KeyState.Ok, $"Connected in {watch.ElapsedMilliseconds:N0} ms.");
        }
        catch (TranscriptionException ex)
        {
            ShowKeyStatus(KeyState.Error, ex.Message);
        }
        finally
        {
            TestKeyButton.IsEnabled = true;
        }
    }

    private void ShowKeyStatus(KeyState state, string text)
    {
        var brush = state switch { KeyState.Ok => "Success", KeyState.Error => "Danger", _ => "TextSecondary" };
        KeyStatusIcon.Text = state switch { KeyState.Ok => "", KeyState.Error => "", _ => "" };
        KeyStatusIcon.SetResourceReference(TextBlock.ForegroundProperty, brush);
        KeyStatusText.SetResourceReference(TextBlock.ForegroundProperty, brush);
        KeyStatusText.Text = text;
        KeyStatus.Visibility = Visibility.Visible;
    }

    // Six seconds of the user talking, judged the way a dictation is: against the room's own noise, not a fixed level.
    private async void OnTestMic(object sender, RoutedEventArgs e)
    {
        if (_micTest is not null)
        {
            StopMicTest(finished: false);
            return;
        }
        if (_micOpening) return;

        var audio = new MemoryStream();
        _micOpening = true;
        MicTestButton.IsEnabled = false;
        SetMicHint("Starting the mic…", "TextSecondary");
        try
        {
            _micTest = await Task.Run(() => _controller.Microphone.Listen(
                pcm =>
                {
                    lock (audio) audio.Write(pcm);
                },
                level => Dispatcher.BeginInvoke(() => ShowMicLevel(level)),
                null,
                TimeSpan.Zero));
        }
        catch (Exception ex)
        {
            Log.Error("Microphone test failed", ex);
            SetMicHint("That microphone couldn't be opened. Check Settings > Privacy & security > Microphone.", "Danger");
            return;
        }
        finally
        {
            _micOpening = false;
            MicTestButton.IsEnabled = true;
        }

        _micTestAudio = audio;
        MicTestButton.Content = "Stop";
        SetMicHint("Listening… say a sentence or two.", "TextSecondary");
        _micTestTimer.Start();
    }

    private void ShowMicLevel(float level)
    {
        if (_micTest is null) return;
        var width = MicLevelTrack.ActualWidth * Math.Min(1, Math.Sqrt(level));
        MicLevel.BeginAnimation(WidthProperty, new DoubleAnimation(width, TimeSpan.FromMilliseconds(80)));
    }

    private void StopMicTest(bool finished)
    {
        _micTestTimer.Stop();
        if (_micTest is null) return;
        _micTest.Dispose();
        _micTest = null;
        MicLevel.BeginAnimation(WidthProperty, null);
        MicLevel.Width = 0;
        MicTestButton.Content = "Test";

        var audio = _micTestAudio;
        _micTestAudio = null;
        if (!finished || audio is null)
        {
            SetMicHint("Speak, and the bar should follow your voice.", "TextSecondary");
            return;
        }
        byte[] pcm;
        lock (audio) pcm = audio.ToArray();
        var heard = Core.Audio.SpeechDetector.Analyze(pcm);
        var levels = $"Your voice {heard.SpeechLevelDb:F0} dB, the room {heard.NoiseFloorDb:F0} dB.";
        if (heard.IsDigitalSilence) SetMicHint("Only silence came through. Check that the mic isn't muted, or pick another one.", "Danger");
        else if (!heard.HasSpeech) SetMicHint($"Didn't hear you. Talk a little louder or closer, or pick another mic. The room is at {heard.NoiseFloorDb:F0} dB.", "Danger");
        else if (heard.SpeechLevelDb < -48) SetMicHint($"Quiet, but Dhun hears you. Turning up the input volume in Windows sound settings helps accuracy. {levels}", "TextSecondary");
        else SetMicHint($"Sounds good. {levels}", "Success");
    }

    private void SetMicHint(string text, string brushKey)
    {
        MicHint.Text = text;
        MicHint.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
    }

    private void OnVocabChanged(object sender, TextChangedEventArgs e)
    {
        var count = Terms(VocabBox.Text).Count;
        VocabPlaceholder.Visibility = VocabBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        VocabCount.Text = count > MaxTerms ? $"{count} of {MaxTerms}. Only the first {MaxTerms} are used." : $"{count} of {MaxTerms}";
        PublishAfterTyping();
    }

    private void OnOpenAiStudio(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(AiStudioUrl) { UseShellExecute = true });

    private void OnOpenLogs(object sender, RoutedEventArgs e) => OpenFolder(Log.Folder);

    private void OnOpenSettingsFolder(object sender, RoutedEventArgs e) => OpenFolder(Path.GetDirectoryName(SettingsStore.DefaultPath)!);

    private static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled) return;
        e.Handled = true;
        Close();
    }

    private sealed record Choice<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }
}
