using System.Diagnostics;
using System.Globalization;
using System.Windows.Automation;
using VoxType.Core.Context;
using VoxType.Core.Settings;
using VoxType.Core.Text;

namespace VoxType.App.Platform;

/// <summary>Where a dictation goes, captured the moment the key is released.</summary>
/// <param name="FieldId">The focused field's UI Automation id, read alongside, so a switch to another field is caught.</param>
internal sealed record InsertTarget(
    IntPtr Window,
    string ProcessName,
    uint ProcessId,
    string WindowClass,
    Task<FocusInfo> Focus,
    Task<int[]?> FieldId)
{
    /// <summary>Remote desktops and virtual machines read the clipboard only when the remote side pastes, sometimes seconds later.</summary>
    public bool IsRemote => TextInserter.RemoteApps.Contains(ProcessName);
}

internal enum InsertOutcomeKind
{
    /// <summary>The app read the text from the clipboard: the paste happened.</summary>
    Pasted,

    /// <summary>Not pasted, but the text is on the clipboard for the user to paste themselves.</summary>
    OnClipboard,

    NoTarget,
    PasswordField,
    ClipboardBusy,
    NotFound,
}

/// <param name="Shaped">Exactly what went into the field (line breaks joined, trailing space added).</param>
/// <param name="KeysAtPaste">The user's key count the moment Ctrl+V went out: any typing after it may have moved the text.</param>
internal sealed record InsertOutcome(InsertOutcomeKind Kind, string Message, string Shaped = "", bool SingleLine = false, long KeysAtPaste = 0)
{
    public static InsertOutcome Pasted(string shaped, bool singleLine, long keysAtPaste) =>
        new(InsertOutcomeKind.Pasted, "", shaped, singleLine, keysAtPaste);
}

