using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using VoxType.App.Platform;
using VoxType.App.UI;
using VoxType.Core;
using VoxType.Core.Settings;
using VoxType.Core.Storage;

namespace VoxType.App;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private EventWaitHandle? _showSettings;
    private RegisteredWaitHandle? _showSettingsWait;
    private DictationController? _controller;
    private TrayIcon? _tray;
    private SettingsWindow? _settingsWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Development helper: Dhun.exe --export-icon <ico> [<preview.png>] regenerates Assets/Dhun.ico.
        if (e.Args is ["--export-icon", var icoPath, .. var rest])
        {
            IconFactory.ExportAppIcon(icoPath, rest.FirstOrDefault());
            Shutdown();
            return;
        }
        // And Dhun.exe --export-mac-icon <icns> regenerates the Mac app's src/VoxType.Mac/Assets/Dhun.icns.
        if (e.Args is ["--export-mac-icon", var icnsPath])
        {
            IconFactory.ExportMacIcon(icnsPath);
            Shutdown();
            return;
        }

        _showSettings = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{Product.DataFolder}.ShowSettings");
        _singleInstance = new Mutex(initiallyOwned: true, $@"Local\{Product.DataFolder}.SingleInstance", out var firstInstance);
        if (!firstInstance)
        {
            // Already running: open that copy's settings instead of starting a second one.
            NativeMethods.AllowSetForegroundWindow(-1);
            _showSettings.Set();
            _showSettings.Dispose();
            _showSettings = null;
            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown();
            return;
        }
        if (Product.Profile is null && Product.FormerCopyRunning(@"Local\"))
        {
            // The copy under the former name and this one would both answer the dictation key, and its open files would stop
            // its data from moving over, so this copy waits until it's gone.
            MessageBox.Show(
                $"{Product.FormerName} is still running. {Product.Name} is its new name, and only one of them can listen for your dictation key.\n\n" +
                $"Quit {Product.FormerName} (right-click the bird in the tray, then Quit {Product.FormerName}), then open {Product.Name} again. " +
                "Your settings, dictionary and usage come with you.",
                Product.Name, MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledUiException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => CrashReport.Write(args.ExceptionObject as Exception, "background thread", fatal: args.IsTerminating);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };
        // Tray menu clicks run through WinForms, which would otherwise show its own error dialog.
        System.Windows.Forms.Application.SetUnhandledExceptionMode(System.Windows.Forms.UnhandledExceptionMode.CatchException);
        System.Windows.Forms.Application.ThreadException += (_, args) => Log.Error("Unhandled tray exception", args.Exception);

        try
        {
            if (Product.Profile is null)
            {
                var moved = DataMigration.FromFormerName();
                if (moved.Count > 0) Log.Info($"data moved over from {Product.FormerName}: {moved.Count} item(s)");
                StartupRegistration.RemoveFormerEntries();
            }
            var store = new SettingsStore();
            if (Product.Profile is null && store.ImportFrom(SettingsStore.LegacyPath)) Log.Info($"settings imported from {Product.LegacyName}");

            Local.LocalSpeech.Register();
            _controller = new DictationController(store);
            // The startup entry names this copy's path: refreshed at every start, so moving Dhun (a new install folder)
            // never leaves Windows starting an old copy, or none.
            if (_controller.Settings.StartWithWindows) StartupRegistration.Apply(true);
            if (Core.Transcription.SpeechEngines.For(_controller.Settings.Model).IsLocal) Local.PrivateMode.WarmUp();
            ThemeManager.Initialize(_controller.Settings.Theme);
            _controller.SettingsNeeded += OpenSettings;
            _controller.UsageChanged += () => _settingsWindow?.RefreshUsage();
            _controller.SettingsLearned += settings => _settingsWindow?.ReloadFromLearned(settings);
            _controller.HistoryChanged += () => _settingsWindow?.RefreshHistory();
            _tray = new TrayIcon(_controller, OpenSettings, Shutdown);
            _controller.Start();
        }
        catch (Exception ex)
        {
            // A copy without its hotkey would hold the single-instance lock and make every relaunch a no-op.
            CrashReport.Write(ex, "startup", fatal: true);
            MessageBox.Show($"{Product.Name} couldn't start: {ex.Message}\n\nDetails are in {Log.Folder}.", Product.Name, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        _showSettingsWait = ThreadPool.RegisterWaitForSingleObject(
            _showSettings, (_, _) => Dispatcher.BeginInvoke(() => OpenSettings()), null, Timeout.Infinite, executeOnlyOnce: false);
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Log.Info($"{Product.Name} {CrashReport.Version} started on Windows {Environment.OSVersion.Version.Build} ({RuntimeInformation.ProcessArchitecture})");

        if (_controller.SettingsProblem is { } problem) _controller.ShowStartupProblem(problem);
        else if (!_controller.ReadyToDictate) OpenSettings();
        else if (!e.Args.Contains(StartupRegistration.BackgroundArgument)) _controller.ShowReady();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _showSettingsWait?.Unregister(null);
        _showSettings?.Dispose();
        _controller?.Dispose();
        _tray?.Dispose();
        if (_singleInstance is not null)
        {
            _singleInstance.ReleaseMutex();
            _singleInstance.Dispose();
        }
        base.OnExit(e);
    }

    // Raised on a system thread.
    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect:
                Dispatcher.BeginInvoke(() => _controller?.OnSessionLocked());
                break;
            case SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect:
                Dispatcher.BeginInvoke(() => _controller?.OnSessionResumed("unlock"));
                break;
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) Dispatcher.BeginInvoke(() => _controller?.OnSessionLocked());
        else if (e.Mode == PowerModes.Resume) Dispatcher.BeginInvoke(() => _controller?.OnSessionResumed("resume"));
    }

    private void OpenSettings()
    {
        if (_controller is null) return;
        if (_settingsWindow is not null)
        {
            if (_settingsWindow.WindowState == WindowState.Minimized) _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Activate();
            return;
        }

        var window = new SettingsWindow(_controller);
        window.Changed += settings =>
        {
            _controller.ApplySettings(settings);
            ThemeManager.Apply(settings.Theme);
        };
        window.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow = window;
        window.Show();
        window.Activate();
    }

    private static void OnUnhandledUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashReport.Write(e.Exception, "UI thread", fatal: false);
        e.Handled = true; // keep the tray app alive
    }
}

/// <summary>
/// A crash file next to the log for anything Dhun didn't expect: the version, Windows build and stack trace, never a
/// transcript or the key. The user can send it along with the log.
/// </summary>
internal static class CrashReport
{
    public static string Version { get; } =
        typeof(CrashReport).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion?.Split('+')[0]
        ?? typeof(CrashReport).Assembly.GetName().Version?.ToString() ?? "unknown";

    public static void Write(Exception? exception, string where, bool fatal)
    {
        Log.Error($"Unhandled exception on the {where}{(fatal ? " (fatal)" : "")}", exception);
        try
        {
            Directory.CreateDirectory(Log.Folder);
            var file = Path.Combine(Log.Folder, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(file,
                $"{Product.Name} {Version}, Windows {Environment.OSVersion.Version}, {RuntimeInformation.ProcessArchitecture}, .NET {Environment.Version}\n" +
                $"{DateTimeOffset.Now:O} on the {where}{(fatal ? ", fatal" : "")}\n\n{exception}\n");
        }
        catch (Exception)
        {
            // The log line above is the fallback.
        }
    }
}
