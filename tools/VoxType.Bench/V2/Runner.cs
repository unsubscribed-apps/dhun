using System.Collections.Concurrent;
using System.Text.Json;
using VoxType.Core.Bench;

namespace VoxType.Bench.V2;

/// <summary>One engine on one clip, one time. Scores are computed from these at report time, so the scoring can change without a rerun.</summary>
internal sealed record ResultRecord
{
    public required string Engine { get; init; }

    public required string ClipId { get; init; }

    /// <summary>0 for the first run of a clip; Gemini engines run the dictation and no-speech sets twice.</summary>
    public int Repeat { get; init; }

    public string Text { get; init; } = "";

    public string? RawText { get; init; }

    public double LatencyMs { get; init; }

    public double? ComputeMs { get; init; }

    public double AudioSeconds { get; init; }

    public int? PromptTokens { get; init; }

    public int? OutputTokens { get; init; }

    public double CostUsd { get; init; }

    public int Requests { get; init; }

    public bool Partial { get; init; }

    public string? Error { get; init; }

    public string? ErrorKind { get; init; }

    public bool Transient { get; init; }

    /// <summary>Tries it took: more than 1 after rate limits or overload.</summary>
    public int Attempts { get; init; } = 1;

    /// <summary>Dhun's paste gate on this audio and text: Speech, NoSpeech, Doubtful or MicSilent. Only Speech is pasted.</summary>
    public string? Verdict { get; init; }

    public DateTimeOffset At { get; init; }
}

/// <summary>Append-only JSON lines, one file per engine, so an interrupted run picks up where it stopped.</summary>
internal sealed class ResultStore
{
    private readonly string _folder;
    private readonly ConcurrentDictionary<string, Lock> _locks = new();

    public ResultStore(string folder)
    {
        _folder = folder;
        Directory.CreateDirectory(folder);
    }

    public string PathFor(string engine) => Path.Combine(_folder, $"{engine}.jsonl");

    public Dictionary<(string Clip, int Repeat), ResultRecord> Load(string engine)
    {
        var results = new Dictionary<(string, int), ResultRecord>();
        var path = PathFor(engine);
        if (!File.Exists(path)) return results;
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            ResultRecord? record;
            try
            {
                record = JsonSerializer.Deserialize<ResultRecord>(line, BenchJson.Line);
            }
            catch (JsonException)
            {
                continue; // a line cut short when a run was killed
            }
            if (record is not null) results[(record.ClipId, record.Repeat)] = record; // the latest try wins
        }
        return results;
    }

    public IEnumerable<ResultRecord> LoadAll() =>
        Directory.EnumerateFiles(_folder, "*.jsonl").SelectMany(path => Load(Path.GetFileNameWithoutExtension(path)).Values);

    public void Append(ResultRecord record)
    {
        var line = JsonSerializer.Serialize(record, BenchJson.Line) + "\n";
        lock (_locks.GetOrAdd(record.Engine, _ => new Lock()))
        {
            var path = PathFor(record.Engine);
            if (File.Exists(path) && EndsMidLine(path)) line = "\n" + line; // a run killed mid-write: start clean
            File.AppendAllText(path, line);
        }
    }

    private static bool EndsMidLine(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length == 0) return false;
        file.Seek(-1, SeekOrigin.End);
        return file.ReadByte() != '\n';
    }
}

internal sealed record RunOptions(int Concurrency, double BudgetUsd, int GeminiRepeats, bool Force);

internal sealed class Runner(BenchPaths paths, ResultStore store, Action<string> log)
{
    private double _spent;
    private readonly Lock _gate = new();

    /// <summary>Gemini engines sample at their default temperature, so the dictation and no-speech sets run twice to show the spread.</summary>
    public static int Repeats(IBenchEngine engine, BenchItem item, int geminiRepeats) =>
        Engines.IsExtra(engine.Id) && !Engines.ExtraSets.Contains(item.Set) ? 0
        : Engines.Samples(engine.Id) && item.Set is DatasetBuilder.Dictation or DatasetBuilder.Negatives && !item.Tags.Contains("gemini-tts")
            ? geminiRepeats
            : 1;

