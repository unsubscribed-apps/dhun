using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VoxType.Core.Storage;

namespace VoxType.Core.History;

/// <param name="Time">When the text was pasted.</param>
/// <param name="Text">The pasted text.</param>
/// <param name="App">The app it went into (process name).</param>
/// <param name="Engine">Live or Economy.</param>
/// <param name="Seconds">How long the speaker talked.</param>
public sealed record HistoryEntry(DateTimeOffset Time, string Text, string App, string Engine, double Seconds);

/// <summary>
/// The last dictations, kept only when the user turns history on. The file is encrypted for the current Windows user,
/// like the API key, holds at most <see cref="Capacity"/> entries, and lives in the local (not roaming) profile so it
/// never follows the user to other PCs.
/// </summary>
public sealed class HistoryStore(string? path = null)
{
    public const int Capacity = 50;

    // Part of the encryption: changing it makes saved history unreadable.
    private static readonly byte[] Entropy = "VoxType/history/v1"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string DefaultPath { get; } = Path.Combine(Product.LocalRoot, Product.DataFolder, "history.dat");

    /// <summary>Where history was kept before 2026-10-17, in the roaming profile.</summary>
    public static string LegacyPath { get; } = Path.Combine(Product.RoamingRoot, Product.DataFolder, "history.dat");

    public string FilePath { get; } = path ?? DefaultPath;

    private readonly bool _isDefault = path is null;

    /// <summary>Newest first. Empty when there is no history or it can't be read.</summary>
    public IReadOnlyList<HistoryEntry> Load() => TryLoad(out var entries) ? entries : [];

    public IReadOnlyList<HistoryEntry> Add(HistoryEntry entry)
    {
        // An unreadable file is set aside rather than overwritten, so the next entry never wipes the rest.
        if (!TryLoad(out var entries)) SafeFile.Quarantine(FilePath);
        var updated = entries.Prepend(entry).Take(Capacity).ToList();
        Save(updated);
        return updated;
    }

    /// <summary>Delete the history and every copy of it. Throws when a file can't be deleted, so the UI never claims it's gone.</summary>
    public void Clear()
    {
        SafeFile.DeleteWithBackups(FilePath);
        if (_isDefault) SafeFile.DeleteWithBackups(LegacyPath);
    }

    private bool TryLoad(out IReadOnlyList<HistoryEntry> entries)
    {
        entries = [];
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            var bytes = SafeFile.Read(FilePath);
            if (bytes is null) return true;
            var json = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser);
            entries = JsonSerializer.Deserialize<List<HistoryEntry>>(json, Json) ?? [];
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void Save(List<HistoryEntry> entries)
    {
        if (!OperatingSystem.IsWindows()) return;
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entries, Json)), Entropy, DataProtectionScope.CurrentUser);
        SafeFile.Write(FilePath, bytes);
    }
}
