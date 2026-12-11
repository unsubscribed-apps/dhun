using System.Runtime.InteropServices;

namespace VoxType.App.Platform;

internal static class KeyboardInput
{
    /// <summary>Marks the keys VoxType sends itself, so <see cref="KeyboardHook"/> can skip them.</summary>
    public static readonly IntPtr OwnInputTag = new(0x56545950); // "VTYP"

    private const ushort VkBack = 0x08;
    private const ushort VkShift = 0x10;
    private const ushort VkControl = 0x11;
    private const ushort VkLeft = 0x25;
    private const ushort VkRight = 0x27;
    private const ushort VkV = 0x56;
    private static readonly int[] Modifiers = [0x10 /* Shift */, 0x11 /* Ctrl */, 0x12 /* Alt */, 0x5B /* Left Win */, 0x5C /* Right Win */];

    /// <summary>False when Windows refused some of the keys (another app's input has priority).</summary>
    public static bool SendCtrlV() =>
        Send([Key(VkControl, up: false), Key(VkV, up: false), Key(VkV, up: true), Key(VkControl, up: true)]);

    /// <summary>Shift+Left, <paramref name="characters"/> times: selects the text just before the cursor.</summary>
    public static bool SendSelectBackward(int characters)
    {
        var inputs = new List<NativeMethods.INPUT> { Key(VkShift, up: false) };
        for (var i = 0; i < characters; i++)
        {
            inputs.Add(Key(VkLeft, up: false, extended: true));
            inputs.Add(Key(VkLeft, up: true, extended: true));
        }
        inputs.Add(Key(VkShift, up: true));
        return Send([.. inputs]);
    }

    /// <summary>Right arrow: drops a selection and leaves the cursor where it was.</summary>
    public static bool SendCollapseRight() => Send([Key(VkRight, up: false, extended: true), Key(VkRight, up: true, extended: true)]);

    public static bool SendBackspace() => Send([Key(VkBack, up: false), Key(VkBack, up: true)]);

    /// <summary>
    /// A press of an unassigned key while Alt is held: the app then sees Alt+something, not a lone Alt, and doesn't open its
    /// menu bar when Alt comes up (which would swallow a paste). AutoHotkey's menu mask does the same with this key.
    /// </summary>
    public static bool SendMenuMask() => Send([Key(VkUnassigned, up: false), Key(VkUnassigned, up: true)]);

    private const ushort VkUnassigned = 0xE8;

    /// <summary>Left Alt is held (and Right Alt, when <paramref name="rightAltCounts"/>), as Windows sees the keyboard now.</summary>
    public static bool AltHeld(bool rightAltCounts) => IsDown(0xA4) || rightAltCounts && IsDown(0xA5);

    /// <summary>
    /// Wait until no modifier is held: Shift or Alt would turn Ctrl+V into another shortcut, and a held Ctrl turns Shift+Left
    /// into whole-word selection. False when they are still down after <paramref name="timeout"/>; send nothing then.
    /// </summary>
    /// <param name="ignoreCtrl">True while a held Ctrl doesn't count (it's the dictation key, and Ctrl+V stays Ctrl+V).</param>
    public static async Task<bool> WaitForModifiersReleasedAsync(TimeSpan timeout, Func<bool>? ignoreCtrl = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (Modifiers.Any(key => IsDown(key) && !(key == VkControl && ignoreCtrl?.Invoke() == true)))
        {
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(15);
        }
        return true;
    }

    public static bool AnyModifierDown() => Modifiers.Any(IsDown);

    private static bool Send(NativeMethods.INPUT[] inputs) =>
        NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>()) == inputs.Length;

    private static bool IsDown(int virtualKey) => (NativeMethods.GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    // Scan codes too: remote desktops and virtual machines forward scan codes, not virtual keys.
    private static NativeMethods.INPUT Key(ushort virtualKey, bool up, bool extended = false) => new()
    {
        type = NativeMethods.INPUT_KEYBOARD,
        U = new NativeMethods.InputUnion
        {
            ki = new NativeMethods.KEYBDINPUT
            {
                wVk = virtualKey,
                wScan = (ushort)NativeMethods.MapVirtualKey(virtualKey, 0),
                dwFlags = (up ? NativeMethods.KEYEVENTF_KEYUP : 0) | (extended ? NativeMethods.KEYEVENTF_EXTENDEDKEY : 0),
                dwExtraInfo = OwnInputTag,
            },
        },
    };
}