    public async Task RunAsync(IReadOnlyList<IBenchEngine> engines, IReadOnlyList<BenchItem> items, RunOptions options, CancellationToken ct)
    {
        var work = new List<(IBenchEngine Engine, BenchItem Item, int Repeat)>();
        foreach (var engine in engines)
        {
            var done = store.Load(engine.Id);
            foreach (var item in items)
                for (var repeat = 0; repeat < Repeats(engine, item, options.GeminiRepeats); repeat++)
                    if (!done.TryGetValue((item.Id, repeat), out var previous) || previous.Error is not null && previous.Transient)
                        work.Add((engine, item, repeat));
            lock (_gate) _spent += done.Values.Where(r => engine.Remote).Sum(r => r.CostUsd);
        }

        var remote = work.Where(w => w.Engine.Remote).ToList();
        var local = work.Where(w => !w.Engine.Remote).ToList();
        var estimate = remote.Sum(w => w.Item.Seconds / 3600 * w.Engine.EstimatedCostPerHour);
        log($"to run: {remote.Count} Gemini clips ({remote.Sum(w => w.Item.Seconds) / 60:F0} min of audio, about ${estimate:F2}), " +
            $"{local.Count} local clips; already spent in this run: ${_spent:F2}; budget ${options.BudgetUsd:F2}");
        if (_spent + estimate > options.BudgetUsd && !options.Force)
            throw new InvalidOperationException($"The estimate (${_spent + estimate:F2}) is over the budget (${options.BudgetUsd:F2}). Shrink the run (--sets, --limit) or raise --budget.");

        // Interleave engines within each set so a slow hour at Google hits every engine alike. The most telling data comes
        // first, in case a free-tier daily quota runs out: dictation, real speech, no speech, noisy, then the repeat runs.
        static int Order((IBenchEngine Engine, BenchItem Item, int Repeat) w) => StableHash($"{w.Item.Id}|{w.Repeat}|{w.Engine.Id}");
        static int Priority(BenchItem item) => item.Tags.Contains("gemini-tts") ? 4 : item.Set switch
        {
            DatasetBuilder.Dictation => 0,
            DatasetBuilder.Real => 1,
            DatasetBuilder.Negatives => 2,
            _ => 3,
        };
        var remoteTask = RunRemoteAsync(remote.OrderBy(w => w.Repeat).ThenBy(w => Priority(w.Item)).ThenBy(Order).ToList(), options, ct);
        var localTask = Task.Run(() => RunLocalAsync(local.OrderBy(w => w.Engine.Id).ThenBy(w => w.Item.Id, StringComparer.Ordinal).ToList(), ct), ct);
        await Task.WhenAll(remoteTask, localTask);
    }

