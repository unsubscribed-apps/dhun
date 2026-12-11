using System.Globalization;
using System.Text;
using VoxType.Core.Bench;

namespace VoxType.Bench.V2;

internal sealed record Scored(BenchItem Item, ResultRecord Result, ClipScore Score);

/// <summary>A dataset as the report shows it: a slice of the manifest.</summary>
internal sealed record ReportSet(string Key, string Title, Func<BenchItem, bool> Includes, string Kind);

/// <summary>Everything the report says about one engine on one dataset.</summary>
internal sealed record GroupStats
{
    public required string Engine { get; init; }
    public required string Set { get; init; }
    public int Clips { get; init; }
    public int Runs { get; init; }
    public double AudioMinutes { get; init; }
    public double Wer { get; init; }
    public double WerLow { get; init; }
    public double WerHigh { get; init; }
    public double? StrictWer { get; init; }
    public double? LenientWer { get; init; }
    public int EntitiesFound { get; init; }
    public int EntitiesTotal { get; init; }
    public int CorrectionsApplied { get; init; }
    public int CorrectionsTotal { get; init; }
    public double ContentDeletionRate { get; init; }
    public int DroppedSpans { get; init; }
    public int AddedSpans { get; init; }
    public int Hallucinations { get; init; }
    public int PastedHallucinations { get; init; }
    public int Trials { get; init; }
    public int GateDrops { get; init; }
    public int Failures { get; init; }
    public int Retries { get; init; }
    public int Partial { get; init; }
    public double LatencyP50 { get; init; }
    public double LatencyP95 { get; init; }
    public double? RealTimeFactor { get; init; }
    public double CostPerHour { get; init; }
    public double CostUsd { get; init; }
    public double RequestsPerClip { get; init; }
}

