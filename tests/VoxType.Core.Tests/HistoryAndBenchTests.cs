using VoxType.Core.Bench;
using VoxType.Core.History;

namespace VoxType.Core.Tests;

public sealed class HistoryAndBenchTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("history-tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void History_keeps_the_newest_fifty_encrypted()
    {
        var store = new HistoryStore(Path.Combine(_folder, "history.dat"));
        Assert.Empty(store.Load());

        for (var i = 0; i < 55; i++)
            store.Add(new HistoryEntry(DateTimeOffset.Now, $"Dictation {i} about quill.com", "slack", "Live", 4));

        var entries = store.Load();
        Assert.Equal(HistoryStore.Capacity, entries.Count);
        Assert.Equal("Dictation 54 about quill.com", entries[0].Text);
        Assert.DoesNotContain("quill.com", File.ReadAllText(store.FilePath)); // the file is encrypted

        store.Clear();
        Assert.Empty(store.Load());
    }

    [Theory]
    [InlineData("1. Book the flight. 2. Reserve the hotel.", "1. Book the flight.\n2. Reserve the hotel.", 0)]
    [InlineData("Let's meet on Wednesday at 3 PM.", "Let's meet on Wednesday at 3:00 p.m.", 0)]
    [InlineData("Revenue grew 25% this quarter.", "Revenue grew 25 percent this quarter.", 0)]
    [InlineData("Send it through quill.com today.", "Send it through will.com today.", 0.2)]
    [InlineData("I think we should ship.", "", 1)]
    public void Word_error_rate_ignores_formatting_but_not_words(string expected, string actual, double wer) =>
        Assert.Equal(wer, Bench.Bench.WordErrorRate(expected, actual), precision: 3);

    [Fact]
    public void Summary_reports_accuracy_median_wait_and_cost_per_hour()
    {
        BenchResult[] results =
        [
            new("a", "Economy", "x", 0.0, TimeSpan.FromMilliseconds(900), 0.0002, TimeSpan.FromSeconds(10), null),
            new("b", "Economy", "x", 0.2, TimeSpan.FromMilliseconds(1100), 0.0002, TimeSpan.FromSeconds(10), null),
            new("c", "Economy", "", 1.0, TimeSpan.Zero, 0, TimeSpan.FromSeconds(10), "Gemini did not respond in time."),
        ];
        var summary = Bench.Bench.Summarize("Economy", results);

        Assert.Equal(1 - 1.2 / 3, summary.Accuracy, precision: 6);
        Assert.Equal(TimeSpan.FromMilliseconds(1100), summary.MedianWait);
        Assert.Equal(0.0004 / (20 / 60.0) * 60, summary.CostPerHour, precision: 9);
        Assert.Equal(1, summary.Failures);
        Assert.Equal(8, Bench.Bench.Cases.Count);
    }
}
