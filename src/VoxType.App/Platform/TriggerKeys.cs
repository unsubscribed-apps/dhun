using VoxType.Core.Settings;

namespace VoxType.App.Platform;

internal static class TriggerKeys
{
    public static int VirtualKey(TriggerKey key) => key switch
    {
        TriggerKey.RightAlt => 0xA5, // VK_RMENU
        TriggerKey.CapsLock => 0x14, // VK_CAPITAL
        _ => 0xA3, // VK_RCONTROL
    };

    /// <summary>
    /// Right Alt would open app menus and Caps Lock would toggle caps, so VoxType keeps those keys to itself.
    /// Right Ctrl passes through, so Ctrl shortcuts keep working.
    /// </summary>
    public static bool Swallow(TriggerKey key) => key is TriggerKey.RightAlt or TriggerKey.CapsLock;

    public static string DisplayName(TriggerKey key) => key switch
    {
        TriggerKey.RightAlt => "Right Alt",
        TriggerKey.CapsLock => "Caps Lock",
        _ => "Right Ctrl",
    };
}