/// <summary>summary.md and summary.json from the manifest and the per-clip results.</summary>
internal sealed class Report(BenchPaths paths, BenchManifest manifest, IReadOnlyList<ResultRecord> results, IReadOnlyDictionary<string, string> engineNames)
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static readonly ReportSet[] Sets =
    [
        new("dictation", "Dictation, Windows voices", i => i.Set == "dictation" && !i.Tags.Contains("gemini-tts"), "dictation"),
        new("dictation-gemini-tts", "Dictation, Gemini voices (biased toward Gemini)", i => i.Set == "dictation" && i.Tags.Contains("gemini-tts"), "dictation"),
        new("real-librispeech", "Real speech: LibriSpeech test-other", i => i.Set == "real" && i.Subset == "librispeech", "real"),
        new("real-edacc", "Real speech: EdAcc accented English", i => i.Set == "real" && i.Subset == "edacc", "real"),
        new("noisy", "Noisy (10 and 5 dB SNR)", i => i.Set == "noisy", "noisy"),
        new("negatives", "No speech", i => i.Set == "negatives", "negatives"),
    ];

    private readonly Dictionary<string, BenchItem> _items = manifest.Items.ToDictionary(i => i.Id);

    private List<Scored> Scores(string engine, Func<BenchItem, bool> includes, bool okOnly = false) =>
        results.Where(r => r.Engine == engine && _items.TryGetValue(r.ClipId, out var item) && includes(item))
            .Where(r => !okOnly || r.Error is null)
            .Select(r => new Scored(_items[r.ClipId], r, _items[r.ClipId].Score(r.Error is null ? r.Text : "")))
            .ToList();

    private IEnumerable<string> EngineIds => Engines.AllIds.Where(id => results.Any(r => r.Engine == id))
        .Concat(results.Select(r => r.Engine).Distinct().Where(id => !Engines.AllIds.Contains(id)));

    public GroupStats Stats(string engine, ReportSet set)
    {
        var all = Scores(engine, set.Includes);
        var ok = all.Where(s => s.Result.Error is null).ToList();
        // Failed requests count as empty transcripts in the WER: a dictation that never comes back is all deletions.
        var byClip = all.GroupBy(s => s.Item.Id).Select(g => (Errors: g.Sum(s => s.Score.Errors), Words: g.Sum(s => s.Score.ReferenceWords))).ToList();
        var (low, high) = BenchStats.BootstrapWer(byClip);
        var latencies = ok.Select(s => s.Result.LatencyMs / 1000).Order().ToList();
        var audioHours = all.Sum(s => s.Item.Seconds) / 3600;
        var computeSeconds = ok.Where(s => s.Result.ComputeMs is not null).Sum(s => s.Result.ComputeMs!.Value / 1000);
        var dictation = set.Kind is "dictation" || set.Kind == "noisy";
        int StrictTokens() => all.Sum(s => s.Score.StrictReferenceTokens);
        return new GroupStats
        {
            Engine = engine,
            Set = set.Key,
            Clips = all.Select(s => s.Item.Id).Distinct().Count(),
            Runs = all.Count == 0 ? 0 : all.GroupBy(s => s.Item.Id).Max(g => g.Count()),
            AudioMinutes = audioHours * 60,
            Wer = BenchStats.CorpusWer(byClip),
            WerLow = low,
            WerHigh = high,
            StrictWer = dictation && StrictTokens() > 0 ? (double)all.Sum(s => s.Score.StrictErrors) / StrictTokens() : null,
            LenientWer = dictation && all.Sum(s => s.Score.LenientReferenceWords) > 0
                ? (double)all.Sum(s => s.Score.LenientErrors) / all.Sum(s => s.Score.LenientReferenceWords) : null,
            EntitiesFound = all.Sum(s => s.Score.EntitiesFound),
            EntitiesTotal = all.Sum(s => s.Score.EntitiesTotal),
            CorrectionsApplied = all.Sum(s => s.Score.CorrectionsApplied),
            CorrectionsTotal = all.Sum(s => s.Score.CorrectionsTotal),
            ContentDeletionRate = all.Sum(s => s.Score.ContentWords) == 0 ? 0 : (double)all.Sum(s => s.Score.ContentDeleted) / all.Sum(s => s.Score.ContentWords),
            DroppedSpans = all.Count(s => s.Score.DroppedSpan),
            AddedSpans = all.Count(s => s.Score.AddedSpan),
            Hallucinations = ok.Count(s => s.Score.Hallucinated),
            PastedHallucinations = ok.Count(s => s.Score.Hallucinated && s.Result.Verdict == "Speech"),
            Trials = all.Count,
            GateDrops = set.Kind == "negatives" ? 0 : ok.Count(s => s.Result.Verdict is not null and not "Speech" && s.Score.HypothesisWords > 0),
            Failures = all.Count(s => s.Result.Error is not null),
            Retries = all.Sum(s => s.Result.Attempts - 1),
            Partial = ok.Count(s => s.Result.Partial),
            LatencyP50 = latencies.Count == 0 ? double.NaN : BenchStats.Percentile(latencies, 0.5),
            LatencyP95 = latencies.Count == 0 ? double.NaN : BenchStats.Percentile(latencies, 0.95),
            RealTimeFactor = computeSeconds > 0 ? computeSeconds / (ok.Sum(s => s.Item.Seconds)) : null,
            CostUsd = all.Sum(s => s.Result.CostUsd),
            CostPerHour = audioHours <= 0 ? 0 : all.Sum(s => s.Result.CostUsd) / audioHours,
            RequestsPerClip = ok.Count == 0 ? 0 : ok.Average(s => (double)s.Result.Requests),
        };
    }

    public string Markdown(out List<GroupStats> groups)
    {
        groups = [];
        var md = new StringBuilder();
        var engines = EngineIds.ToList();
        var sets = Sets.Where(set => manifest.Items.Any(set.Includes) && engines.Any(e => Scores(e, set.Includes).Count > 0)).ToList();
        foreach (var set in sets)
            foreach (var engine in engines)
                if (Scores(engine, set.Includes).Count > 0) groups.Add(Stats(engine, set));

        md.AppendLine("# Dhun Bench v2 results");
        md.AppendLine();
        md.AppendLine(Inv, $"Run `{paths.RunName}`, report written {DateTimeOffset.Now:yyyy-MM-dd HH:mm zzz}. {results.Count} transcripts of {manifest.Items.Count} clips. Method and datasets: docs/bench.md.");
        md.AppendLine();
        md.AppendLine("Engines:");
        md.AppendLine();
        foreach (var engine in engines)
            md.AppendLine(Inv, $"- **{engine}**: {engineNames.GetValueOrDefault(engine, engine)}");
        md.AppendLine();

        // Headline: WER everywhere, then the dictation details.
        md.AppendLine("## Word error rate (lower is better), with 95% bootstrap interval");
        md.AppendLine();
        md.Append("| Engine |");
        foreach (var set in sets.Where(s => s.Kind != "negatives")) md.Append(Inv, $" {set.Title} |");
        md.AppendLine(" No speech: hallucinated (pasted) |");
        md.Append("|---|");
        foreach (var _ in sets.Where(s => s.Kind != "negatives")) md.Append("---|");
        md.AppendLine("---|");
        foreach (var engine in engines)
        {
            md.Append(Inv, $"| {engine} |");
            foreach (var set in sets.Where(s => s.Kind != "negatives"))
            {
                var g = groups.FirstOrDefault(x => x.Engine == engine && x.Set == set.Key);
                var size = manifest.Items.Count(set.Includes);
                var partial = g is not null && g.Clips < size ? string.Create(Inv, $", only {g.Clips} of {size} clips") : "";
                md.Append(g is null ? " |" : string.Create(Inv, $" {Pct(g.Wer)} ({Pct(g.WerLow)}-{Pct(g.WerHigh)}{partial}) |"));
            }
            var neg = groups.FirstOrDefault(x => x.Engine == engine && x.Set == "negatives");
            md.AppendLine(neg is null ? " |" : string.Create(Inv, $" {neg.Hallucinations}/{neg.Trials} ({neg.PastedHallucinations}/{neg.Trials}) |"));
        }
        md.AppendLine();

        foreach (var set in sets)
        {
            md.AppendLine(Inv, $"## {set.Title}");
            md.AppendLine();
            var rows = groups.Where(g => g.Set == set.Key).ToList();
            var setItems = manifest.Items.Where(set.Includes).ToList();
            md.AppendLine(Inv, $"{setItems.Count} clips, {setItems.Sum(i => i.Seconds) / 60:F1} min of audio. Engines that ran fewer clips (free-tier quota) are scored on the clips they ran.");
            md.AppendLine();
            if (set.Kind == "negatives")
            {
                md.AppendLine("| Engine | Trials | Any words (hallucination) | 95% CI | Pasted by Dhun's gate | Wait p50 / p95 | Cost per hour |");
                md.AppendLine("|---|---|---|---|---|---|---|");
                foreach (var g in rows)
                {
                    var (lo, hi) = BenchStats.Wilson(g.Hallucinations, g.Trials - g.Failures);
                    md.AppendLine(Inv, $"| {g.Engine} | {g.Trials} | {g.Hallucinations} ({Pct((double)g.Hallucinations / Math.Max(1, g.Trials - g.Failures))}) | {Pct(lo)}-{Pct(hi)} | {g.PastedHallucinations} | {Secs(g.LatencyP50)} / {Secs(g.LatencyP95)} | {Money(g.CostPerHour, g.Engine)} |");
                }
                md.AppendLine();
                AppendNegativeKinds(md, engines);
                continue;
            }

            var isDictation = set.Kind is "dictation" or "noisy";
            md.Append("| Engine | Clips x runs | WER (95% CI) |");
            if (isDictation) md.Append(" Strict WER | Words heard (lenient) | Entities exact | Corrections |");
            md.AppendLine(" Content words lost | Dropped phrases | Added phrases | Held back by gate | Failed | Wait p50 / p95 | Cost per hour |");
            md.Append("|---|---|---|");
            if (isDictation) md.Append("---|---|---|---|");
            md.AppendLine("---|---|---|---|---|---|---|");
            foreach (var g in rows)
            {
                md.Append(Inv, $"| {g.Engine} | {g.Clips} x {g.Runs} | {Pct(g.Wer)} ({Pct(g.WerLow)}-{Pct(g.WerHigh)}) |");
                if (isDictation)
                    md.Append(Inv, $" {Pct(g.StrictWer)} | {Pct(g.LenientWer)} | {Ratio(g.EntitiesFound, g.EntitiesTotal)} | {g.CorrectionsApplied}/{g.CorrectionsTotal} |");
                var wait = g.RealTimeFactor is { } rtf ? string.Create(Inv, $"{Secs(g.LatencyP50)} / {Secs(g.LatencyP95)} (RTF {rtf:F3})") : $"{Secs(g.LatencyP50)} / {Secs(g.LatencyP95)}";
                md.AppendLine(Inv, $" {Pct(g.ContentDeletionRate)} | {g.DroppedSpans} | {g.AddedSpans} | {g.GateDrops} | {g.Failures}{(g.Retries > 0 ? $" ({g.Retries} retries)" : "")} | {wait} | {Money(g.CostPerHour, g.Engine)} |");
            }
            md.AppendLine();
            AppendSubsets(md, set, engines);
            if (set.Key == "dictation") AppendCategories(md, set, engines);
            AppendPaired(md, set, engines);
        }

        AppendRunToRun(md, engines);
        AppendRequests(md, groups);
        AppendFailures(md, engines);
        AppendNotes(md);
        return md.ToString();
    }

    private void AppendSubsets(StringBuilder md, ReportSet set, List<string> engines)
    {
        var subsets = manifest.Items.Where(set.Includes).Select(i => i.Subset).Distinct().Order().ToList();
        if (subsets.Count < 2) return;
        md.AppendLine("By " + (set.Kind == "noisy" ? "condition" : set.Kind == "dictation" ? "voice" : "subset") + " (WER):");
        md.AppendLine();
        md.Append("| Engine |");
        foreach (var subset in subsets) md.Append(Inv, $" {subset} |");
        md.AppendLine();
        md.Append("|---|");
        foreach (var _ in subsets) md.Append("---|");
        md.AppendLine();
        foreach (var engine in engines)
        {
            var any = false;
            var row = new StringBuilder($"| {engine} |");
            foreach (var subset in subsets)
            {
                var scores = Scores(engine, i => set.Includes(i) && i.Subset == subset);
                any |= scores.Count > 0;
                row.Append(scores.Count == 0 ? " |" : $" {Pct(BenchStats.CorpusWer(scores.Select(s => (s.Score.Errors, s.Score.ReferenceWords)).ToList()))} |");
            }
            if (any) md.AppendLine(row.ToString());
        }
        md.AppendLine();
        if (set.Kind == "noisy")
        {
            // Noise on dictation clips against noise on human speech: different references, so shown apart.
            md.AppendLine("Noisy, by source (WER): dictation clips scored against the clean text, real clips against their transcripts.");
            md.AppendLine();
            md.AppendLine("| Engine | Dictation + noise | Real speech + noise |");
            md.AppendLine("|---|---|---|");
            foreach (var engine in engines)
            {
                var d = Scores(engine, i => set.Includes(i) && i.Category == "dictation");
                var r = Scores(engine, i => set.Includes(i) && i.Category == "real");
                if (d.Count + r.Count == 0) continue;
                md.AppendLine(Inv, $"| {engine} | {Pct(BenchStats.CorpusWer(d.Select(s => (s.Score.Errors, s.Score.ReferenceWords)).ToList()))} | {Pct(BenchStats.CorpusWer(r.Select(s => (s.Score.Errors, s.Score.ReferenceWords)).ToList()))} |");
            }
            md.AppendLine();
        }
    }

    private void AppendCategories(StringBuilder md, ReportSet set, List<string> engines)
    {
        var categories = DictationSet.Cases.Select(c => c.Category).Distinct().ToList();
        md.AppendLine("By category: WER, then entities written exactly.");
        md.AppendLine();
        md.Append("| Engine |");
        foreach (var category in categories) md.Append(Inv, $" {category} |");
        md.AppendLine();
        md.Append("|---|");
        foreach (var _ in categories) md.Append("---|");
        md.AppendLine();
        foreach (var engine in engines)
        {
            var row = new StringBuilder($"| {engine} |");
            var any = false;
            foreach (var category in categories)
            {
                var scores = Scores(engine, i => set.Includes(i) && i.Category == category);
                any |= scores.Count > 0;
                var entities = scores.Sum(s => s.Score.EntitiesTotal);
                row.Append(scores.Count == 0 ? " |" : string.Create(Inv,
                    $" {Pct(BenchStats.CorpusWer(scores.Select(s => (s.Score.Errors, s.Score.ReferenceWords)).ToList()))}{(entities > 0 ? $", {Ratio(scores.Sum(s => s.Score.EntitiesFound), entities)}" : "")} |"));
            }
            if (any) md.AppendLine(row.ToString());
        }
        md.AppendLine();
    }

    private void AppendPaired(StringBuilder md, ReportSet set, List<string> engines)
    {
        var baseline = engines.Contains("live") ? "live" : engines.FirstOrDefault();
        if (baseline is null || engines.Count < 2) return;
        var lines = new List<string>();
        foreach (var engine in engines.Where(e => e != baseline))
        {
            var a = Scores(engine, set.Includes).GroupBy(s => s.Item.Id).ToDictionary(g => g.Key, g => (Errors: g.Sum(s => s.Score.Errors), Words: g.Sum(s => s.Score.ReferenceWords), Runs: g.Count()));
            var b = Scores(baseline, set.Includes).GroupBy(s => s.Item.Id).ToDictionary(g => g.Key, g => (Errors: g.Sum(s => s.Score.Errors), Words: g.Sum(s => s.Score.ReferenceWords), Runs: g.Count()));
            // Per clip, errors per run, so an engine run twice and one run once compare fairly.
            var pairs = a.Keys.Intersect(b.Keys).Select(id =>
            {
                var words = a[id].Words / a[id].Runs;
                return (ErrorsA: (int)Math.Round((double)a[id].Errors / a[id].Runs * 100), ErrorsB: (int)Math.Round((double)b[id].Errors / b[id].Runs * 100), Words: words * 100);
            }).ToList();
            if (pairs.Count == 0) continue;
            var (difference, low, high) = BenchStats.PairedDifference(pairs);
            var verdict = high < 0 ? "better" : low > 0 ? "worse" : "no clear difference";
            lines.Add(string.Create(Inv, $"| {engine} | {Signed(difference)} ({Signed(low)} to {Signed(high)}) | {verdict} |"));
        }
        if (lines.Count == 0) return;
        md.AppendLine(Inv, $"Against {baseline}, same clips (paired bootstrap; negative is fewer errors):");
        md.AppendLine();
        md.AppendLine("| Engine | WER difference (95% CI) | |");
        md.AppendLine("|---|---|---|");
        foreach (var line in lines) md.AppendLine(line);
        md.AppendLine();
    }

    private void AppendNegativeKinds(StringBuilder md, List<string> engines)
    {
        var kinds = manifest.Items.Where(i => i.Set == "negatives").Select(i => i.Subset).Distinct().Order().ToList();
        md.AppendLine("Hallucinations by kind of clip (trials with any words / trials):");
        md.AppendLine();
        md.Append("| Engine |");
        foreach (var kind in kinds) md.Append(Inv, $" {kind} |");
        md.AppendLine();
        md.Append("|---|");
        foreach (var _ in kinds) md.Append("---|");
        md.AppendLine();
        foreach (var engine in engines)
        {
            var scores = Scores(engine, i => i.Set == "negatives", okOnly: true);
            if (scores.Count == 0) continue;
            md.Append(Inv, $"| {engine} |");
            foreach (var kind in kinds)
            {
                var k = scores.Where(s => s.Item.Subset == kind).ToList();
                md.Append(Inv, $" {k.Count(s => s.Score.Hallucinated)}/{k.Count} |");
            }
            md.AppendLine();
        }
        md.AppendLine();
        var invented = results.Where(r => r.Error is null && _items.TryGetValue(r.ClipId, out var i) && i.Set == "negatives" && BenchText.WordCount(r.Text) > 0)
            .GroupBy(r => r.Engine).ToList();
        if (invented.Count > 0)
        {
            md.AppendLine("What was invented:");
            md.AppendLine();
            foreach (var group in invented)
                md.AppendLine(Inv, $"- {group.Key}: {string.Join("; ", group.Take(6).Select(r => $"{r.ClipId.Split('/')[^1]} → \"{Runner.Shorten(r.Text, 60)}\"{(r.Verdict == "Speech" ? " (pasted)" : "")}"))}");
            md.AppendLine();
        }
    }

    private void AppendRunToRun(StringBuilder md, List<string> engines)
    {
        var repeated = engines.Where(e => results.Any(r => r.Engine == e && r.Repeat > 0)).ToList();
        if (repeated.Count == 0) return;
        md.AppendLine("## Run-to-run variance (Gemini samples at its default temperature)");
        md.AppendLine();
        md.AppendLine("The dictation set (Windows voices) twice through each Gemini engine.");
        md.AppendLine();
        md.AppendLine("| Engine | WER run 1 | WER run 2 | Same text both runs | Clips whose errors changed | Entities run 1 / run 2 |");
        md.AppendLine("|---|---|---|---|---|---|");
        var set = Sets[0];
        foreach (var engine in repeated)
        {
            var scores = Scores(engine, set.Includes);
            var run1 = scores.Where(s => s.Result.Repeat == 0).ToDictionary(s => s.Item.Id);
            var run2 = scores.Where(s => s.Result.Repeat == 1).ToDictionary(s => s.Item.Id);
            var both = run1.Keys.Intersect(run2.Keys).ToList();
            if (both.Count == 0) continue;
            var same = both.Count(id => run1[id].Result.Text.Trim() == run2[id].Result.Text.Trim());
            var changed = both.Count(id => run1[id].Score.Errors != run2[id].Score.Errors);
            double Wer(Dictionary<string, Scored> run) => BenchStats.CorpusWer(both.Select(id => (run[id].Score.Errors, run[id].Score.ReferenceWords)).ToList());
            string Ent(Dictionary<string, Scored> run) => Ratio(both.Sum(id => run[id].Score.EntitiesFound), both.Sum(id => run[id].Score.EntitiesTotal));
            md.AppendLine(Inv, $"| {engine} | {Pct(Wer(run1))} | {Pct(Wer(run2))} | {same}/{both.Count} | {changed}/{both.Count} | {Ent(run1)} / {Ent(run2)} |");
        }
        md.AppendLine();
    }

    private static void AppendRequests(StringBuilder md, List<GroupStats> groups)
    {
        var remote = groups.Where(g => !Engines.IsLocal(g.Engine)).ToList();
        if (remote.Count == 0) return;
        md.AppendLine("## Gemini requests and spend");
        md.AppendLine();
        md.AppendLine("Requests per clip (Economy sends the clip early when the speaker pauses; a guess that more speech makes stale is thrown away but still sent), and the estimated spend at paid-tier prices.");
        md.AppendLine();
        md.AppendLine("| Engine | Set | Requests per clip | Retries | Partial answers | Spend (paid-tier prices) |");
        md.AppendLine("|---|---|---|---|---|---|");
        foreach (var g in remote)
            md.AppendLine(Inv, $"| {g.Engine} | {g.Set} | {g.RequestsPerClip:F2} | {g.Retries} | {g.Partial} | ${g.CostUsd:F3} |");
        md.AppendLine();
        md.AppendLine(Inv, $"Total estimated spend: ${remote.Sum(g => g.CostUsd):F2}.");
        md.AppendLine();
    }

    private void AppendFailures(StringBuilder md, List<string> engines)
    {
        md.AppendLine("## Telling failures");
        md.AppendLine();
        md.AppendLine("The worst transcripts per engine (first run), one per script or utterance. All audio is synthetic or from public corpora.");
        md.AppendLine();
        foreach (var engine in engines)
        {
            var scored = Scores(engine, i => i.Set != "negatives").Where(s => s.Result.Repeat == 0).ToList();
            var picked = new List<Scored>();
            var seen = new HashSet<string>();
            foreach (var s in scored.OrderByDescending(s => s.Score.Errors * 2 + (s.Score.DroppedSpan ? 6 : 0) + (s.Score.AddedSpan ? 4 : 0) + (s.Score.EntitiesTotal - s.Score.EntitiesFound) * 2)
                         .ThenByDescending(s => s.Score.Wer))
            {
                if (s.Score.Errors == 0 && s.Score.EntitiesFound == s.Score.EntitiesTotal) break;
                var key = s.Item.BaseId ?? s.Item.Id;
                key = key.StartsWith("dictation/", StringComparison.Ordinal) ? key.Split('/')[^1] : key;
                if (!seen.Add(key)) continue;
                if (picked.Count(p => p.Item.Set == s.Item.Set) >= 4) continue;
                picked.Add(s);
                if (picked.Count >= 8) break;
            }
            if (picked.Count == 0) continue;
            md.AppendLine(Inv, $"### {engine}");
            md.AppendLine();
            foreach (var s in picked)
            {
                var tags = new List<string> { $"{s.Score.Errors} errors / {s.Score.ReferenceWords} words" };
                if (s.Score.DroppedSpan) tags.Add($"dropped {s.Score.LongestDeletionRun} words in a row");
                if (s.Score.AddedSpan) tags.Add($"added {s.Score.LongestInsertionRun} words in a row");
                if (s.Score.EntitiesMissed.Count > 0) tags.Add("missed: " + string.Join(", ", s.Score.EntitiesMissed));
                if (s.Result.Error is not null) tags.Add("failed: " + Runner.Shorten(s.Result.Error, 60));
                md.AppendLine(Inv, $"- `{s.Item.Id}` ({string.Join("; ", tags)})");
                md.AppendLine(Inv, $"  - want: {Runner.Shorten(s.Item.References.FirstOrDefault(), 220)}");
                md.AppendLine(Inv, $"  - got: {Runner.Shorten(s.Result.Error is null ? s.Result.Text : "(no text)", 220)}");
            }
            md.AppendLine();
        }
    }

    private static void AppendNotes(StringBuilder md)
    {
        md.AppendLine("## How to read this");
        md.AppendLine();
        md.AppendLine("- WER: word errors (substitutions, deletions, insertions) over reference words, formatting ignored: case, punctuation, list numbering, \"twenty five\" vs \"25\", \"quill dot com\" vs \"quill.com\". Numbers are compared digit by digit. Dictation clips are scored against the closest acceptable clean text; real speech against its transcript with fillers and repeated words ignored.");
        md.AppendLine("- Strict WER: the same with case and punctuation counted, against the clean text: what you'd fix by hand.");
        md.AppendLine("- Words heard (lenient): the verbatim words accepted too, fillers ignored, so cleanup choices don't count: recognition only.");
        md.AppendLine("- Entities exact: names, emails, domains, numbers, times and list formatting written exactly (an email as `a@b.com`, not \"a at b dot com\").");
        md.AppendLine("- Corrections: self-corrections applied (the retracted word, such as \"Tuesday\" in \"Tuesday, no, Wednesday\", is gone).");
        md.AppendLine("- Content words lost: reference words other than function words that the transcript is missing. Dropped / added phrases: clips with 4 or more words in a row missing / added.");
        md.AppendLine("- Wait: Dhun Live and Economy, from the end of the audio (key up) to the final text, audio streamed at real-time pace; batch, the request time for the finished clip; local, compute time on this PC (RTF = compute time / audio time).");
        md.AppendLine("- Cost per hour of audio: from the tokens Gemini reported (Live reports none: estimated from the audio length at Google's rates). Economy includes an estimate for pause guesses that were sent and thrown away.");
        md.AppendLine("- Failed requests count as empty transcripts. Gemini engines ran the dictation and no-speech sets twice; their dictation and no-speech numbers pool both runs.");
        md.AppendLine("- Pasted: the transcript passes Dhun's paste gate (`SpeechGate`), which holds back short text from audio without clear speech.");
    }

    private static string Pct(double? value) => value is { } v && !double.IsNaN(v) ? (v * 100).ToString("F1", Inv) + "%" : "-";

    private static string Signed(double value) => (value >= 0 ? "+" : "") + (value * 100).ToString("F1", Inv);

    private static string Ratio(int found, int total) => total == 0 ? "-" : string.Create(Inv, $"{(double)found / total * 100:F0}% ({found}/{total})");

    private static string Secs(double seconds) => double.IsNaN(seconds) ? "-" : seconds.ToString(seconds < 10 ? "F2" : "F1", Inv) + " s";

    private static string Money(double perHour, string engine) =>
        Engines.IsLocal(engine) ? "$0 (local)" : "$" + perHour.ToString("F2", Inv);
}
