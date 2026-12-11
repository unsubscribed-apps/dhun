using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace VoxType.App.Platform;

internal static class ClipboardTools
{
    // Windows' clipboard privacy markers (https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats#cloud-clipboard-and-clipboard-history-formats).
    // Password managers set them; Dhun sets them on every transcript it puts on the clipboard.
    public const string ExcludeFromMonitors = "ExcludeClipboardContentFromMonitorProcessing";
    public const string HistoryFlag = "CanIncludeInClipboardHistory";
    public const string CloudFlag = "CanUploadToCloudClipboard";
    public const string ViewerIgnore = "Clipboard Viewer Ignore"; // the older marker clipboard managers like Ditto honor

    /// <summary>A transcript on the clipboard for the user to paste: kept out of Win+V history, cloud sync and clipboard managers.</summary>
    public static bool TrySetTranscript(string text)
    {
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, text);
        AddPrivacyMarkers(data);
        return TrySet(data);
    }

    public static void AddPrivacyMarkers(DataObject data)
    {
        data.SetData(ExcludeFromMonitors, new MemoryStream(new byte[4]));
        data.SetData(HistoryFlag, new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData(CloudFlag, new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData(ViewerIgnore, new MemoryStream(new byte[4]));
    }

    public static bool TrySet(DataObject data)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(data, copy: true);
                return true;
            }
            catch (ExternalException)
            {
                Thread.Sleep(25); // another app has the clipboard open
            }
        }
        return false;
    }
}

/// <summary>A copy of the user's clipboard, taken before Dhun pastes, so it can be put back.</summary>
internal sealed class ClipboardSnapshot
{
    // Formats worth restoring, cheap ones first. Private formats (Office, design tools) can be slow to render, so they are skipped.
    private static readonly string[] Formats =
    [
        DataFormats.UnicodeText, DataFormats.Text, DataFormats.FileDrop, "Preferred DropEffect", "PNG", DataFormats.Bitmap,
        DataFormats.Html, DataFormats.Rtf,
    ];

    // The source's own privacy markers (a password manager's) travel back with its content.
    private static readonly string[] Markers =
        [ClipboardTools.ExcludeFromMonitors, ClipboardTools.HistoryFlag, ClipboardTools.CloudFlag, ClipboardTools.ViewerIgnore];

    private readonly DataObject _data;

    private ClipboardSnapshot(DataObject data) => _data = data;

    /// <summary>
    /// Read the clipboard on a thread of its own, giving up after <paramref name="budget"/>: a big Excel copy renders its
    /// formats on demand and can take seconds, and the UI thread must stay free to answer the paste. Null when there is
    /// nothing to keep or it took too long (the clipboard then isn't restored, and the log says so).
    /// </summary>
    public static Task<ClipboardSnapshot?> CaptureAsync(TimeSpan budget)
    {
        var result = new TaskCompletionSource<ClipboardSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = DateTime.UtcNow + budget;
        var thread = new Thread(() => result.TrySetResult(Capture(deadline))) { IsBackground = true, Name = "Dhun clipboard snapshot" };
        thread.SetApartmentState(ApartmentState.STA); // OLE clipboard calls need a single-threaded apartment
        thread.Start();
        return WithBudget(result.Task, budget);
    }

    /// <summary>
    /// Put the user's content back. Marked so it doesn't appear in Win+V history a second time; any privacy markers it came
    /// with are restored too. Not marked against clipboard monitors unless it was: remote desktops are monitors, and the
    /// user's own copy must still paste there.
    /// </summary>
    public bool Restore()
    {
        if (!_data.GetDataPresent(ClipboardTools.HistoryFlag)) _data.SetData(ClipboardTools.HistoryFlag, new MemoryStream(BitConverter.GetBytes(0)));
        return ClipboardTools.TrySet(_data);
    }

    private static async Task<ClipboardSnapshot?> WithBudget(Task<ClipboardSnapshot?> capture, TimeSpan budget)
    {
        if (await Task.WhenAny(capture, Task.Delay(budget)) == capture) return await capture;
        Log.Info($"clipboard snapshot took over {budget.TotalMilliseconds:F0} ms; the clipboard won't be restored after this paste");
        return null; // abandoned: it stops at the next format, and the transcript is never handed to it unarmed
    }

    private static ClipboardSnapshot? Capture(DateTime deadline)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                var source = Clipboard.GetDataObject();
                if (source is null) return null;

