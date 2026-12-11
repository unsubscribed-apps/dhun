using System.Diagnostics;
using System.Security;
using VoxType.Core;
using VoxType.Core.Diagnostics;

namespace VoxType.Mac.Platform;

/// <summary>Start at login, System Settings panes, sounds: small macOS conveniences.</summary>
internal static class MacSystem
{
    public const string BundleId = "io.dhun.dictation";
    public const string BackgroundArgument = "--background";

    /// <summary>The bundle id under the former name (<see cref="Product.FormerName"/>), whose login item opens the old app.</summary>
    private const string FormerBundleId = "io.myna.dictation";

    private static string AgentPath => AgentFor(BundleId);

    private static string AgentFor(string bundleId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", $"{bundleId}.plist");

    /// <summary>Removes the former name's login item: it opens the old app, which would answer the dictation key too.</summary>
    public static void RemoveFormerLoginItem()
    {
        try
        {
            var former = AgentFor(FormerBundleId);
            if (!File.Exists(former)) return;
            File.Delete(former);
            Log.Info($"removed the {Product.FormerName} login item");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("The former login item couldn't be removed", ex);
        }
    }

    /// <summary>The Dhun.app this runs from; null when it runs outside a bundle (development).</summary>
    public static string? AppBundle
    {
        get
        {
            // .../Dhun.app/Contents/MacOS/Dhun
            var macOs = Path.GetDirectoryName(Environment.ProcessPath);
            var bundle = macOs is null ? null : Path.GetDirectoryName(Path.GetDirectoryName(macOs));
            return bundle is not null && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? bundle : null;
        }
    }

    public static bool StartsAtLogin => File.Exists(AgentPath);

    /// <summary>
    /// A LaunchAgent that opens this Dhun.app at login, in the background. Rewritten at every start while on, so a moved
    /// app never leaves an entry pointing nowhere.
    /// </summary>
    public static void StartAtLogin(bool on)
    {
        try
        {
            if (!on || AppBundle is not { } app)
            {
                if (File.Exists(AgentPath)) File.Delete(AgentPath);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(AgentPath)!);
            File.WriteAllText(AgentPath, $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0">
                <dict>
                    <key>Label</key>
                    <string>{BundleId}</string>
                    <key>ProgramArguments</key>
                    <array>
                        <string>/usr/bin/open</string>
                        <string>-g</string>
                        <string>-a</string>
                        <string>{SecurityElement.Escape(app)}</string>
                        <string>--args</string>
                        <string>{BackgroundArgument}</string>
                    </array>
                    <key>RunAtLoad</key>
                    <true/>
                    <key>LimitLoadToSessionType</key>
                    <string>Aqua</string>
                </dict>
                </plist>
                """);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Start at login couldn't be changed", ex);
        }
    }

    public static void OpenAccessibilitySettings() =>
        Open("x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility");

    public static void OpenMicrophoneSettings() =>
        Open("x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone");

    public static void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo("/usr/bin/open", [target]) { UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error($"Couldn't open {target}", ex);
        }
    }

    /// <summary>A system sound by name ("Tink", "Pop"), quietly skipped if it can't play.</summary>
    public static void Play(string sound)
    {
        try
        {
            using var pool = ObjC.Pool.Open();
            var player = ObjC.Send(ObjC.Class("NSSound"), ObjC.Sel("soundNamed:"), ObjC.String(sound));
            if (player != IntPtr.Zero) ObjC.SendBool(player, ObjC.Sel("play"));
        }
        catch (Exception ex)
        {
            Log.Error("Sound didn't play", ex);
        }
    }
}
