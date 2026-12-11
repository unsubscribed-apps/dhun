using VoxType.Core.Diagnostics;

namespace VoxType.Mac.Platform;

internal enum PasteResult
{
    Pasted,

    /// <summary>Not pasted: the text is on the clipboard for the user to paste.</summary>
    OnClipboard,
}

/// <summary>
/// Puts text where the cursor is: the pasteboard gets the text, Cmd+V goes to the app in front, and what the user had
/// copied comes back. Cmd+V is posted with CoreGraphics (the Accessibility permission covers it). Unlike Windows, a Mac
/// app's read of the pasteboard can't be seen, so the user's clipboard comes back after a fixed wait, and only if nobody
/// else changed the pasteboard meanwhile. Call on the UI thread.
/// </summary>
internal static class Paster
{
    // Native apps read on Cmd+V at once and Electron apps within about 150 ms; a remote desktop can take longer.
    private static readonly TimeSpan ReadWindow = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ModifierWait = TimeSpan.FromSeconds(1.5);

    /// <summary>Until then, the Cmd and V key events the hook sees are Dhun's own.</summary>
    public static DateTime PostingUntil { get; private set; }

    public static async Task<(PasteResult Result, string? Why)> PasteAsync(string text, FrontApp.Info? target)
    {
        // A held key turns Cmd+V into something else (Cmd+Option+V moves files in the Finder).
        var waited = TimeSpan.Zero;
        while (Quartz.ModifiersHeld && waited < ModifierWait)
        {
            await Task.Delay(50);
            waited += TimeSpan.FromMilliseconds(50);
        }
        if (Quartz.ModifiersHeld) return Leave(text, "You were holding a key, so Dhun didn't paste.");

        // Dhun's own window (Settings, or the pill if macOS gave it focus) is no place for the text: back to where it was going.
        var front = FrontApp.Current();
        if (FrontApp.IsDhun(front))
        {
            if (target is null || FrontApp.IsDhun(target)) return Leave(text, "No app was ready for the text.");
            FrontApp.Activate(target.Pid);
            await Task.Delay(150);
            if (FrontApp.IsDhun(FrontApp.Current())) return Leave(text, "Dhun couldn't get back to the app you were in.");
        }

        var saved = Pasteboard.Save();
        var ours = Pasteboard.WriteText(text);
        PostingUntil = DateTime.UtcNow.AddMilliseconds(300);
        PressCommandV();
        await Task.Delay(ReadWindow);
        if (Pasteboard.ChangeCount == ours) Pasteboard.Restore(saved);
        else Log.Info("the pasteboard changed during the paste: the user's clipboard wasn't put back");
        if (!saved.Complete) Log.Info("the clipboard held over 64 MB, so it wasn't put back after the paste");
        return (PasteResult.Pasted, null);
    }

    /// <summary>The text on the clipboard for the user to paste, with no transient marker so clipboard managers may keep it.</summary>
    public static void Copy(string text) => Pasteboard.WriteText(text, transient: false);

    private static (PasteResult, string?) Leave(string text, string why)
    {
        Copy(text);
        return (PasteResult.OnClipboard, $"{why} It's on your clipboard: press ⌘V.");
    }

    private static void PressCommandV()
    {
        var source = Quartz.CGEventSourceCreate(Quartz.CombinedSessionState);
        try
        {
            foreach (var down in new[] { true, false })
            {
                var key = Quartz.CGEventCreateKeyboardEvent(source, Quartz.KeyV, down);
                if (key == IntPtr.Zero) throw new InvalidOperationException("macOS refused to create the Cmd+V key event.");
                Quartz.CGEventSetFlags(key, Quartz.CommandFlag);
                Quartz.CGEventPost(Quartz.HidEventTap, key);
                Quartz.CFRelease(key);
            }
        }
        finally
        {
            if (source != IntPtr.Zero) Quartz.CFRelease(source);
        }
    }
}