                var copy = new DataObject();
                var copied = false;
                foreach (var format in Formats)
                {
                    if (DateTime.UtcNow > deadline) return null; // too slow: let go of the clipboard so the paste can have it
                    if (!source.GetDataPresent(format, autoConvert: false)) continue;
                    try
                    {
                        if (source.GetData(format, autoConvert: false) is { } value)
                        {
                            // An image read here belongs to this thread, which ends; frozen, the UI thread can put it back.
                            if (value is System.Windows.Freezable { CanFreeze: true } freezable) freezable.Freeze();
                            copy.SetData(format, value, autoConvert: false);
                            copied = true;
                        }
                    }
                    catch (Exception)
                    {
                        // Unreadable format: skip it.
                    }
                }
                foreach (var marker in Markers)
                {
                    try
                    {
                        if (source.GetDataPresent(marker, autoConvert: false) && source.GetData(marker, autoConvert: false) is { } value)
                            copy.SetData(marker, value, autoConvert: false);
                    }
                    catch (Exception)
                    {
                        // A marker that can't be read is left off.
                    }
                }
                return copied ? new ClipboardSnapshot(copy) : null;
            }
            catch (ExternalException)
            {
                Thread.Sleep(25);
            }
        }
        return null;
    }
}

/// <summary>Whether, and by whom, a transcript offered by <see cref="PasteClipboard"/> was read.</summary>
/// <param name="Read">An app asked for the text: the paste happened.</param>
/// <param name="ReaderProcessId">The process that asked, when Windows says (0 otherwise).</param>
/// <param name="Replaced">Something else was copied before anyone pasted.</param>
internal readonly record struct PasteReceipt(bool Read, int ReaderProcessId, bool Replaced)
{
    public static readonly PasteReceipt None = new(false, 0, false);
}

/// <summary>
/// Puts a transcript on the clipboard with delayed rendering: Windows asks Dhun for the text only when an app pastes it.
/// So Dhun knows the paste happened (and which app read it), puts the user's clipboard back right after instead of after a
/// guess (a fixed 400 ms let a slow app or a remote desktop paste the user's old clipboard instead), and leaves the text
/// on the clipboard when nothing read it, as in an admin window or an app where Ctrl+V isn't paste.
/// Lives on the UI thread, whose message loop answers the render requests.
/// </summary>
internal sealed class PasteClipboard : IDisposable
{
    private const uint CfUnicodeText = 13;
    private const int WmRenderFormat = 0x0305;
    private const int WmRenderAllFormats = 0x0306;
    private const int WmDestroyClipboard = 0x0307;
    private const uint GmemMoveable = 0x0002;
    private static readonly IntPtr MessageOnly = new(-3);

    private readonly HwndSource _window;
    private string? _text;
    private TaskCompletionSource<PasteReceipt>? _read;
    private bool _armed; // a read now is the paste; before Ctrl+V it can only be a clipboard monitor
    private Func<int, bool>? _reader; // while Ctrl+V is out: the processes whose read is the paste (null: anyone's)

    public PasteClipboard()
    {
        _window = new HwndSource(new HwndSourceParameters("Dhun clipboard") { ParentWindow = MessageOnly, WindowStyle = 0 });
        _window.AddHook(WndProc);
    }

    /// <summary>True while the clipboard still holds the last transcript Dhun offered (nobody has copied anything since).</summary>
    public bool HoldsTranscript => _text is not null && GetClipboardOwner() == _window.Handle;

    /// <summary>Counts offers, so a restore scheduled for one never lands on the next.</summary>
    public int Offer { get; private set; }

    /// <summary>True while the clipboard still holds that very offer.</summary>
    public bool Holds(int offer) => offer == Offer && HoldsTranscript;

