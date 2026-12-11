using Velopack;
using VoxType.App.Platform;

namespace VoxType.App;

internal static class Program
{
    [STAThread]
    public static void Main()
    {
        // Installed with Dhun-win-Setup.exe, the installer calls Dhun.exe with its own arguments at install and uninstall:
        // VelopackApp answers those and exits. Run from anywhere else (a build folder), it does nothing.
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => StartupRegistration.RemoveIfThisCopy()) // no startup entry left pointing at nothing
            .Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
