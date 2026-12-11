using VoxType.App.Platform;
using VoxType.Core.Learning;

namespace VoxType.App;

/// <summary>
/// After a paste, watches the field for a minute. When the speaker fixes a word Dhun got wrong and stops typing,
/// the fix is reported once. Reads happen off the UI thread; the text never leaves this PC and is never logged.
/// </summary>
internal sealed class CorrectionWatcher : IDisposable
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(2.5); // they've stopped typing
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromMilliseconds(400);

    private readonly CancellationTokenSource _stop = new();

    public CorrectionWatcher(int[] fieldId, string pasted, Action<IReadOnlyList<LearnedCorrection>> onLearned)
    {
        _ = WatchAsync(fieldId, pasted, onLearned, _stop.Token);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }

    private static async Task WatchAsync(int[] fieldId, string pasted, Action<IReadOnlyList<LearnedCorrection>> onLearned, CancellationToken stop)
    {
        try
        {
            await Task.Delay(400, stop); // let the paste land
            var original = await FieldReader.FieldTextAsync(fieldId, ReadTimeout);
            if (original is null || !original.Contains(pasted.Trim(), StringComparison.Ordinal)) return; // can't read this field

            var seen = original;
            var changedAt = DateTime.UtcNow;
            var until = DateTime.UtcNow + Lifetime;
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(Every, stop);
                var current = await FieldReader.FieldTextAsync(fieldId, ReadTimeout);
                var gone = current is null; // focus moved on: judge what we saw last, if it had settled
                if (!gone && current != seen)
                {
                    seen = current!;
                    changedAt = DateTime.UtcNow;
                    continue;
                }
                // A snapshot taken mid-word ("Jon" on the way to "Jonathan") must never be learned.
                if (seen == original || DateTime.UtcNow - changedAt < Settle)
                {
                    if (gone) return;
                    continue;
                }

                var fixes = CorrectionFinder.Find(pasted, original, seen);
                if (fixes.Count > 0)
                {
                    onLearned(fixes);
                    return;
                }
                if (gone) return;
                original = seen; // an edit, not a fix: keep watching from here
            }
        }
        catch (OperationCanceledException)
        {
            // A newer paste took over.
        }
        catch (Exception ex)
        {
            Log.Error("Correction watcher stopped", ex);
        }
    }
}
