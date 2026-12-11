using Microsoft.Win32;
using VoxType.Core;

namespace VoxType.App.Platform;

/// <summary>Start with Windows via the per-user Run key (no admin rights needed).</summary>
internal static class StartupRegistration
{
    /// <summary>Passed when Windows starts the app at sign-in, so it starts quietly.</summary>
    public const string BackgroundArgument = "--background";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>
    /// Uninstalling: remove the startup entry only if it starts this copy. Another Dhun on the same account (a second
    /// install, a portable copy) keeps its own.
    /// </summary>
    public static void RemoveIfThisCopy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key?.GetValue(Product.Name) is string command && Environment.ProcessPath is { } exe
                && command.Contains(exe, StringComparison.OrdinalIgnoreCase))
                key.DeleteValue(Product.Name, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.Error("Could not remove the startup entry", ex);
        }
    }

    /// <summary>
    /// Removes the startup entries of the former names (Myna, and VoxType before it): they start the old copy, which would
    /// answer the dictation key beside this one. An entry that starts this very copy is left alone.
    /// </summary>
    public static void RemoveFormerEntries()
    {
        if (Product.Profile is not null) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null) return;
            foreach (var name in new[] { Product.FormerName, Product.LegacyName })
            {
                if (key.GetValue(name) is not string command) continue;
                if (Environment.ProcessPath is { } exe && command.Contains(exe, StringComparison.OrdinalIgnoreCase)) continue;
                key.DeleteValue(name, throwOnMissingValue: false);
                Log.Info($"removed the {name} startup entry");
            }
        }
        catch (Exception ex)
        {
            Log.Error("Could not remove the former startup entries", ex);
        }
    }

    public static void Apply(bool enabled)
    {
        if (Product.Profile is not null) return; // a test profile never starts with Windows
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (enabled && Environment.ProcessPath is { } exe) key.SetValue(Product.Name, $"\"{exe}\" {BackgroundArgument}");
            else key.DeleteValue(Product.Name, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.Error("Could not update the startup entry", ex);
        }
    }
}
