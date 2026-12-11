using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using VoxType.Core;
using VoxType.Core.Storage;

namespace VoxType.Bench.V2;

/// <summary>
/// Where Dhun Bench v2 keeps things. Downloads, models and rendered datasets go to a cache outside the repo
/// (default %LOCALAPPDATA%\Dhun-bench-cache, never Dhun's own folders); results go to the gitignored .bench-results/.
/// </summary>
internal sealed class BenchPaths
{
    public BenchPaths(string? cache, string? results, string runName)
    {
        Repo = FindRepo();
        Cache = Path.GetFullPath(cache ?? Environment.GetEnvironmentVariable("DHUN_BENCH_CACHE") ?? DefaultCache());
        Refuse(Cache);
        RunName = runName;
        Results = Path.GetFullPath(results ?? Path.Combine(Repo, ".bench-results", runName));
        Refuse(Results);
    }

    public string Repo { get; }

    public string Cache { get; }

    public string RunName { get; }

    public string Results { get; }

    public string Datasets => Path.Combine(Cache, "datasets");

    public string Models => Path.Combine(Cache, "models");

    /// <summary>Each download source gets its own folder: untrusted data, kept apart and never executed.</summary>
    public string Downloads(string source) => Path.Combine(Cache, "downloads", source);

    public string Manifest => Path.Combine(Datasets, "manifest.json");

    /// <summary>The rows picked from public corpora, committed so every run uses the same clips.</summary>
    public string Selection => Path.Combine(Repo, "tools", "VoxType.Bench", "V2", "real-selection.json");

    public string Script(string name) => Path.Combine(Repo, "scripts", "bench", name);

    // %LOCALAPPDATA%\Dhun-bench-cache. A cache made under the former name moves over the first time (gigabytes of corpora).
    private static string DefaultCache()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var cache = Path.Combine(local, $"{Product.Name}-bench-cache");
        DataMigration.Merge(Path.Combine(local, $"{Product.FormerName}-bench-cache"), cache);
        return cache;
    }

    // The bench never reads or writes Dhun's own data folders (settings, history, the user's voice-check recordings).
    private static void Refuse(string folder)
    {
        foreach (var root in new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData })
        {
            foreach (var name in new[] { Product.Name, Product.FormerName, Product.LegacyName })
            {
                var mine = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(root), name));
                if (folder.Equals(mine, StringComparison.OrdinalIgnoreCase)
                    || folder.StartsWith(mine + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Refusing to use {folder}: that is Dhun's own data folder.");
            }
        }
    }

    private static string FindRepo()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "VoxType.slnx"))) return dir.FullName;
        }
        throw new InvalidOperationException("Run Dhun Bench from inside the repository (VoxType.slnx not found).");
    }
}

internal static class BenchJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>One object per line, for append-only result files.</summary>
    public static readonly JsonSerializerOptions Line = new(Options) { WriteIndented = false };

    public static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException($"{path} is empty.");

    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Options));
        File.Move(temp, path, overwrite: true);
    }
}
