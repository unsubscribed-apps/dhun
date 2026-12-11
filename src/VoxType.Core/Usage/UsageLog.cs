using System.Text.Json;

namespace VoxType.Core.Usage;

/// <summary>One day's dictation totals. Counts only: never what was said.</summary>
public sealed class UsageDay
{
    public DateOnly Date { get; set; }

    public int Dictations { get; set; }

    public int Words { get; set; }

    public double AudioSeconds { get; set; }

    /// <summary>Estimated from Google's list prices; the Google bill is the real figure.</summary>
    public double CostUsd { get; set; }
}

public readonly record struct UsageTotals(int Dictations, int Words, TimeSpan Audio, double CostUsd);

/// <summary>Daily totals for the Home page: how much you dictate and roughly what it costs.</summary>
public sealed class UsageLog
{
    private const int KeepDays = 400;

    public List<UsageDay> Days { get; set; } = [];

    public void Add(DateOnly date, TimeSpan audio, int words, double costUsd)
    {
        var day = Days.FirstOrDefault(d => d.Date == date);
        if (day is null)
        {
            day = new UsageDay { Date = date };
            Days.Add(day);
            Days.RemoveAll(d => d.Date < date.AddDays(-KeepDays));
        }
        day.Dictations++;
        day.Words += words;
        day.AudioSeconds += audio.TotalSeconds;
        day.CostUsd += costUsd;
    }

    /// <summary>Totals from <paramref name="first"/> through <paramref name="last"/>, both included.</summary>
    public UsageTotals Between(DateOnly first, DateOnly last)
    {
        var days = Days.Where(d => d.Date >= first && d.Date <= last).ToList();
        return new UsageTotals(
            days.Sum(d => d.Dictations),
            days.Sum(d => d.Words),
            TimeSpan.FromSeconds(days.Sum(d => d.AudioSeconds)),
            days.Sum(d => d.CostUsd));
    }

    public static int CountWords(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}

/// <summary>Reads and writes %APPDATA%\Dhun\usage.json, next to the settings.</summary>
public sealed class UsageStore(string? path = null)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string DefaultPath { get; } =
        Path.Combine(Product.RoamingRoot, Product.DataFolder, "usage.json");

    public string FilePath { get; } = path ?? DefaultPath;

    public UsageLog Load()
    {
        try
        {
            var bytes = Storage.SafeFile.Read(FilePath);
            return bytes is null ? new UsageLog() : JsonSerializer.Deserialize<UsageLog>(bytes, Json) ?? new UsageLog();
        }
        catch (JsonException)
        {
            Storage.SafeFile.Quarantine(FilePath); // counts only, but never overwrite what could be recovered
            return new UsageLog();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new UsageLog();
        }
    }

    public void Save(UsageLog log) => Storage.SafeFile.Write(FilePath, JsonSerializer.SerializeToUtf8Bytes(log, Json));
}
