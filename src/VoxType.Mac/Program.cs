using System.Runtime.InteropServices;
using Avalonia;
using VoxType.Core;
using VoxType.Core.Diagnostics;

namespace VoxType.Mac;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--self-test", .. var rest]) return SelfTest.Run(rest.FirstOrDefault());
        if (args is ["--install-private"]) return SelfTest.InstallPrivate();

        // One Dhun at a time: a second launch (the app opened again from Finder) just exits.
        using var single = new Mutex(initiallyOwned: true, $"{Product.DataFolder}.SingleInstance", out var first);
        if (!first) return 0;

        AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteCrash(e.ExceptionObject as Exception, "background thread", e.IsTerminating);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("Unobserved task exception", e.Exception);
            e.SetObserved();
        };
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia's designer uses this too.
    // A menu bar app: no Dock icon or app menu. Avalonia makes every app a regular one unless told, whatever LSUIElement says.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().With(new MacOSPlatformOptions { ShowInDock = false }).LogToTrace();

    /// <summary>A crash file next to the log: the version, macOS version and stack, never a transcript or the key.</summary>
    public static void WriteCrash(Exception? exception, string where, bool fatal)
    {
        Log.Error($"Unhandled exception on the {where}{(fatal ? " (fatal)" : "")}", exception);
        try
        {
            Directory.CreateDirectory(Log.Folder);
            File.WriteAllText(Path.Combine(Log.Folder, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt"),
                $"{Product.Name} {App.Version}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, .NET {Environment.Version}\n" +
                $"{DateTimeOffset.Now:O} on the {where}{(fatal ? ", fatal" : "")}\n\n{exception}\n");
        }
        catch (Exception)
        {
            // The log line above is the fallback.
        }
    }
}
