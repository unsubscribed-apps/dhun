using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace VoxType.App.Platform;

/// <summary>The app and text field the words go into, and where its text cursor is.</summary>
/// <param name="FieldId">UI Automation's id for the focused field, to tell later whether it is still the same one.</param>
/// <param name="TextBefore">Up to 3,000 characters before the cursor. Read on this PC; only names from it ever reach Gemini.</param>
/// <param name="TextAfter">Up to 600 characters after the cursor.</param>
/// <param name="Caret">The text cursor in screen pixels.</param>
internal sealed record FieldContext(
    IntPtr Window,
    string ProcessName,
    string Title,
    int[]? FieldId,
    string? TextBefore,
    string? TextAfter,
    Rect? Caret)
{
    public static readonly FieldContext None = new(IntPtr.Zero, "", "", null, null, null, null);

    public string NearCursor => (TextBefore ?? "") + (TextAfter ?? "");

    /// <summary>
    /// <see cref="TextBefore"/> really ends at the cursor (the app exposes a text pattern). Fields that only expose their
    /// value give the end of the text instead, which says nothing about where the cursor is, so it is no proof for an edit.
    /// </summary>
    public bool CursorKnown { get; init; }

    /// <summary>The focused field is a password box: nothing from this window is read or sent, not even its title.</summary>
    public bool IsPassword { get; init; }
}

/// <summary>
/// Reads the focused field through UI Automation, which works in most apps (Office, browsers, Electron, Win32 edits).
/// Every read runs off the UI thread with a timeout, because a busy app can stall UI Automation calls.
/// </summary>
internal static partial class FieldReader
{
    private const int BeforeChars = 3000;
    private const int AfterChars = 600;
    private const int MaxFieldChars = 20_000;

    /// <summary>The window, app and title, plus the Win32 caret when the app has one. Instant.</summary>
    public static FieldContext Quick()
    {
        var window = NativeMethods.GetForegroundWindow();
        if (window == IntPtr.Zero) return FieldContext.None;
        var threadId = NativeMethods.GetWindowThreadProcessId(window, out var processId);
        return new FieldContext(window, ProcessName(processId), Title(window), null, null, null, Win32Caret(threadId));
    }

    /// <summary><paramref name="quick"/> plus the field's id, the text around its cursor and, where Win32 had none, the cursor.</summary>
    public static async Task<FieldContext> ReadAsync(FieldContext quick, TimeSpan timeout)
    {
        var read = Task.Run(() =>
        {
            try
            {
                var element = AutomationElement.FocusedElement;
                if (element is null) return quick;
                if (element.Current.IsPassword) return quick with { IsPassword = true };
                var id = element.GetRuntimeId();
                var (before, after, caret, cursorKnown) = ReadText(element);
                return quick with { FieldId = id, TextBefore = before, TextAfter = after, Caret = quick.Caret ?? caret, CursorKnown = cursorKnown };
            }
            catch (Exception)
            {
                return quick;
            }
        });
        return await Task.WhenAny(read, Task.Delay(timeout)) == read ? await read : quick;
    }

