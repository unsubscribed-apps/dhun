namespace VoxType.Mac.Platform;

/// <summary>The app in front (NSWorkspace), where the words go. Call on the UI thread.</summary>
internal static class FrontApp
{
    /// <param name="Pid">Its process id.</param>
    /// <param name="Name">Its executable's name ("Slack", "Google Chrome"), which <see cref="Core.Context.AppCatalog"/> reads.</param>
    public sealed record Info(int Pid, string Name);

    public static Info? Current()
    {
        using var pool = ObjC.Pool.Open();
        var workspace = ObjC.Send(ObjC.Class("NSWorkspace"), ObjC.Sel("sharedWorkspace"));
        var app = ObjC.Send(workspace, ObjC.Sel("frontmostApplication"));
        if (app == IntPtr.Zero) return null;
        var pid = ObjC.SendInt(app, ObjC.Sel("processIdentifier"));
        var url = ObjC.Send(app, ObjC.Sel("executableURL"));
        var name = url == IntPtr.Zero ? null : ObjC.ToManaged(ObjC.Send(url, ObjC.Sel("lastPathComponent")));
        return new Info(pid, name ?? ObjC.ToManaged(ObjC.Send(app, ObjC.Sel("localizedName"))) ?? "");
    }

    /// <summary>Dhun itself is in front: a window of its own took focus.</summary>
    public static bool IsDhun(Info? app) => app?.Pid == Environment.ProcessId;

    /// <summary>Bring an app back to the front, for when Dhun's own window took focus from it.</summary>
    public static void Activate(int pid)
    {
        using var pool = ObjC.Pool.Open();
        var app = ObjC.Send(ObjC.Class("NSRunningApplication"), ObjC.Sel("runningApplicationWithProcessIdentifier:"), pid);
        if (app != IntPtr.Zero) ObjC.SendBool(app, ObjC.Sel("activateWithOptions:"), 0);
    }
}