    /// <summary>
    /// Each Gemini engine works through its own queue in its own lanes, and all of them share one limit on requests in
    /// flight (a Live session counts for as long as it streams). An engine that is rate limited waits its turn without
    /// holding a slot, so the free tier's per-minute limit on one model doesn't stall the others.
    /// </summary>
    private async Task RunRemoteAsync(List<(IBenchEngine Engine, BenchItem Item, int Repeat)> work, RunOptions options, CancellationToken ct)
    {
        if (work.Count == 0) return;
        _inFlight = new SemaphoreSlim(options.Concurrency, options.Concurrency);
        var progress = new Progress(work.Count, "gemini", log);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lanes = new List<Task>();
        foreach (var group in work.GroupBy(w => w.Engine.Id))
        {
            var queue = new ConcurrentQueue<(IBenchEngine Engine, BenchItem Item, int Repeat)>(group);
            for (var lane = 0; lane < options.Concurrency; lane++)
                lanes.Add(Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested && queue.TryDequeue(out var w))
                    {
                        lock (_gate)
                        {
                            if (_spent >= options.BudgetUsd && !options.Force)
                            {
                                log($"budget reached (${_spent:F2}): stopping the Gemini part of the run");
                                stop.Cancel();
                                return;
                            }
                        }
                        if (_exhausted.ContainsKey(w.Engine.Id))
                        {
                            progress.Skip();
                            continue;
                        }
                        ResultRecord? record;
                        try
                        {
                            record = await RunOneAsync(w.Engine, w.Item, w.Repeat, stop.Token);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            return; // stopped by the budget
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            log($"  {w.Engine.Id} {w.Item.Id}: lane error {ex.GetType().Name}: {ex.Message}");
                            progress.Skip();
                            continue;
                        }
                        if (record is null)
                        {
                            progress.Skip();
                            continue;
                        }
                        lock (_gate) _spent += record.CostUsd;
                        progress.Done(record);
                    }
                }, ct));
        }
        await Task.WhenAll(lanes);
        progress.Finish();
        foreach (var (engine, reason) in _exhausted)
            log($"{engine}: stopped early, quota used up ({Shorten(reason, 160)}). Run the same command after the quota resets to finish.");
    }

    // Engines whose daily quota ran out: their remaining clips are skipped (not recorded), so a later run picks them up.
    private readonly ConcurrentDictionary<string, string> _exhausted = new();

    // Requests in flight across all Gemini engines, and when each engine may send its next one (after a 429).
    private SemaphoreSlim? _inFlight;
    private readonly ConcurrentDictionary<string, DateTime> _notBefore = new();

    private async Task WaitTurnAsync(string engine, CancellationToken ct)
    {
        while (_notBefore.TryGetValue(engine, out var until) && DateTime.UtcNow < until)
        {
            var wait = until - DateTime.UtcNow + TimeSpan.FromMilliseconds(Random.Shared.Next(50, 500));
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
        }
    }

    // The first quota message from each engine is logged in full: it names the limit (per minute or per day) and its size.
    private readonly ConcurrentDictionary<string, bool> _quotaLogged = new();

    private void Hold(string engine, TimeSpan wait) =>
        _notBefore.AddOrUpdate(engine, DateTime.UtcNow + wait, (_, until) => until > DateTime.UtcNow + wait ? until : DateTime.UtcNow + wait);

    /// <summary>Google's "Please retry in 22h26m33.5s" / "retry in 37s", when the error says.</summary>
    internal static TimeSpan? RetryAfter(string? message)
    {
        if (message is null) return null;
        var match = System.Text.RegularExpressions.Regex.Match(message, @"retry in\s+((?:\d+h)?(?:\d+m(?!s))?(?:[\d.]+s)?)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success || match.Groups[1].Value.Length == 0) return null;
        double seconds = 0;
        foreach (System.Text.RegularExpressions.Match part in System.Text.RegularExpressions.Regex.Matches(match.Groups[1].Value, @"([\d.]+)([hms])"))
        {
            var value = double.Parse(part.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            seconds += part.Groups[2].Value switch { "h" => value * 3600, "m" => value * 60, _ => value };
        }
        return TimeSpan.FromSeconds(seconds);
    }

    private async Task RunLocalAsync(List<(IBenchEngine Engine, BenchItem Item, int Repeat)> work, CancellationToken ct)
    {
        if (work.Count == 0) return;
        var progress = new Progress(work.Count, "local", log);
        foreach (var (engine, item, repeat) in work)
        {
            ct.ThrowIfCancellationRequested();
            if (await RunOneAsync(engine, item, repeat, ct) is { } record) progress.Done(record);
        }
        progress.Finish();
    }

    /// <returns>The record, or null when the engine's quota is used up (nothing recorded, so a later run retries the clip).</returns>
    private async Task<ResultRecord?> RunOneAsync(IBenchEngine engine, BenchItem item, int repeat, CancellationToken ct)
    {
        var pcm = BenchAudio.ReadPcm16(Path.Combine(paths.Datasets, item.Audio));
        EngineOutput output;
        var attempt = 0;
        var quotaHits = 0;
        while (true)
        {
            attempt++;
            var slot = engine.Remote ? _inFlight : null;
            if (slot is not null)
            {
                await WaitTurnAsync(engine.Id, ct);
                await slot.WaitAsync(ct);
            }
            try
            {
                output = await engine.RunAsync(item, pcm, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                output = new EngineOutput { Error = $"{ex.GetType().Name}: {ex.Message}", ErrorKind = "Exception", Transient = false };
            }
            finally
            {
                slot?.Release();
            }
            if (output.Error is null || !output.Transient) break;

            // Rate limited or overloaded: the engine waits as long as Google asks (else 2, 4, 8 ... 60 s), without a slot.
            var retryAfter = RetryAfter(output.Error);
            if (output.ErrorKind == "Quota")
            {
                quotaHits++;
                if (_quotaLogged.TryAdd(engine.Id, true)) log($"  {engine.Id}: first quota error, in full: {Shorten(output.Error, 600)}");
            }
            if (retryAfter > TimeSpan.FromMinutes(15) || quotaHits >= 8)
            {
                if (_exhausted.TryAdd(engine.Id, output.Error ?? "quota"))
                    log($"{engine.Id}: quota used up after {attempt} tries on {item.Id}; skipping its remaining clips this run. Google said: {Shorten(output.Error, 600)}");
                return null;
            }
            if (attempt >= 8) break;
            var wait = retryAfter is { } asked
                ? asked + TimeSpan.FromSeconds(1 + Random.Shared.NextDouble() * 2)
                : TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, attempt)) + Random.Shared.NextDouble() * 2);
            log($"  {engine.Id} {item.Id}: {output.ErrorKind} ({Shorten(output.Error, 100)}); retry {attempt} in {wait.TotalSeconds:F0} s");
            Hold(engine.Id, wait);
            if (_exhausted.ContainsKey(engine.Id)) return null;
        }

        var record = new ResultRecord
        {
            Engine = engine.Id,
            ClipId = item.Id,
            Repeat = repeat,
            Text = output.Text,
            RawText = output.RawText,
            LatencyMs = Math.Round(output.LatencyMs, 1),
            ComputeMs = output.ComputeMs is { } compute ? Math.Round(compute, 1) : null,
            AudioSeconds = item.Seconds,
            PromptTokens = output.PromptTokens,
            OutputTokens = output.OutputTokens,
            CostUsd = output.CostUsd,
            Requests = output.Requests,
            Partial = output.Partial,
            Error = output.Error,
            ErrorKind = output.ErrorKind,
            Transient = output.Transient,
            Attempts = attempt,
            Verdict = output.Error is null ? Gate.Verdict(pcm, output.Text).ToString() : null,
            At = DateTimeOffset.Now,
        };
        store.Append(record);
        return record;
    }

    internal static string Shorten(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var flat = text.ReplaceLineEndings(" ");
        return flat.Length <= max ? flat : flat[..(max - 1)] + "…";
    }

    private static int StableHash(string text)
    {
        unchecked
        {
            var hash = (int)2166136261;
            foreach (var c in text) hash = (hash ^ c) * 16777619;
            return hash;
        }
    }

    private sealed class Progress(int total, string label, Action<string> log)
    {
        private readonly Lock _gate = new();
        private readonly DateTime _started = DateTime.Now;
        private int _done, _errors, _skipped;
        private double _cost;

        public void Done(ResultRecord record)
        {
            lock (_gate)
            {
                _done++;
                _cost += record.CostUsd;
                if (record.Error is not null)
                {
                    _errors++;
                    log($"  {record.Engine} {record.ClipId}: failed: {Shorten(record.Error, 120)}");
                }
                if (_done % 25 == 0 || _done == total)
                {
                    var elapsed = DateTime.Now - _started;
                    var left = _done == 0 ? TimeSpan.Zero : elapsed / _done * (total - _done);
                    log($"[{label}] {_done}/{total} done, {_errors} failed, ${_cost:F3} this session, {elapsed:hh\\:mm\\:ss} elapsed, ~{left:hh\\:mm\\:ss} left");
                }
            }
        }

        public void Skip()
        {
            lock (_gate) _skipped++;
        }

        public void Finish() => log($"[{label}] finished: {_done}/{total}, {_errors} failed{(_skipped > 0 ? $", {_skipped} skipped (quota)" : "")}");
    }
}
