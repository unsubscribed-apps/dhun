using System.ComponentModel;
using System.Runtime.InteropServices;

namespace VoxType.App.Platform;

internal readonly record struct KeyEvent(int VirtualKey, int ScanCode, bool IsDown, bool Injected);

/// <summary>
/// System-wide low-level keyboard hook on a thread of its own, so a busy UI thread can never stall it:
/// Windows silently removes hooks that stall. The handler runs on that thread and must return quickly.
/// Return true from the handler to swallow the key. VoxType's own Ctrl+V is skipped; keys injected by
/// other software, such as key remappers, count like real ones.
/// When asked, it also watches mouse clicks and the wheel (never moves), which with Right Ctrl held are shortcuts
/// (Ctrl+click, Ctrl+scroll), not the start of a dictation.
/// </summary>
internal sealed class KeyboardHook : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;
    private const int WmMouseWheel = 0x020A;
    private const int WmXButtonDown = 0x020B;
    private const int WmMouseHWheel = 0x020E;

    private readonly NativeMethods.LowLevelKeyboardProc _callback; // fields, so the GC keeps the delegates alive
    private readonly NativeMethods.LowLevelKeyboardProc _mouseCallback;
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _handle;
    private IntPtr _mouseHandle;

    public KeyboardHook()
    {
        _callback = Callback;
        _mouseCallback = MouseCallback;
    }

    public Func<KeyEvent, bool>? Handler { get; set; }

    /// <summary>A mouse button went down or the wheel turned. Runs on the hook thread; never swallows anything.</summary>
    public Action? MouseHandler { get; set; }

    /// <summary>Watch the mouse too. Takes effect at the next <see cref="Install"/> or <see cref="Reinstall"/>.</summary>
    public bool WatchMouse { get; set; }

    public void Install()
    {
        if (_thread is not null) return;
        using var installed = new ManualResetEventSlim();
        Exception? failure = null;
        var watchMouse = WatchMouse;
        _thread = new Thread(() =>
        {
            _threadId = NativeMethods.GetCurrentThreadId();
            _handle = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _callback, NativeMethods.GetModuleHandle(null), 0);
            if (_handle == IntPtr.Zero) failure = new Win32Exception(Marshal.GetLastWin32Error());
            else if (watchMouse)
            {
                _mouseHandle = NativeMethods.SetWindowsHookEx(WhMouseLl, _mouseCallback, NativeMethods.GetModuleHandle(null), 0);
                if (_mouseHandle == IntPtr.Zero) Log.Error("Mouse hook not installed", new Win32Exception(Marshal.GetLastWin32Error()));
            }
            installed.Set();
            if (failure is not null) return;

            // Windows calls the hooks through this thread's message loop.
            while (NativeMethods.GetMessage(out _, IntPtr.Zero, 0, 0) > 0)
            {
            }
            if (_mouseHandle != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_mouseHandle);
            NativeMethods.UnhookWindowsHookEx(_handle);
            _handle = IntPtr.Zero;
            _mouseHandle = IntPtr.Zero;
        })
        {
            IsBackground = true,
            Name = "VoxType keyboard hook",
            Priority = ThreadPriority.Highest,
        };
        _thread.Start();
        installed.Wait();
        if (failure is null) return;
        _thread = null;
        throw failure;
    }

    public void Dispose()
    {
        if (_thread is null) return;
        NativeMethods.PostThreadMessage(_threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(TimeSpan.FromSeconds(1));
        _thread = null;
    }

    /// <summary>
    /// Install the hook afresh. Windows silently removes a low-level hook that once answers too slowly (as can happen while
    /// a PC wakes and pages memory back in), and nothing reports it, so Dhun reinstalls after resume and unlock.
    /// </summary>
    public void Reinstall()
    {
        Dispose();
        Install();
    }

    private IntPtr Callback(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && Handler is { } handler)
        {
            var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(data);
            var msg = (int)message;
            var isDown = msg is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN;
            var isUp = msg is NativeMethods.WM_KEYUP or NativeMethods.WM_SYSKEYUP;
            if (info.dwExtraInfo != KeyboardInput.OwnInputTag && (isDown || isUp))
            {
                try
                {
                    var injected = (info.flags & NativeMethods.LLKHF_INJECTED) != 0;
                    if (handler(new KeyEvent((int)info.vkCode, (int)info.scanCode, isDown, injected))) return (IntPtr)1;
                }
                catch (Exception ex)
                {
                    Log.Error("Keyboard handler failed", ex);
                }
            }
        }
        return NativeMethods.CallNextHookEx(_handle, code, message, data);
    }

    // Called for every mouse move too, so anything but a click or a turn of the wheel returns at once.
    private IntPtr MouseCallback(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && (int)message is WmLButtonDown or WmRButtonDown or WmMButtonDown or WmXButtonDown or WmMouseWheel or WmMouseHWheel
            && MouseHandler is { } handler)
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                Log.Error("Mouse handler failed", ex);
            }
        }
        return NativeMethods.CallNextHookEx(_mouseHandle, code, message, data);
    }
}
