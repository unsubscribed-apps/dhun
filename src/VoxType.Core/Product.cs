namespace VoxType.Core;

/// <summary>
/// The product's name: windows, the tray, data folders and the startup entry all use it.
/// VoxType is the codebase's codename; the namespaces keep it.
/// </summary>
public static class Product
{
    public const string Name = "Dhun";

    /// <summary>
    /// The name until 2026-11-11. Its data folders are moved over on the first start under the new name
    /// (<see cref="Storage.DataMigration"/>), and its startup entry and running copy are looked for.
    /// </summary>
    public const string FormerName = "Myna";

    /// <summary>The name before Myna (the codename). Settings saved under it are carried over on first start.</summary>
    public const string LegacyName = "VoxType";

    /// <summary>
    /// A separate profile named by DHUN_PROFILE (letters, digits and dashes): its own settings, logs and single-instance lock,
    /// so an end-to-end test runs beside the user's own copy without touching it. Null for the normal profile.
    /// </summary>
    public static string? Profile { get; } = Clean(Environment.GetEnvironmentVariable("DHUN_PROFILE"));

    /// <summary>The folder name under AppData: Dhun, or Dhun-profile.</summary>
    public static string DataFolder { get; } = Profile is { } profile ? $"{Name}-{profile}" : Name;

    /// <summary>
    /// Where settings and usage live: %APPDATA% on Windows, which roams with the account. On a Mac, Application Support,
    /// like everything else (.NET would otherwise pick ~/.config there).
    /// </summary>
    public static string RoamingRoot { get; } = OperatingSystem.IsMacOS()
        ? MacAppSupport
        : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>Where logs, metrics, history and models live: %LOCALAPPDATA% on Windows, Application Support on a Mac.</summary>
    public static string LocalRoot { get; } = OperatingSystem.IsMacOS()
        ? MacAppSupport
        : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>
    /// True while a copy under the former name is running (its single-instance lock exists): both would answer the dictation
    /// key, and its open files would stop the move. <paramref name="lockPrefix"/> is <c>Local\</c> on Windows, empty on a Mac.
    /// </summary>
    public static bool FormerCopyRunning(string lockPrefix)
    {
        try
        {
            if (!Mutex.TryOpenExisting($"{lockPrefix}{FormerName}.SingleInstance", out var mutex)) return false;
            mutex.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // it exists, held by a copy running with other rights
        }
    }

    private static string MacAppSupport => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support");

    private static string? Clean(string? profile) =>
        string.IsNullOrWhiteSpace(profile) || !profile.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? null : profile.Trim();
}
