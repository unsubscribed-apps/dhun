using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using VoxType.Core.Diagnostics;
using VoxType.Core.Settings;
using VoxType.Core.Transcription;
using VoxType.Local;
using VoxType.Mac.Platform;

namespace VoxType.Mac.UI;

/// <summary>
/// Dhun's settings on a Mac: permissions, the engine (with Private mode's download), the Gemini key, the dictation key and
/// start at login. Every change applies at once.
/// </summary>
public partial class SettingsWindow : Window
{
    private const string KeyPage = "https://aistudio.google.com/apikey";
    private static readonly TriggerKey[] Triggers = [TriggerKey.RightAlt, TriggerKey.RightCommand, TriggerKey.Function];

    private readonly MacController _controller = null!;
    private bool _loading = true;

    // For Avalonia's designer and XAML loader only.
    public SettingsWindow() => InitializeComponent();

    internal SettingsWindow(MacController controller)
    {
        _controller = controller;
        InitializeComponent();
        MarkHead.Data = Mark.Head;
        MarkBeak.Data = Mark.Beak;
        Version.Text = $"Version {App.Version}";
        TriggerBox.ItemsSource = Triggers.Select(GlobalKeys.DisplayName).ToList();

        var settings = controller.Settings;
        TriggerBox.SelectedIndex = Math.Max(0, Array.IndexOf(Triggers, settings.Trigger));
        StartAtLogin.IsChecked = settings.StartWithWindows;
        if (SettingsStore.Unprotect(settings.ApiKeyProtected) is { } saved)
        {
            ApiKeyBox.Text = saved;
            KeyStatus.Text = "A key is saved.";
        }
        else if (SettingsStore.ResolveApiKey(settings) is not null) KeyStatus.Text = "Using GEMINI_API_KEY from your environment.";
        ShowEngine(settings.Model);
        _loading = false;

        PrivateMode.Changed += Refresh;
        controller.KeysStopped += OnKeysStopped;
        Activated += (_, _) => Refresh(); // back from System Settings, perhaps with Accessibility allowed
        Closed += (_, _) =>
        {
            PrivateMode.Changed -= Refresh;
            controller.KeysStopped -= OnKeysStopped;
        };
        Refresh();
    }

    private SpeechEngine SelectedEngine =>
        PrivateEngine.IsChecked == true ? SpeechEngines.Private : EconomyEngine.IsChecked == true ? SpeechEngines.Economy : SpeechEngines.Live;

    private void ShowEngine(string model)
    {
        var engine = SpeechEngines.For(model);
        PrivateEngine.IsChecked = engine.IsLocal;
        EconomyEngine.IsChecked = engine == SpeechEngines.Economy;
        LiveEngine.IsChecked = !engine.IsLocal && engine != SpeechEngines.Economy;
    }

    private void Refresh() => Refresh(startKeys: true);

    // Back from System Settings with Accessibility allowed, the key hook starts; after it stopped, it isn't retried here.
    private void Refresh(bool startKeys)
    {
        var allowed = !OperatingSystem.IsMacOS() || Quartz.AXIsProcessTrusted();
        if (startKeys && OperatingSystem.IsMacOS() && allowed && !_controller.KeysRunning) _controller.StartKeys();
        AccessibilityNote.Text = allowed
            ? "Allowed. Dhun can see the dictation key and paste for you."
            : "Lets Dhun see the dictation key and paste for you. Turn Dhun on in the list, then come back here.";
        AccessibilityButton.IsVisible = !allowed;

        Status.Text = !allowed ? "Allow Accessibility below, so Dhun can hear the dictation key."
            : !_controller.ReadyToDictate
                ? SelectedEngine.IsLocal ? "Download Private mode below, or use Gemini with a key." : "Add your Gemini key below, or pick Private."
                : $"Ready. Hold {_controller.TriggerName} anywhere and talk.";

        // Private mode's download.
        var (done, total) = PrivateMode.Progress;
        PrivateProgress.IsVisible = PrivateMode.Downloading;
        PrivateRemove.IsVisible = !PrivateMode.Downloading && (LocalModels.Installed || LocalModels.Missing < LocalModels.TotalBytes);
        PrivateDownload.IsVisible = !LocalModels.Installed || PrivateMode.Downloading;
        if (PrivateMode.Downloading)
        {
            PrivateProgress.Value = total == 0 ? 0 : (double)done / total;
            PrivateStatus.Text = $"Downloading: {Size(done)} of {Size(total)}. It carries on if you close this window.";
            PrivateDownload.Content = "Stop";
        }
        else if (LocalModels.Installed)
        {
            PrivateStatus.Text = LocalEngine.Shared.Loaded ? $"Downloaded ({Size(LocalModels.TotalBytes)}) and ready." : $"Downloaded ({Size(LocalModels.TotalBytes)}).";
        }
        else
        {
            var partial = LocalModels.Missing < LocalModels.TotalBytes;
            PrivateStatus.Text = PrivateMode.Problem ?? (partial
                ? $"{Size(LocalModels.TotalBytes - LocalModels.Missing)} of {Size(LocalModels.TotalBytes)} downloaded."
                : $"A one-time {Size(LocalModels.TotalBytes)} download.");
            PrivateDownload.Content = partial ? "Resume" : "Download";
        }
        RemoveKey.IsVisible = _controller.Settings.ApiKeyProtected is not null;
    }

