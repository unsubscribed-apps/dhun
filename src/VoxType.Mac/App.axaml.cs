using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using VoxType.Core;
using VoxType.Core.Diagnostics;
using VoxType.Core.Settings;
using VoxType.Core.Storage;
using VoxType.Core.Transcription;
using VoxType.Local;
using VoxType.Mac.Platform;
using VoxType.Mac.UI;

namespace VoxType.Mac;

/// <summary>
/// Dhun in the menu bar: the icon and its menu, Settings on demand, and the dictation loop behind them. No Dock icon
/// (LSUIElement in Info.plist), like other menu bar apps.
/// </summary>
public partial class App : Application
{
    private MacController? _controller;
    private TrayIcon? _tray;
    private SettingsWindow? _settings;
    private WindowIcon? _idleIcon;
    private WindowIcon? _listeningIcon;

    public static string Version { get; } =
        typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(App).Assembly.GetName().Version?.ToString() ?? "unknown";

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        desktop.Exit += (_, _) => _controller?.Dispose();
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Program.WriteCrash(e.Exception, "UI thread", fatal: false);
            e.Handled = true; // keep the menu bar app alive
        };

        // The copy under the former name would answer the key too, and its open files would stop the move: while it runs,
        // nothing moves and the user is told to quit it.
        var formerRunning = Product.FormerCopyRunning("");
        try
        {
            if (!formerRunning && OperatingSystem.IsMacOS()) // the Windows build of this app is for --preview only
            {
                var moved = DataMigration.FromFormerName();
                if (moved.Count > 0) Log.Info($"data moved over from {Product.FormerName}: {moved.Count} item(s)");
                MacSystem.RemoveFormerLoginItem();
            }
            if (OperatingSystem.IsMacOS()) SettingsStore.Vault = new Keychain();
            var store = new SettingsStore();
            LocalSpeech.Register();
            _controller = new MacController(store);
            _controller.SettingsNeeded += OpenSettings;
            _controller.ListeningChanged += listening =>
            {
                if (_tray is null) return;
                _tray.Icon = listening ? _listeningIcon : _idleIcon;
                MacOSProperties.SetIsTemplateIcon(_tray, !listening);
            };
            _controller.KeysStopped += why => Log.Info($"key hook not running: {why}");
#if DEBUG
            // Development: Dhun --preview <folder> draws Settings and the pill's states to PNGs, with no key hook, then quits.
            if (desktop.Args is ["--preview", var folder, ..])
            {
                _ = Preview.RenderAsync(_controller, folder).ContinueWith(_ => Dispatcher.UIThread.Post(() => desktop.Shutdown()));
                base.OnFrameworkInitializationCompleted();
                return;
            }
#endif
            if (_controller.Settings.StartWithWindows) MacSystem.StartAtLogin(true); // the app may have moved since
            if (SpeechEngines.For(_controller.Settings.Model).IsLocal) PrivateMode.WarmUp();
            BuildTray();
            _controller.StartKeys();
        }
        catch (Exception ex)
        {
            Program.WriteCrash(ex, "startup", fatal: true);
            desktop.Shutdown(1);
            return;
        }

        Log.Info($"{Product.Name} {Version} started on macOS {Environment.OSVersion.Version} ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture})");
        var allowed = !OperatingSystem.IsMacOS() || GlobalKeys.Allowed(prompt: false);
        if (formerRunning)
            _controller.ShowMessage($"{Product.FormerName} is still running. Quit it from the menu bar, then open {Product.Name} again.", error: true);
        else if (_controller.SettingsProblem is { } problem) _controller.ShowMessage(problem, error: true);
        if (!allowed || !_controller.ReadyToDictate) OpenSettings();
        else if (!desktop.Args?.Contains(MacSystem.BackgroundArgument) ?? true) _controller.ShowReady();
        base.OnFrameworkInitializationCompleted();
    }

    private void BuildTray()
    {
        _idleIcon = Mark.MenuBarIcon(listening: false);
        _listeningIcon = Mark.MenuBarIcon(listening: true);
        var menu = new NativeMenu();
        menu.Add(Item("Paste last dictation", () => _ = _controller!.PasteLastAsync()));
        menu.Add(Item("Copy last dictation", () => _controller!.CopyLastTranscript()));
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(Item("Settings…", OpenSettings));
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(Item("Quit Dhun", () => (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown()));
        _tray = new TrayIcon { Icon = _idleIcon, ToolTipText = Product.Name, Menu = menu, IsVisible = true };
        MacOSProperties.SetIsTemplateIcon(_tray, true);
        TrayIcon.SetIcons(this, [_tray]);
    }

    private static NativeMenuItem Item(string header, Action action)
    {
        var item = new NativeMenuItem(header);
        item.Click += (_, _) => action();
        return item;
    }

    private void OpenSettings()
    {
        if (_controller is null) return;
        if (_settings is not null)
        {
            _settings.Activate();
            return;
        }
        _settings = new SettingsWindow(_controller);
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
        _settings.Activate();
    }
}
