using VoxType.Core.Usage;

namespace VoxType.Core.Tests;

public sealed class MetricsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("metrics-tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static DictationMetric Metric(int readyMs, string outcome = "Pasted", bool warm = true, bool second = false, double? voice = -40, DateTimeOffset? at = null) =>
        new(at ?? DateTimeOffset.Now, "Live", 4.2, readyMs, outcome == "Pasted" ? readyMs + 60 : null, warm, voice, -70, outcome, second);

    [Fact]
    public void Sums_up_speed_mic_and_outcomes()
    {
        var log = new MetricsLog();
        foreach (var ms in new[] { 300, 350, 400, 420, 450, 500, 2000 }) log.Add(Metric(ms));
        log.Add(Metric(0, "NoSpeech", warm: false, voice: null));
        log.Add(Metric(900, "OnClipboard", second: true));

        var week = log.Since(DateTimeOffset.Now.AddDays(-7));
        Assert.Equal(9, week.Dictations);
        Assert.Equal(7, week.Pasted);
        Assert.Equal(435, week.TypicalReadyMs); // the text left on the clipboard was ready too
        Assert.True(week.SlowReadyMs > 900);
        Assert.Equal(1, week.Rescued);
        Assert.Equal(1, week.NotPasted); // the one left on the clipboard; no speech is counted on its own
        Assert.Equal(1, week.NoSpeech);
        Assert.Equal(8.0 / 9, week.WarmShare, 3);
        Assert.Equal(-40, week.VoiceDb);
        Assert.Equal(0, log.Since(DateTimeOffset.Now.AddMinutes(1)).Dictations);
    }

    [Fact]
    public void Keeps_the_newest_and_survives_a_round_trip()
    {
        var log = new MetricsLog();
        for (var i = 0; i < MetricsLog.Capacity + 20; i++) log.Add(Metric(i));
        Assert.Equal(MetricsLog.Capacity, log.Recent.Count);
        Assert.Equal(20, log.Recent[0].ReadyMs);

        var store = new MetricsStore(Path.Combine(_folder, "metrics.json"));
        store.Save(log);
        Assert.Equal(log.Recent.Count, store.Load().Recent.Count);
    }
}
