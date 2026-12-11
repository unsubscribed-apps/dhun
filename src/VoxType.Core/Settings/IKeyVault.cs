namespace VoxType.Core.Settings;

/// <summary>
/// Keeps the API key where DPAPI doesn't exist (the Mac's Keychain). settings.json stores what <see cref="Save"/> returns,
/// never the key itself.
/// </summary>
public interface IKeyVault
{
    /// <summary>Keep the key, replacing any kept before; returns the reference to store in its place.</summary>
    string Save(string apiKey);

    /// <summary>The key a reference from <see cref="Save"/> points to, or null when it's gone or can't be read.</summary>
    string? Read(string saved);

    void Delete();
}