/// <summary>
/// Puts text where the cursor is: clipboard + Ctrl+V, then the user's clipboard comes back. A paste counts only when the app
/// actually reads the text (<see cref="PasteClipboard"/>); otherwise the text stays on the clipboard and the user is told.
/// Never presses Enter. Skips password fields. Terminals get a single line so nothing runs by accident.
/// </summary>
internal sealed class TextInserter : IDisposable
{
    public static readonly HashSet<string> RemoteApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "mstsc", "msrdc", "wfica32", "CDViewer", "vmware-view", "vmware", "vmconnect", "VirtualBoxVM",
    };

    // Console windows report the program they run (python, ssh), not a terminal, so the window class tells them apart.
    private static readonly HashSet<string> ConsoleClasses = new(StringComparer.Ordinal)
    {
        "ConsoleWindowClass", "CASCADIA_HOSTING_WINDOW_CLASS", "PuTTY", "mintty", "VirtualConsoleClass",
    };

    private static readonly TimeSpan ReadWait = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan RemoteReadWait = TimeSpan.FromSeconds(6);
    private static readonly bool DhunIsElevated = NativeMethods.IsElevated((uint)Environment.ProcessId);

    private readonly PasteClipboard _clipboard = new();

    // The user's clipboard, waiting to go back after the paste that offered this.
    private (ClipboardSnapshot Snapshot, int Offer)? _pendingRestore;

    /// <summary>
    /// True while Ctrl is held only because Right Ctrl, the dictation key, is down for the next dictation. Ctrl+V is still
    /// Ctrl+V then, so the paste needn't wait for it (and the earlier dictation used to give up after 2 s).
    /// </summary>
    public Func<bool> TriggerCtrlHeld { get; set; } = () => false;

    /// <summary>Call at release. The focused field is read while Gemini finishes, so the paste doesn't wait for it.</summary>
    public InsertTarget CaptureTarget()
    {
        var window = NativeMethods.GetForegroundWindow();
        uint processId = 0;
        if (window != IntPtr.Zero) NativeMethods.GetWindowThreadProcessId(window, out processId);
        return new InsertTarget(window, ProcessName(processId), processId, NativeMethods.ClassName(window),
            FocusInfo.ReadAsync(TimeSpan.FromMilliseconds(300)), FieldReader.FocusedIdAsync(TimeSpan.FromMilliseconds(400)));
    }

    /// <summary>
    /// Put <paramref name="text"/> where the user is. Whenever it can't be pasted, it is left on the clipboard, so a
    /// dictation is never lost. <paramref name="keysTyped"/> reads the user's key count, sampled as Ctrl+V goes out.
    /// </summary>
    public async Task<InsertOutcome> InsertAsync(string text, InsertTarget target, AppSettings settings, Func<long> keysTyped)
    {
        if (target.Window == IntPtr.Zero) return LeaveOnClipboard(text, "There was no window to paste into.");
        if (NativeMethods.GetForegroundWindow() != target.Window) return LeaveOnClipboard(text, "You switched windows, so it wasn't pasted.");

        var focus = await target.Focus;
        if (focus.IsUnknown) focus = await FocusInfo.ReadAsync(TimeSpan.FromMilliseconds(700)); // a slow app: ask once more
        if (focus.IsPassword)
            return new(InsertOutcomeKind.PasswordField, "That's a password field, so nothing was pasted. Copy last dictation in the tray has it.");
        if (!DhunIsElevated && NativeMethods.IsElevated(target.ProcessId))
            return LeaveOnClipboard(text, "That window runs as administrator, and Windows doesn't let Dhun type into it.");

        var singleLine = settings.TerminalSingleLine && IsTerminal(target, focus);
        var shaped = TextShaper.ForInsertion(text, singleLine, trailingSpace: settings.TrailingSpace);
        if (shaped.Length == 0) return InsertOutcome.Pasted("", singleLine, keysTyped());

        var outcome = await PasteAsync(shaped, target.Window, await target.FieldId, target.IsRemote, keysTyped);
        return outcome.Kind == InsertOutcomeKind.Pasted ? outcome with { SingleLine = singleLine } : outcome;
    }

    /// <summary>
    /// Swaps the text Dhun just pasted for <paramref name="text"/>: selects back over it, reads the selection back, and only
    /// when it is exactly the old paste pastes over it (or deletes it when <paramref name="text"/> is empty). Anything else,
    /// including a selection that can't be read, puts the cursor back and touches nothing.
    /// </summary>
    public async Task<InsertOutcome> ReplaceAsync(
        string oldShaped, int[] fieldId, IntPtr window, string text, bool singleLine, AppSettings settings, Func<long> keysTyped)
    {
        const string NotFound = "Couldn't find your last dictation. Select it and edit it by hand.";
        if (!await KeyboardInput.WaitForModifiersReleasedAsync(TimeSpan.FromMilliseconds(600)))
            return new(InsertOutcomeKind.NotFound, "Let go of the keys you're holding, then try the edit again.");
        if (NativeMethods.GetForegroundWindow() != window) return new(InsertOutcomeKind.NotFound, NotFound);

        var shaped = text.Length == 0 ? "" : TextShaper.ForInsertion(text, singleLine, trailingSpace: settings.TrailingSpace);
        KeyboardInput.SendSelectBackward(new StringInfo(oldShaped.Replace("\r\n", "\n")).LengthInTextElements);

        // Word and browsers take a while to work through hundreds of Shift+Left presses: read until the selection is the
        // paste, or stops growing.
        string? selected = null;
        var lastLength = -2;
        var steady = 0;
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(1200);
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(60);
            selected = await FieldReader.SelectionAsync(fieldId, TimeSpan.FromMilliseconds(300));
            if (FieldReader.SameSelection(selected, oldShaped)) break;
            var length = selected?.Length ?? -1;
            if (length != lastLength)
            {
                lastLength = length;
                steady = 0;
            }
            else if (++steady >= 2) break;
        }
        if (!FieldReader.SameSelection(selected, oldShaped))
        {
            if (NativeMethods.GetForegroundWindow() == window) KeyboardInput.SendCollapseRight();
            Log.Info(selected is null ? "spoken edit stopped: the selection can't be read" : "spoken edit stopped: the selection isn't the last paste");
            return new(InsertOutcomeKind.NotFound, NotFound);
        }
        // The last look before anything is deleted: the same window, the same field.
        if (NativeMethods.GetForegroundWindow() != window
            || await FieldReader.FocusedIdAsync(TimeSpan.FromMilliseconds(200)) is not { } now || !Automation.Compare(now, fieldId))
            return new(InsertOutcomeKind.NotFound, NotFound);

        if (shaped.Length == 0)
        {
            var keys = keysTyped();
            KeyboardInput.SendBackspace();
            return InsertOutcome.Pasted("", singleLine, keys);
        }
        var outcome = await PasteAsync(shaped, window, fieldId, remote: false, keysTyped);
        if (outcome.Kind != InsertOutcomeKind.Pasted && NativeMethods.GetForegroundWindow() == window) KeyboardInput.SendCollapseRight();
        return outcome.Kind == InsertOutcomeKind.Pasted ? outcome with { SingleLine = singleLine } : outcome;
    }

    /// <summary>The text on the clipboard with the privacy markers, for the user to paste where they like.</summary>
    public bool OfferForManualPaste(string text) => _clipboard.TryOffer(text, privateFromMonitors: true, out _);

    public void Dispose() => _clipboard.Dispose();

    private async Task<InsertOutcome> PasteAsync(string text, IntPtr window, int[]? fieldId, bool remote, Func<long> keysTyped)
    {
        // The user's clipboard is the snapshot a paste moments ago is still waiting to put back, never Dhun's own text.
        ClipboardSnapshot? previous;
        if (_pendingRestore is { } pending)
        {
            previous = pending.Snapshot;
            _pendingRestore = null;
        }
        else if (_clipboard.HoldsTranscript) previous = null;
        else previous = await ClipboardSnapshot.CaptureAsync(TimeSpan.FromMilliseconds(700));

        if (!_clipboard.TryOffer(text, privateFromMonitors: !remote, out var read, armed: false))
            return new(InsertOutcomeKind.ClipboardBusy, "Another app is holding the clipboard. Copy last dictation in the tray has your text.");
        var offer = _clipboard.Offer;

        // From here the text is on the clipboard, so every way out leaves it there for the user, ready for their Ctrl+V.
        try
        {
            return await SendPasteAsync(text, window, fieldId, remote, keysTyped, previous, read, offer);
        }
        finally
        {
            _clipboard.Arm();
        }
    }

    private async Task<InsertOutcome> SendPasteAsync(
        string text, IntPtr window, int[]? fieldId, bool remote, Func<long> keysTyped, ClipboardSnapshot? previous, Task<PasteReceipt> read, int offer)
    {
        if (!await KeyboardInput.WaitForModifiersReleasedAsync(TimeSpan.FromSeconds(2), TriggerCtrlHeld))
            return OnClipboard("You were holding a key, so it wasn't pasted.");
        if (NativeMethods.GetForegroundWindow() != window) return OnClipboard("You switched windows, so it wasn't pasted.");
        var now = await FieldReader.FocusedFieldAsync(TimeSpan.FromMilliseconds(200));
        if (now.IsPassword)
            return new(InsertOutcomeKind.PasswordField, "You moved into a password field, so nothing was pasted. It's on your clipboard: press Ctrl+V where you want it.");
        if (fieldId is not null && now.Id is { } id && !Automation.Compare(id, fieldId))
            return OnClipboard("You moved to another field, so it wasn't pasted.");

        var keysAtPaste = keysTyped();
        var watch = Stopwatch.StartNew();
        _clipboard.ArmFor(PasteReaders(window)); // the first read from here on by the app is the paste
        if (!KeyboardInput.SendCtrlV()) return OnClipboard("Windows blocked the paste.");

        var receipt = await WaitAsync(read, remote ? RemoteReadWait : ReadWait);
        if (!receipt.Read)
        {
            Log.Info(receipt.Replaced ? "paste not confirmed: the clipboard changed first" : $"paste not confirmed: nothing read the clipboard in {watch.ElapsedMilliseconds} ms");
            return receipt.Replaced
                ? new(InsertOutcomeKind.OnClipboard, "Couldn't confirm the paste. Copy last dictation in the tray has your text.")
                : OnClipboard("This app didn't take the paste.");
        }

        Log.Info($"paste read {watch.ElapsedMilliseconds} ms after Ctrl+V{(receipt.ReaderProcessId is 0 ? "" : $" by {ProcessName((uint)receipt.ReaderProcessId)}")}");
        if (previous is not null)
        {
            _pendingRestore = (previous, offer);
            _ = RestoreAsync(offer);
        }
        return InsertOutcome.Pasted(text, singleLine: false, keysAtPaste);
    }

    /// <summary>
    /// The processes whose clipboard read is this window taking the paste: the window's own, any process with a window
    /// inside it (a Store app runs in its own process inside ApplicationFrameHost's frame), others of the same program (a
    /// browser's helpers), and the console host for a console window. Anything else is a clipboard watcher.
    /// </summary>
    private static Func<int, bool> PasteReaders(IntPtr window)
    {
        if (NativeMethods.GetWindowThreadProcessId(window, out var owner) == 0 || owner == 0) return _ => true; // can't tell: anyone's read counts
        var owners = new HashSet<int> { (int)owner };
        EnumChildWindows(window, (child, _) =>
        {
            if (NativeMethods.GetWindowThreadProcessId(child, out var pid) != 0) owners.Add((int)pid);
            return true;
        }, IntPtr.Zero);
        var program = ProcessName(owner);
        var console = NativeMethods.ClassName(window) == "ConsoleWindowClass";
        return reader =>
        {
            if (owners.Contains(reader)) return true;
            var name = ProcessName((uint)reader);
            return string.Equals(name, program, StringComparison.OrdinalIgnoreCase)
                || console && name is "conhost" or "OpenConsole";
        };
    }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr parameter);

    // Apps can read a paste more than once (formats, then data), so the user's clipboard comes back a moment later, and only
    // over this paste's own text: a dictation pasting right behind it takes the snapshot over instead.
    private async Task RestoreAsync(int offer)
    {
        await Task.Delay(200);
        if (_pendingRestore is not { } pending || pending.Offer != offer) return;
        _pendingRestore = null;
        if (_clipboard.Holds(offer) && !pending.Snapshot.Restore()) Log.Info("the clipboard could not be restored; it still holds the dictation");
    }

    private InsertOutcome LeaveOnClipboard(string text, string why) =>
        _clipboard.TryOffer(text, privateFromMonitors: true, out _)
            ? OnClipboard(why)
            : new(InsertOutcomeKind.ClipboardBusy, $"{why} Copy last dictation in the tray has your text.");

    private static InsertOutcome OnClipboard(string why) => new(InsertOutcomeKind.OnClipboard, $"{why} It's on your clipboard: press Ctrl+V.");

    private static async Task<PasteReceipt> WaitAsync(Task<PasteReceipt> read, TimeSpan wait) =>
        await Task.WhenAny(read, Task.Delay(wait)) == read ? await read : PasteReceipt.None;

    private static bool IsTerminal(InsertTarget target, FocusInfo focus) =>
        AppCatalog.Classify(target.ProcessName, null) == AppKind.Terminal
        || ConsoleClasses.Contains(target.WindowClass)
        || focus.ClassName.Contains("xterm", StringComparison.OrdinalIgnoreCase); // VS Code's terminal is an xterm.js text area

    private static string ProcessName(uint processId)
    {
        if (processId == 0) return "";
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch (Exception)
        {
            return "";
        }
    }
}

/// <summary>What UI Automation says about the focused control. Slow apps time out to <see cref="Unknown"/>.</summary>
internal readonly record struct FocusInfo(bool IsPassword, string ClassName, bool IsUnknown = false)
{
    public static FocusInfo Unknown => new(false, "", IsUnknown: true);

    public static async Task<FocusInfo> ReadAsync(TimeSpan timeout)
    {
        var read = Task.Run(() =>
        {
            try
            {
                var element = AutomationElement.FocusedElement;
                if (element is null) return Unknown;
                var isPassword = element.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty) is true;
                var className = element.GetCurrentPropertyValue(AutomationElement.ClassNameProperty) as string ?? "";
                return new FocusInfo(isPassword, className);
            }
            catch (Exception)
            {
                return Unknown;
            }
        });
        var finished = await Task.WhenAny(read, Task.Delay(timeout));
        return finished == read ? await read : Unknown;
    }
}