    /// <summary>The whole text of the field, or null when focus has moved to another field or it can't be read.</summary>
    public static Task<string?> FieldTextAsync(int[] fieldId, TimeSpan timeout) => WithFocusedField(fieldId, timeout, element =>
    {
        if (element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern) && pattern is TextPattern text)
            return text.DocumentRange.GetText(MaxFieldChars);
        return element.TryGetCurrentPattern(ValuePattern.Pattern, out var value) && value is ValuePattern field ? field.Current.Value : null;
    });

    /// <summary>The selected text in the field, or null when it can't be read.</summary>
    public static Task<string?> SelectionAsync(int[] fieldId, TimeSpan timeout) => WithFocusedField(fieldId, timeout, element =>
        element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern) && pattern is TextPattern text && text.GetSelection() is [var range, ..]
            ? range.GetText(MaxFieldChars)
            : null);

    /// <summary>The focused field's id and whether it is a password box; an unknown id when it can't be read in time.</summary>
    public static async Task<(int[]? Id, bool IsPassword)> FocusedFieldAsync(TimeSpan timeout)
    {
        var read = Task.Run(() =>
        {
            try
            {
                var element = AutomationElement.FocusedElement;
                return element is null ? (null, false) : (element.GetRuntimeId(), element.Current.IsPassword);
            }
            catch (Exception)
            {
                return ((int[]?)null, false);
            }
        });
        return await Task.WhenAny(read, Task.Delay(timeout)) == read ? await read : (null, false);
    }

    /// <summary>The focused field's UI Automation id, or null when it can't be read in time (or it is a password field).</summary>
    public static async Task<int[]?> FocusedIdAsync(TimeSpan timeout)
    {
        var read = Task.Run(() =>
        {
            try
            {
                var element = AutomationElement.FocusedElement;
                return element is null || element.Current.IsPassword ? null : element.GetRuntimeId();
            }
            catch (Exception)
            {
                return null;
            }
        });
        return await Task.WhenAny(read, Task.Delay(timeout)) == read ? await read : null;
    }

    /// <summary>Two texts that differ only in spacing and line breaks, as apps often store them differently.</summary>
    public static bool SameText(string? a, string? b) => a is not null && b is not null && Squash(a) == Squash(b);

    /// <summary>
    /// The selection is exactly <paramref name="expected"/>, line endings aside. Strict on purpose: Dhun deletes what is
    /// selected, and a selection that ran one character past its paste (an app that dropped the trailing space) would take
    /// the user's own text with it.
    /// </summary>
    public static bool SameSelection(string? selected, string expected) =>
        selected is not null && Lines(selected) == Lines(expected);

    private static string Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>True when <paramref name="text"/> ends with <paramref name="tail"/>, spacing aside.</summary>
    public static bool EndsWith(string? text, string tail) => text is not null && Squash(text).EndsWith(Squash(tail), StringComparison.Ordinal);

    private static string Squash(string text) => Whitespace().Replace(text, " ").Trim();

    private static async Task<string?> WithFocusedField(int[] fieldId, TimeSpan timeout, Func<AutomationElement, string?> read)
    {
        var task = Task.Run(() =>
        {
            try
            {
                var element = AutomationElement.FocusedElement;
                return element is not null && Automation.Compare(element.GetRuntimeId(), fieldId) ? read(element) : null;
            }
            catch (Exception)
            {
                return null;
            }
        });
        return await Task.WhenAny(task, Task.Delay(timeout)) == task ? await task : null;
    }

    private static (string? Before, string? After, Rect? Caret, bool CursorKnown) ReadText(AutomationElement element)
    {
        if (element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern) && pattern is TextPattern text
            && text.GetSelection() is [var selection, ..])
        {
            var before = selection.Clone();
            before.MoveEndpointByRange(TextPatternRangeEndpoint.End, selection, TextPatternRangeEndpoint.Start);
            before.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -BeforeChars);
            var after = selection.Clone();
            after.MoveEndpointByRange(TextPatternRangeEndpoint.Start, selection, TextPatternRangeEndpoint.End);
            after.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, AfterChars);
            return (before.GetText(BeforeChars), after.GetText(AfterChars), CaretOf(selection), true);
        }

        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var value) && value is ValuePattern field)
        {
            var all = field.Current.Value ?? "";
            // No cursor to go by: the end is the likeliest place for the names, but it is no proof of where the cursor is.
            return (all.Length > BeforeChars ? all[^BeforeChars..] : all, null, null, false);
        }
        return (null, null, null, false);
    }

    // An empty range at the cursor often has no rectangle, so measure the character next to it.
    private static Rect? CaretOf(TextPatternRange selection)
    {
        if (selection.GetBoundingRectangles() is [var own, ..] && own.Height > 0) return new Rect(own.Left, own.Top, 1, own.Height);

        var previous = selection.Clone();
        previous.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -1);
        if (previous.GetBoundingRectangles() is [.., var left] && left.Height > 0) return new Rect(left.Right, left.Top, 1, left.Height);

        var next = selection.Clone();
        next.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, 1);
        return next.GetBoundingRectangles() is [var right, ..] && right.Height > 0 ? new Rect(right.Left, right.Top, 1, right.Height) : null;
    }

    private static Rect? Win32Caret(uint threadId)
    {
        var info = new NativeMethods.GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.GUITHREADINFO>() };
        if (!NativeMethods.GetGUIThreadInfo(threadId, ref info) || info.hwndCaret == IntPtr.Zero) return null;
        var height = info.rcCaret.Bottom - info.rcCaret.Top;
        if (height <= 0) return null;
        var corner = new NativeMethods.POINT { X = info.rcCaret.Left, Y = info.rcCaret.Top };
        return NativeMethods.ClientToScreen(info.hwndCaret, ref corner) ? new Rect(corner.X, corner.Y, 1, height) : null;
    }

    private static string Title(IntPtr window)
    {
        var buffer = new char[512];
        var length = NativeMethods.GetWindowText(window, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : "";
    }

    private static string ProcessName(uint processId)
    {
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

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
