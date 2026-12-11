using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace VoxType.Mac.Platform;

/// <summary>
/// The Objective-C runtime and the few C frameworks Dhun calls on a Mac. Every selector used is listed in Apple's AppKit,
/// Foundation, CoreGraphics or ApplicationServices docs; messages are sent with the exact argument types they declare.
/// </summary>
internal static partial class ObjC
{
    private const string Lib = "/usr/lib/libobjc.A.dylib";
    private static readonly ConcurrentDictionary<string, IntPtr> Selectors = new();
    private static readonly ConcurrentDictionary<string, IntPtr> Classes = new();

    // NSPasteboard, NSWorkspace and NSSound live in AppKit, NSString and NSData in Foundation, which AppKit loads. The app
    // has them through Avalonia; --self-test runs without it, and objc_getClass finds nothing in a framework not loaded.
    static ObjC()
    {
        if (OperatingSystem.IsMacOS()) NativeLibrary.TryLoad("/System/Library/Frameworks/AppKit.framework/AppKit", out _);
    }

    public static IntPtr Class(string name) => Classes.GetOrAdd(name, objc_getClass);

    public static IntPtr Sel(string name) => Selectors.GetOrAdd(name, sel_registerName);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr objc_getClass(string name);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr sel_registerName(string name);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    public static partial IntPtr Send(IntPtr receiver, IntPtr selector);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    public static partial IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr argument);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    public static partial IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr first, IntPtr second);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    public static partial IntPtr SendCount(IntPtr receiver, IntPtr selector, IntPtr pointer, nuint count);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    public static partial IntPtr SendIndex(IntPtr receiver, IntPtr selector, nuint index);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    public static partial nint SendNInt(IntPtr receiver, IntPtr selector);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    public static partial nuint SendNUInt(IntPtr receiver, IntPtr selector);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    public static partial int SendInt(IntPtr receiver, IntPtr selector);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool SendBool(IntPtr receiver, IntPtr selector);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool SendBool(IntPtr receiver, IntPtr selector, IntPtr argument);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool SendBool(IntPtr receiver, IntPtr selector, IntPtr first, IntPtr second);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    public static partial void SendVoid(IntPtr receiver, IntPtr selector, nint argument);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    public static partial void SendVoid(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.U1)] bool argument);

    [LibraryImport(Lib, EntryPoint = "objc_msgSend")]
    public static partial void SendVoid(IntPtr receiver, IntPtr selector, nuint argument);

    [LibraryImport(Lib)]
    public static partial IntPtr objc_autoreleasePoolPush();

    [LibraryImport(Lib)]
    public static partial void objc_autoreleasePoolPop(IntPtr pool);

    /// <summary>Objects made inside are released when it's disposed: wrap every batch of AppKit calls in one.</summary>
    public readonly struct Pool : IDisposable
    {
        private readonly IntPtr _pool;

        private Pool(IntPtr pool) => _pool = pool;

        public static Pool Open() => new(objc_autoreleasePoolPush());

        public void Dispose() => objc_autoreleasePoolPop(_pool);
    }

    /// <summary>An autoreleased NSString.</summary>
    public static IntPtr String(string value)
    {
        var utf8 = Marshal.StringToCoTaskMemUTF8(value);
        try
        {
            return Send(Class("NSString"), Sel("stringWithUTF8String:"), utf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    public static string? ToManaged(IntPtr nsString) =>
        nsString == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Send(nsString, Sel("UTF8String")));

    /// <summary>An autoreleased NSData with a copy of <paramref name="bytes"/>.</summary>
    public static unsafe IntPtr Data(byte[] bytes)
    {
        fixed (byte* pointer = bytes)
            return SendCount(Class("NSData"), Sel("dataWithBytes:length:"), (IntPtr)pointer, (nuint)bytes.Length);
    }

    public static byte[] ToBytes(IntPtr nsData)
    {
        var length = (int)SendNUInt(nsData, Sel("length"));
        var bytes = new byte[length];
        if (length > 0) Marshal.Copy(Send(nsData, Sel("bytes")), bytes, 0, length);
        return bytes;
    }

    /// <summary>The objects in an NSArray.</summary>
    public static IEnumerable<IntPtr> Items(IntPtr nsArray)
    {
        if (nsArray == IntPtr.Zero) yield break;
        var count = SendNUInt(nsArray, Sel("count"));
        for (nuint i = 0; i < count; i++) yield return SendIndex(nsArray, Sel("objectAtIndex:"), i);
    }

    /// <summary>An autoreleased NSArray of <paramref name="objects"/>.</summary>
    public static unsafe IntPtr Array(IntPtr[] objects)
    {
        fixed (IntPtr* pointer = objects)
            return SendCount(Class("NSArray"), Sel("arrayWithObjects:count:"), (IntPtr)pointer, (nuint)objects.Length);
    }
}

/// <summary>CoreGraphics, CoreFoundation and Accessibility calls: posting keys and reading which modifiers are down.</summary>
internal static partial class Quartz
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

    public const int CombinedSessionState = 0; // kCGEventSourceStateCombinedSessionState
    public const int HidSystemState = 1; // kCGEventSourceStateHIDSystemState
    public const uint HidEventTap = 0; // kCGHIDEventTap
    public const ushort KeyV = 9; // kVK_ANSI_V
    public const ulong CommandFlag = 1UL << 20; // kCGEventFlagMaskCommand

    // Shift, Control, Option and Command (kCGEventFlagMaskShift ... MaskCommand).
    public const ulong ModifierFlags = (1UL << 17) | (1UL << 18) | (1UL << 19) | (1UL << 20);

    [LibraryImport(CoreGraphics)]
    public static partial IntPtr CGEventSourceCreate(int stateId);

    [LibraryImport(CoreGraphics)]
    public static partial IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort virtualKey, [MarshalAs(UnmanagedType.U1)] bool keyDown);

    [LibraryImport(CoreGraphics)]
    public static partial void CGEventSetFlags(IntPtr cgEvent, ulong flags);

    [LibraryImport(CoreGraphics)]
    public static partial void CGEventPost(uint tap, IntPtr cgEvent);

    [LibraryImport(CoreGraphics)]
    public static partial ulong CGEventSourceFlagsState(int stateId);

    [LibraryImport(CoreFoundation)]
    public static partial void CFRelease(IntPtr cf);

    /// <summary>Whether macOS lets Dhun watch and send keys (System Settings > Privacy &amp; Security > Accessibility).</summary>
    [LibraryImport(ApplicationServices)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool AXIsProcessTrusted();

    /// <summary>Shift, Control, Option or Command is physically down right now.</summary>
    public static bool ModifiersHeld => (CGEventSourceFlagsState(HidSystemState) & ModifierFlags) != 0;
}
