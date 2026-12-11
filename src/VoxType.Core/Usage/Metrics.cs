using System.Text.Json;
using VoxType.Core.Storage;

namespace VoxType.Core.Usage;

/// <summary>How one dictation went, in numbers only: never what was said.</summary>
/// <param name="ReadyMs">From letting go of the key to the text being ready.</param>
/// <param name="PasteMs">From letting go to the app reading the paste; null when it wasn't pasted.</param>
/// <param name="MicWarm">The mic was already open, so the first word was heard.</param>
/// <param name="VoiceDb">How loud the speaker was, dBFS; null when no speech was heard.</param>
/// <param name="RoomDb">The room's noise, dBFS.</param>
/// <param name="Outcome">Pasted, OnClipboard, NoSpeech, Failed and the like.</param>
/// <param name="SecondOpinion">The other engine was asked, because the first failed or lost words.</param>
public sealed record DictationMetric(
    DateTimeOffset At,
    string Engine,
    double AudioSeconds,
    int ReadyMs,
    int? PasteMs,
    bool MicWarm,
    double? VoiceDb,
    double? RoomDb,
    string Outcome,
    bool SecondOpinion);

/// <summary>A week of dictations, summed up for the Home page.</summary>
public sealed record MetricsSummary(
    int Dictations,
    int Pasted,
    double? TypicalReadyMs,
    double? SlowReadyMs,
    double WarmShare,
    int Rescued,
    int NotPasted,
    int NoSpeech,
    double? VoiceDb,
    double? RoomDb);

/// <summary>The last <see cref="Capacity"/> dictations' numbers, so the speed and health of Dhun can be shown, not guessed.</summary>
public sealed class MetricsLog
{
    public const int Capacity = 500;

    public List<DictationMetric> Recent { get; set; } = [];

    public void Add(DictationMetric metric)
    {
        Recent.Add(metric);
        if (Recent.Count > Capacity) Recent.RemoveRange(0, Recent.Count - Capacity);
    }

    public MetricsSummary Since(DateTimeOffset from)
    {
        var shown = Recent.Where(metric => metric.At >= from).ToList();
        var heard = shown.Where(metric => metric.Outcome is not ("NoSpeech" or "Cancelled")).ToList();
        var ready = heard.Where(metric => metric.Outcome != "Failed").Select(metric => (double)metric.ReadyMs).Order().ToList();
        var voices = shown.Where(metric => metric.VoiceDb is not null).Select(metric => metric.VoiceDb!.Value).Order().ToList();
        var rooms = shown.Where(metric => metric.RoomDb is not null).Select(metric => metric.RoomDb!.Value).Order().ToList();
        return new MetricsSummary(
            shown.Count,
            shown.Count(metric => metric.Outcome == "Pasted"),
            Percentile(ready, 0.5),
            Percentile(ready, 0.95),
            shown.Count == 0 ? 0 : (double)shown.Count(metric => metric.MicWarm) / shown.Count,
            shown.Count(metric => metric.SecondOpinion && metric.Outcome is "Pasted" or "OnClipboard"),
            heard.Count(metric => metric.Outcome != "Pasted"),
            shown.Count(metric => metric.Outcome == "NoSpeech"),
            Percentile(voices, 0.5),
            Percentile(rooms, 0.5));
    }

    /// <summary>The value below which <paramref name="share"/> of the sorted values fall; null for none.</summary>
    public static double? Percentile(IReadOnlyList<double> sorted, double share)
    {
        if (sorted.Count == 0) return null;
        var rank = share * (sorted.Count - 1);
        var low = (int)Math.Floor(rank);
        var high = Math.Min(sorted.Count - 1, low + 1);
        return sorted[low] + (sorted[high] - sorted[low]) * (rank - low);
    }
}

/// <summary>Reads and writes %LOCALAPPDATA%\Dhun\metrics.json. Numbers only.</summary>
public sealed class MetricsStore(string? path = null)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string DefaultPath { get; } =
        Path.Combine(Product.LocalRoot, Product.DataFolder, "metrics.json");

    public string FilePath { get; } = path ?? DefaultPath;

    public MetricsLog Load()
    {
        try
        {
            var bytes = SafeFile.Read(FilePath);
            return bytes is null ? new MetricsLog() : JsonSerializer.Deserialize<MetricsLog>(bytes, Json) ?? new MetricsLog();
        }
        catch (JsonException)
        {
            SafeFile.Quarantine(FilePath);
            return new MetricsLog();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new MetricsLog();
        }
    }

    public void Save(MetricsLog log) => SafeFile.Write(FilePath, JsonSerializer.SerializeToUtf8Bytes(log, Json));
}
