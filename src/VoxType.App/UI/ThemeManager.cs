using System.Windows;
using Microsoft.Win32;
using VoxType.Core.Settings;

namespace VoxType.App.UI;

/// <summary>Light or dark palette. Follows the Windows app theme unless Settings picks one.</summary>
internal static class ThemeManager
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private static ThemePreference _preference;
    private static bool _initialized;

    public static event Action? Changed;

    public static bool IsDark { get; private set; } = true;

    /// <summary>The taskbar has its own theme setting, separate from apps.</summary>
    public static bool TaskbarIsDark => ReadLightFlag("SystemUsesLightTheme") is not 1;

    public static void Initialize(ThemePreference preference)
    {
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle)
                Application.Current?.Dispatcher.BeginInvoke(() => Apply(_preference, force: true));
        };
        Apply(preference, force: true);
        _initialized = true;
    }

    public static void Apply(ThemePreference preference, bool force = false)
    {
        _preference = preference;
        var dark = preference switch
        {
            ThemePreference.Light => false,
            ThemePreference.Dark => true,
            _ => ReadLightFlag("AppsUseLightTheme") is not 1,
        };
        if (_initialized && !force && dark == IsDark) return;

        IsDark = dark;
        // The palette is always the first merged dictionary (see App.xaml).
        Application.Current.Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/UI/Themes/{(dark ? "Dark" : "Light")}.xaml"),
        };
        Changed?.Invoke();
    }

    private static int? ReadLightFlag(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
        return key?.GetValue(name) as int?;
    }
}
