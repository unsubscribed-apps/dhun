using VoxType.Core.Transcription;
using VoxType.Core.Usage;

namespace VoxType.Core.Tests;

public sealed class UsageTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("usage-tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Adds_up_days_and_survives_a_save()
    {
        var store = new UsageStore(Path.Combine(_folder, "usage.json"));
        var log = store.Load();
        var today = new DateOnly(2026, 10, 13);
        log.Add(today, TimeSpan.FromSeconds(30), words: 70, costUsd: 0.004);
        log.Add(today, TimeSpan.FromSeconds(15), words: 30, costUsd: 0.002);
        log.Add(today.AddDays(-9), TimeSpan.FromMinutes(2), words: 300, costUsd: 0.02);
        store.Save(log);

        var week = store.Load().Between(today.AddDays(-6), today);
        Assert.Equal(2, week.Dictations);
        Assert.Equal(100, week.Words);
        Assert.Equal(TimeSpan.FromSeconds(45), week.Audio);
        Assert.Equal(0.006, week.CostUsd, precision: 9);
    }

    [Fact]
    public void A_missing_or_broken_file_starts_empty()
    {
        Assert.Empty(new UsageStore(Path.Combine(_folder, "missing.json")).Load().Days);

        var broken = Path.Combine(_folder, "broken.json");
        File.WriteAllText(broken, "{ not json");
        Assert.Empty(new UsageStore(broken).Load().Days);
    }

    [Fact]
    public void Counts_words_however_they_are_spaced()
    {
        Assert.Equal(0, UsageLog.CountWords("   "));
        Assert.Equal(5, UsageLog.CountWords("Let's meet  Wednesday\nat 3:00."));
    }

    [Fact]
    public void Engine_prices_match_googles_per_minute_figures()
    {
        // Google's own estimate for the live model is about $0.009 a minute.
        Assert.Equal(0.009, SpeechEngines.Live.TypicalCostPerMinute, precision: 3);
        // Flash-Lite pays for its instructions on every dictation, and is still several times cheaper.
        Assert.True(SpeechEngines.Economy.TypicalCostPerMinute < SpeechEngines.Live.TypicalCostPerMinute / 5);
    }

    [Fact]
    public void Reported_tokens_replace_the_estimate()
    {
        var minute = TimeSpan.FromMinutes(1);
        Assert.Equal((1875 * 0.30 + 100 * 2.50) / 1e6, SpeechEngines.Economy.EstimateCost(minute, promptTokens: 1875, outputTokens: 100), precision: 12);

        // Without counts: a minute of audio, the instructions, and a minute's worth of text.
        Assert.Equal(((1500 + 375) * 0.30 + 190 * 2.50) / 1e6, SpeechEngines.Economy.EstimateCost(minute, null, null), precision: 12);
    }

    [Fact]
    public void Unknown_models_are_priced_like_the_dearest_engine()
    {
        Assert.Same(SpeechEngines.Economy, SpeechEngines.For("gemini-3.5-flash-lite"));
        var custom = SpeechEngines.For("models/gemini-9-ultra");
        Assert.Equal("gemini-9-ultra", custom.Name);
        Assert.Equal(SpeechEngines.Live.TypicalCostPerMinute, custom.TypicalCostPerMinute, precision: 12);
    }
}
