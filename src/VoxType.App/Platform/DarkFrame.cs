using System.Windows.Interop;
using System.Windows.Media;

namespace VoxType.App.Platform;

/// <summary>Windows 11 frame styling through DWM. Older Windows ignores attributes it doesn't know.</summary>
internal static class DarkFrame
{
    /// <summary>Windows 11 22H2 and later draw Mica behind a window that asks for it.</summary>
    public static bool SupportsMica { get; } = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);

    /// <summary>Rounded corners, a dark or light shadow and border, and a border in the given color.</summary>
    public static void Apply(IntPtr window, bool dark, Color border)
    {
        Set(window, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, dark ? 1 : 0); // also tints Mica light or dark
        Set(window, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, NativeMethods.DWMWCP_ROUND);
        Set(window, NativeMethods.DWMWA_BORDER_COLOR, ColorRef(border));
    }

    /// <summary>
    /// Mica, the wallpaper-tinted material, behind the window's transparent parts. The window must extend its frame
    /// over those parts (WindowChrome.GlassFrameThickness) and paint them transparent.
    /// </summary>
    public static void UseMica(IntPtr window)
    {
        if (HwndSource.FromHwnd(window) is { CompositionTarget: { } target }) target.BackgroundColor = Colors.Transparent;
        Set(window, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, NativeMethods.DWMSBT_MAINWINDOW);
    }

    /// <summary>Rounded corners and a quiet border for popups such as the tray menu.</summary>
    public static void RoundPopup(IntPtr window, Color border)
    {
        Set(window, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, NativeMethods.DWMWCP_ROUND);
        Set(window, NativeMethods.DWMWA_BORDER_COLOR, ColorRef(border));
    }

    private static void Set(IntPtr window, int attribute, int value) =>
        NativeMethods.DwmSetWindowAttribute(window, attribute, ref value, sizeof(int));

    private static int ColorRef(Color color) => color.R | color.G << 8 | color.B << 16;
}