    private void OnKeysStopped(string why)
    {
        Refresh(startKeys: false);
        if (OperatingSystem.IsMacOS() && Quartz.AXIsProcessTrusted())
            Status.Text = $"Dhun couldn't watch the keyboard ({why}). Quit Dhun and open it again.";
    }

    private void Apply(Action<AppSettings> change)
    {
        if (_loading) return;
        var settings = _controller.Settings.Clone();
        change(settings);
        _controller.ApplySettings(settings);
        Refresh();
    }

    private void OnEngineChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true }) Apply(settings => settings.Model = SelectedEngine.Model);
    }

    private void OnPrivateDownload(object? sender, RoutedEventArgs e)
    {
        if (PrivateMode.Downloading)
        {
            PrivateMode.CancelDownload();
            return;
        }
        PrivateEngine.IsChecked = true; // downloading it means wanting it
        PrivateMode.StartDownload();
        Refresh();
    }

    private void OnPrivateRemove(object? sender, RoutedEventArgs e)
    {
        PrivateMode.Remove();
        Refresh();
    }

    private async void OnSaveKey(object? sender, RoutedEventArgs e)
    {
        var key = ApiKeyBox.Text?.Trim() ?? "";
        if (key.Length == 0)
        {
            KeyStatus.Text = "Paste a key first.";
            return;
        }
        SaveKey.IsEnabled = false;
        KeyStatus.Text = "Checking with Gemini…";
        var watch = Stopwatch.StartNew();
        string? problem = null;
        try
        {
            var model = SelectedEngine.IsLocal ? SpeechEngines.Live.Model : SelectedEngine.Model;
            await TranscriptionSessions.TestAsync(new TranscriptionOptions { ApiKey = key, Model = model });
        }
        catch (TranscriptionException ex) when (ex.Kind == TranscriptionErrorKind.InvalidKey)
        {
            KeyStatus.Text = ex.UserMessage;
            SaveKey.IsEnabled = true;
            return;
        }
        catch (TranscriptionException ex)
        {
            problem = ex.UserMessage; // saved anyway: the key may be fine and the network not
        }
        finally
        {
            SaveKey.IsEnabled = true;
        }

        try
        {
            var stored = SettingsStore.Protect(key);
            // A key with Private mode not downloaded means the key is how they'll dictate.
            Apply(settings =>
            {
                settings.ApiKeyProtected = stored;
                if (SettingsStore.ResolveApiKey(settings) is not null && SpeechEngines.For(settings.Model).IsLocal && !LocalModels.Installed)
                    settings.Model = SpeechEngines.Live.Model;
            });
            ShowEngine(_controller.Settings.Model);
            KeyStatus.Text = problem is null ? $"Saved. Gemini answered in {watch.ElapsedMilliseconds:N0} ms." : $"Saved, but it couldn't be checked: {problem}";
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
            Log.Error("The key wasn't saved", ex);
            KeyStatus.Text = "Dhun couldn't save the key.";
        }
    }

    private void OnRemoveKey(object? sender, RoutedEventArgs e)
    {
        SettingsStore.Vault?.Delete();
        ApiKeyBox.Text = "";
        KeyStatus.Text = "Key removed.";
        Apply(settings => settings.ApiKeyProtected = null);
    }

    private void OnGetKey(object? sender, RoutedEventArgs e) => MacSystem.Open(KeyPage);

    private void OnTriggerChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (TriggerBox.SelectedIndex >= 0) Apply(settings => settings.Trigger = Triggers[TriggerBox.SelectedIndex]);
    }

    private void OnStartAtLoginChanged(object? sender, RoutedEventArgs e) =>
        Apply(settings => settings.StartWithWindows = StartAtLogin.IsChecked == true);

    private void OnOpenAccessibility(object? sender, RoutedEventArgs e)
    {
        GlobalKeys.Allowed(prompt: true); // adds Dhun to the list, so there's a switch to turn on
        MacSystem.OpenAccessibilitySettings();
    }

    private void OnOpenMicrophone(object? sender, RoutedEventArgs e) => MacSystem.OpenMicrophoneSettings();

    private void OnShowLogs(object? sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(Log.Folder);
        MacSystem.Open(Log.Folder);
    }

    private static string Size(long bytes) => bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.0} GB" : $"{bytes / 1e6:0} MB";
}
