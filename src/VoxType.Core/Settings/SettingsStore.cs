using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VoxType.Core.Storage;

namespace VoxType.Core.Settings;

/// <summary>Reads and writes %APPDATA%\Dhun\settings.json. The API key inside is encrypted for the current Windows user.</summary>
public sealed class SettingsStore(string? path = null)
{
    // Part of the encryption, so it keeps the codename: changing it would make saved keys unreadable.
    private static readonly byte[] Entropy = "VoxType/api-key/v1"u8.ToArray();

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new TolerantEnumConverter() },
    };

    public static string DefaultPath { get; } = PathFor(Product.DataFolder);

    /// <summary>Where settings lived under the old product name.</summary>
    public static string LegacyPath { get; } = PathFor(Product.LegacyName);

    public string FilePath { get; } = path ?? DefaultPath;

    /// <summary>What went wrong reading the settings, in plain words for the user; null when they loaded fine.</summary>
    public string? LoadProblem { get; private set; }

    // The file was there but couldn't be opened (a redirected folder not ready at sign-in, a lock): the first save copies
    // it aside before writing, so defaults never replace settings that were only out of reach.
    private bool _unread;

    /// <summary>Copy settings from an earlier location. Does nothing once settings exist here.</summary>
    public bool ImportFrom(string legacyPath)
    {
        if (File.Exists(FilePath) || !File.Exists(legacyPath)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.Copy(legacyPath, FilePath);
        return true;
    }

    /// <summary>
    /// The saved settings. A file that can't be read is moved aside (never overwritten) and the backup from the last good
    /// save is used instead; only with neither do the defaults load, and <see cref="LoadProblem"/> says so.
    /// </summary>
    public AppSettings Load()
    {
        LoadProblem = null;
        byte[]? bytes;
        try
        {
            bytes = SafeFile.Read(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LoadProblem = $"Dhun couldn't open its settings ({ex.Message}). It started with the defaults.";
            _unread = true;
            return new AppSettings();
        }
        if (bytes is null) return new AppSettings();

        if (Parse(bytes) is { } settings) return Migrate(settings);

        var aside = SafeFile.Quarantine(FilePath);
        if (SafeFile.ReadBackup(FilePath) is { } backup && Parse(backup) is { } previous)
        {
            LoadProblem = $"Dhun's settings file was damaged, so it used the copy from the last save.{Saved(aside)}";
            return Migrate(previous);
        }
        LoadProblem = $"Dhun's settings file was damaged and there was no backup, so it started with the defaults.{Saved(aside)}";
        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        if (_unread)
        {
            if (File.Exists(FilePath)) File.Copy(FilePath, $"{FilePath}.unread-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true);
            _unread = false;
        }
        SafeFile.Write(FilePath, JsonSerializer.SerializeToUtf8Bytes(settings, Json));
    }

    /// <summary>Where the key is kept on systems without DPAPI: the Mac app sets its Keychain here at startup.</summary>
    public static IKeyVault? Vault { get; set; }

    /// <summary>
    /// Encrypt the key so only the current Windows user can read it (DPAPI). Elsewhere the <see cref="Vault"/> keeps it,
    /// and what comes back is only a pointer to it.
    /// </summary>
    public static string Protect(string apiKey)
    {
        if (!OperatingSystem.IsWindows())
            return Vault?.Save(apiKey.Trim()) ?? throw new PlatformNotSupportedException("There's nowhere safe to keep the key on this system.");
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(apiKey.Trim()), Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(bytes);
    }

    public static string? Unprotect(string? protectedKey)
    {
        if (string.IsNullOrEmpty(protectedKey)) return null;
        if (!OperatingSystem.IsWindows()) return Vault?.Read(protectedKey);
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedKey), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    /// <summary>The key saved in Settings, else GEMINI_API_KEY from the process or user environment.</summary>
    public static string? ResolveApiKey(AppSettings settings) =>
        NullIfBlank(Unprotect(settings.ApiKeyProtected))
        ?? NullIfBlank(Environment.GetEnvironmentVariable("GEMINI_API_KEY"))
        ?? (OperatingSystem.IsWindows()
            ? NullIfBlank(Environment.GetEnvironmentVariable("GEMINI_API_KEY", EnvironmentVariableTarget.User))
            : null);

    private static AppSettings? Parse(byte[] bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(bytes, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Hand edits and older versions can leave holes: a null list would break every dictation.
    private static AppSettings Migrate(AppSettings settings)
    {
        settings.Vocabulary ??= [];
        settings.LanguageCodes ??= [];
        settings.LearnedCorrections ??= [];
        settings.LearnedCorrections.RemoveAll(fix => fix is null || string.IsNullOrWhiteSpace(fix.Heard) || string.IsNullOrWhiteSpace(fix.Meant));
        settings.MicrophoneId ??= "";
        if (string.IsNullOrWhiteSpace(settings.Model)) settings.Model = Transcription.TranscriptionOptions.DefaultModel;
        settings.Version = AppSettings.CurrentVersion;
        return settings;
    }

    private static string Saved(string? aside) => aside is null ? "" : $" The damaged file was kept as {Path.GetFileName(aside)}.";

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string PathFor(string folder) => Path.Combine(Product.RoamingRoot, folder, "settings.json");

    /// <summary>Enums as names. A name this version doesn't know (from a newer version, or a typo) reads as the default.</summary>
    private sealed class TolerantEnumConverter : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(Converter<>).MakeGenericType(typeToConvert))!;

        private sealed class Converter<T> : JsonConverter<T> where T : struct, Enum
        {
            public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType == JsonTokenType.String && Enum.TryParse<T>(reader.GetString(), ignoreCase: true, out var named)) return named;
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number) && Enum.IsDefined(typeof(T), number))
                    return (T)Enum.ToObject(typeof(T), number);
                return default;
            }

            public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
        }
    }
}
