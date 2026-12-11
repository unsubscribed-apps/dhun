using VoxType.Core.Bench;
using VoxType.Core.Transcription;

namespace VoxType.Bench.V2;

/// <summary>
/// A writer's saved results behind <see cref="WriterCheck"/>, the check Private mode runs: when the written text lost
/// heard words that cleanup doesn't explain, the heard words are used instead (<see cref="WriterCheck.Tidy"/>). Costs
/// nothing to run: it reads results only. <see cref="EngineOutput.Requests"/> is 1 where the check stepped in.
/// </summary>
internal sealed class GuardEngine(string id, string inner, IReadOnlyDictionary<string, ResultRecord> source) : IBenchEngine
{
    public string Id => id;

    public string Name => $"{inner}, with the deletion check";

    public string Model => inner;

    public bool Remote => false;

    public double EstimatedCostPerHour => 0;

    public Task<EngineOutput> RunAsync(BenchItem item, byte[] pcm16, CancellationToken ct)
    {
        if (!source.TryGetValue(item.Id, out var written) || written.Error is not null)
            return Task.FromResult(new EngineOutput { Error = "no source result for this clip", ErrorKind = "NoSource" });
        var heard = written.RawText ?? "";
        var fallback = !WriterCheck.Keeps(heard, written.Text);
        return Task.FromResult(new EngineOutput
        {
            Text = fallback ? WriterCheck.Tidy(heard) : written.Text,
            RawText = heard,
            LatencyMs = written.LatencyMs,
            ComputeMs = written.ComputeMs,
            Requests = fallback ? 1 : 0,
        });
    }

    public void Dispose()
    {
    }
}