    /// <summary>
    /// Offer <paramref name="text"/> for pasting. <paramref name="read"/> completes when an app reads it or something else is
    /// copied. False when another app keeps the clipboard open.
    /// </summary>
    /// <param name="privateFromMonitors">
    /// Ask clipboard monitors to skip it. Off for remote desktops, which are clipboard monitors themselves and might not
    /// carry it to the remote side.
    /// </param>
    /// <param name="armed">
    /// Hand the text to whoever asks first. Dhun's own paste offers unarmed and calls <see cref="Arm"/> as it sends Ctrl+V:
    /// clipboard monitors read the moment anything is copied, some ignoring the privacy markers,
    /// and a read that early would both hand them the transcript and pass for the paste. Unarmed, they get nothing.
    /// </param>
    public bool TryOffer(string text, bool privateFromMonitors, out Task<PasteReceipt> read, bool armed = true)
    {
        read = Task.FromResult(PasteReceipt.None);
        var opened = false;
        var start = DateTime.UtcNow;
        while (true)
        {
            opened = OpenClipboard(_window.Handle);
            if (opened) break;
            // Dhun's own snapshot of the user's clipboard may still be reading a slow format: worth waiting for, briefly.
            var waited = DateTime.UtcNow - start;
            if (waited > (HeldByDhun() ? TimeSpan.FromSeconds(2) : TimeSpan.FromMilliseconds(150))) break;
            Thread.Sleep(15);
        }
        if (!opened) return false;

        try
        {
            if (!EmptyClipboard()) return false; // Dhun owns the clipboard from here; the previous owner gets WM_DESTROYCLIPBOARD
            _read?.TrySetResult(new PasteReceipt(false, 0, Replaced: true));
            _text = text;
            _armed = armed;
            _reader = null;
            Offer++;
            _read = new TaskCompletionSource<PasteReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
            SetClipboardData(CfUnicodeText, IntPtr.Zero); // delayed: rendered when someone pastes
            if (privateFromMonitors) SetMarker(ClipboardTools.ExcludeFromMonitors, 0);
            SetMarker(ClipboardTools.HistoryFlag, 0);
            SetMarker(ClipboardTools.CloudFlag, 0);
            SetMarker(ClipboardTools.ViewerIgnore, 0);
            read = _read.Task;
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>The text is the user's to paste anywhere: whoever reads it next gets it.</summary>
    public void Arm()
    {
        _armed = true;
        _reader = null;
    }

    /// <summary>
    /// Ctrl+V is going out: the first read by a process <paramref name="isTarget"/> accepts is the paste. Others get nothing
    /// and the text stays unrendered for the target: a clipboard monitor was seen reading 8 of 10 pastes 11 to 35 ms after
    /// Ctrl+V, ahead of the app, so its read passed for the paste and Dhun put the user's clipboard back before a slow app had read.
    /// A reader Windows can't name is taken to be the app.
    /// </summary>
    public void ArmFor(Func<int, bool> isTarget)
    {
        _armed = true;
        _reader = isTarget;
    }

    public void Dispose() => _window.Dispose(); // Windows sends WM_RENDERALLFORMATS first, so an unread transcript outlives Dhun

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WmRenderFormat when (uint)wParam.ToInt64() == CfUnicodeText && _text is { } text:
                // The app that is pasting has the clipboard open: answer without opening it.
                var reader = GetOpenClipboardWindow();
                var readerProcess = 0;
                if (reader != IntPtr.Zero && NativeMethods.GetWindowThreadProcessId(reader, out var processId) != 0) readerProcess = (int)processId;
                handled = true;
                if (!_armed)
                {
                    // Left unrendered, the text stays delayed: the real paste asks again, and this reader got nothing.
                    Log.Info($"a clipboard reader asked before the paste and got nothing{(readerProcess is 0 ? "" : $" ({ProcessName(readerProcess)})")}");
                    break;
                }
                if (_reader is { } isTarget && readerProcess != 0 && !isTarget(readerProcess))
                {
                    Log.Info($"a clipboard reader that isn't the app asked during the paste and got nothing ({ProcessName(readerProcess)})");
                    break;
                }
                if (SetClipboardData(CfUnicodeText, Global(text)) == IntPtr.Zero) Log.Error("Could not render the transcript", new Win32Exception());
                _read?.TrySetResult(new PasteReceipt(true, readerProcess, false));
                break;

            case WmRenderAllFormats:
                // Dhun is closing while it still owns the clipboard: leave the text behind for a later Ctrl+V.
                if (_text is { } last && OpenClipboard(hwnd))
                {
                    try
                    {
                        if (GetClipboardOwner() == hwnd) SetClipboardData(CfUnicodeText, Global(last));
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                handled = true;
                break;

            case WmDestroyClipboard:
                _text = null; // something else was copied
                _read?.TrySetResult(new PasteReceipt(false, 0, Replaced: true));
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    private static bool HeldByDhun()
    {
        var holder = GetOpenClipboardWindow();
        return holder != IntPtr.Zero && NativeMethods.GetWindowThreadProcessId(holder, out var processId) != 0 && processId == Environment.ProcessId;
    }

    private static string ProcessName(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    private static void SetMarker(string format, int value)
    {
        var id = RegisterClipboardFormat(format);
        if (id == 0) return;
        var memory = GlobalAlloc(GmemMoveable, (UIntPtr)4);
        if (memory == IntPtr.Zero) return;
        var pointer = GlobalLock(memory);
        Marshal.WriteInt32(pointer, value);
        GlobalUnlock(memory);
        if (SetClipboardData(id, memory) == IntPtr.Zero) GlobalFree(memory);
    }

    // The system owns the memory once SetClipboardData succeeds.
    private static IntPtr Global(string text)
    {
        var bytes = (text.Length + 1) * 2;
        var memory = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
        if (memory == IntPtr.Zero) return IntPtr.Zero;
        var pointer = GlobalLock(memory);
        Marshal.Copy(text.ToCharArray(), 0, pointer, text.Length);
        Marshal.WriteInt16(pointer, text.Length * 2, 0);
        GlobalUnlock(memory);
        return memory;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern IntPtr GetOpenClipboardWindow();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string format);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr memory);
}
