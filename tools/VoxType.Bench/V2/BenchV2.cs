using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using VoxType.Core.Bench;
using VoxType.Core.Settings;

namespace VoxType.Bench.V2;

/// <summary>
/// Dhun Bench v2: dictation, real, noisy and no-speech sets through Dhun's engines, Google's batch model and local open
/// models, scored for accuracy, deletions, hallucinations, wait and cost. docs/bench.md has the method.
///
///   dotnet run --project tools/VoxType.Bench -- v2 prepare [--sets dictation,real,noisy,negatives] [--gemini-tts] [--no-models | --models-only]
///   dotnet run --project tools/VoxType.Bench -- v2 run [--engines live,economy,transcribe,parakeet,whisper] [--sets ...]
///       [--name v2] [--repeats 2] [--concurrency 4] [--budget 10] [--limit N] [--threads 8] [--no-gemini-tts] [--force]
///   dotnet run --project tools/VoxType.Bench -- v2 report [--name v2]
///   dotnet run --project tools/VoxType.Bench -- v2 list | canon "some text"
/// Common: --cache DIR (default %LOCALAPPDATA%\Dhun-bench-cache), --results DIR (default .bench-results\NAME).
/// </summary>
internal static class BenchV2
{
    private static readonly object LogGate = new();

    public static async Task<int> MainAsync(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var rest = args.ToList();
        var command = rest.Count > 0 && !rest[0].StartsWith("--", StringComparison.Ordinal) ? rest[0] : "help";
        if (rest.Count > 0 && rest[0] == command) rest.RemoveAt(0);

        var paths = new BenchPaths(Take(rest, "--cache"), Take(rest, "--results"), Take(rest, "--name") ?? "v2");
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Log("stopping after the clips in flight (Ctrl+C again to kill)");
            cancel.Cancel();
        };

        try
        {
            return command switch
            {
                "prepare" => await PrepareAsync(paths, rest, cancel.Token),
                "run" => await RunAsync(paths, rest, cancel.Token),
                "report" => WriteReport(paths),
                "list" => List(),
                "check" => CheckReplay(paths, rest),
                "canon" => Canon(rest),
                _ => Help(),
            };
        }
        catch (OperationCanceledException)
        {
            Log("cancelled; results so far are kept, run the same command to continue");
            return 1;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException or HttpRequestException or InvalidDataException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    private static int Help()
    {
        Console.WriteLine("Dhun Bench v2. Commands: prepare, run, report, list, canon. See docs/bench.md.");
        return 2;
    }

    private static async Task<int> PrepareAsync(BenchPaths paths, List<string> args, CancellationToken ct)
    {
        var sets = Sets(Take(args, "--sets"));
        var modelsOnly = args.Remove("--models-only");
        var noModels = args.Remove("--no-models");
        var geminiTts = args.Remove("--gemini-tts");
        var voices = (Take(args, "--gemini-voices") ?? "Kore,Puck").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var realCount = int.TryParse(Take(args, "--real-count"), out var n) ? n : 100;
        Log($"cache: {paths.Cache}");

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DhunBench/2");
        if (!noModels) await ModelsAsync(paths, http, ct);
        if (modelsOnly) return 0;

        var builder = new DatasetBuilder(paths, http, ApiKey, Log);
        var manifest = await builder.PrepareAsync(new PrepareOptions(sets, realCount, geminiTts, voices), ct);
        foreach (var group in manifest.Items.GroupBy(i => (i.Set, i.Subset)))
            Log($"  {group.Key.Set,-10} {group.Key.Subset,-24} {group.Count(),4} clips {group.Sum(i => i.Seconds) / 60,6:F1} min");
        return 0;
    }

    private static async Task<int> RunAsync(BenchPaths paths, List<string> args, CancellationToken ct)
    {
        var engineIds = (Take(args, "--engines") ?? string.Join(",", Engines.AllIds)).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var sets = Sets(Take(args, "--sets"));
        var repeats = int.TryParse(Take(args, "--repeats"), out var r) ? r : 2;
        var concurrency = Math.Clamp(int.TryParse(Take(args, "--concurrency"), out var c) ? c : 4, 1, 4); // at most 4 Gemini requests in flight
        var budget = double.TryParse(Take(args, "--budget"), NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ? b : 10;
        var limit = int.TryParse(Take(args, "--limit"), out var l) ? l : int.MaxValue;
        var threads = int.TryParse(Take(args, "--threads"), out var t) ? t : 8;
        var only = Take(args, "--only");
        var noGeminiTts = args.Remove("--no-gemini-tts");
        var force = args.Remove("--force");

        if (!File.Exists(paths.Manifest)) throw new FileNotFoundException("No datasets yet. Run: dotnet run --project tools/VoxType.Bench -- v2 prepare");
        var manifest = BenchJson.Read<BenchManifest>(paths.Manifest);
        var items = manifest.Items
            .Where(i => sets.Contains(i.Set))
            .Where(i => !noGeminiTts || !i.Tags.Contains("gemini-tts"))
            .Where(i => only is null || i.Id.Contains(only, StringComparison.OrdinalIgnoreCase))
            .GroupBy(i => i.Set)
            .SelectMany(g => Spread(g.OrderBy(i => i.Id, StringComparer.Ordinal).ToList(), limit))
            .ToList();
        Log($"{items.Count} clips from {string.Join(", ", items.GroupBy(i => i.Set).Select(g => $"{g.Key} {g.Count()}"))}; engines {string.Join(", ", engineIds)}; results in {paths.Results}");

        RequestTap.Install();
        var engines = new List<IBenchEngine>();
        try
        {
            var key = engineIds.Any(Engines.NeedsKey) ? ApiKey() : null;
            foreach (var id in engineIds)
            {
                try
                {
                    var clock = Stopwatch.StartNew();
                    engines.Add(Engines.Create(id, key, paths, threads));
                    if (!engines[^1].Remote) Log($"{id}: model loaded in {clock.Elapsed.TotalSeconds:F1} s ({threads} threads)");
                }
                catch (Exception ex) when (ex is FileNotFoundException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
                {
                    Log($"{id}: can't start ({ex.GetType().Name}: {ex.Message}); continuing without it");
                }
            }
            var store = new ResultStore(paths.Results);
            WriteEngines(paths, engines);
            await new Runner(paths, store, Log).RunAsync(engines, items, new RunOptions(concurrency, budget, repeats, force), ct);
        }
        finally
        {
            foreach (var engine in engines) engine.Dispose();
        }
        return WriteReport(paths);
    }

    private static int WriteReport(BenchPaths paths)
    {
        if (!File.Exists(paths.Manifest)) throw new FileNotFoundException("No manifest; run v2 prepare first.");
        var manifest = BenchJson.Read<BenchManifest>(paths.Manifest);
        var store = new ResultStore(paths.Results);
        var results = store.LoadAll().ToList();
        if (results.Count == 0) throw new InvalidOperationException($"No results in {paths.Results}.");
        var names = File.Exists(Path.Combine(paths.Results, "engines.json"))
            ? BenchJson.Read<Dictionary<string, string>>(Path.Combine(paths.Results, "engines.json"))
            : [];
        var report = new Report(paths, manifest, results, names);
        var markdown = report.Markdown(out var groups);
        File.WriteAllText(Path.Combine(paths.Results, "summary.md"), markdown);
        BenchJson.Write(Path.Combine(paths.Results, "summary.json"), groups);
        Log($"report: {Path.Combine(paths.Results, "summary.md")}");
        return 0;
    }

    private static void WriteEngines(BenchPaths paths, List<IBenchEngine> engines)
    {
        var file = Path.Combine(paths.Results, "engines.json");
        var names = File.Exists(file) ? BenchJson.Read<Dictionary<string, string>>(file) : [];
        foreach (var engine in engines) names[engine.Id] = $"{engine.Name}, `{engine.Model}`";
        BenchJson.Write(file, names);
    }

    /// <summary>
    /// `v2 check [--engine live] [--rescue economy]`: how Live's second-opinion check would have fired on the saved results,
    /// with the rule the app ships (<see cref="VoxType.Core.Transcription.DeletionGuard"/>) and with
    /// <see cref="VoxType.Core.Transcription.WriterCheck"/>, against what really happened: the cleanup dropped a phrase
    /// (4+ reference words in a row) that the raw guess still had. Then what each rescue would have scored where a check
    /// fired: the other engine's saved answer, or the raw guess tidied (instant, no request). No requests are made.
    /// </summary>
    private static int CheckReplay(BenchPaths paths, List<string> args)
    {
        var engine = Take(args, "--engine") ?? "live";
        var rescueEngine = Take(args, "--rescue") ?? "economy";
        var manifest = BenchJson.Read<BenchManifest>(paths.Manifest);
        var items = manifest.Items.ToDictionary(i => i.Id);
        var store = new ResultStore(paths.Results);
        var rescues = store.Load(rescueEngine).Where(r => r.Key.Repeat == 0 && r.Value.Error is null).ToDictionary(r => r.Key.Clip, r => r.Value);
        var rows = store.Load(engine).Values
            .Where(r => r.Repeat == 0 && r.Error is null && !string.IsNullOrWhiteSpace(r.RawText) && items.ContainsKey(r.ClipId))
            .ToList();

        foreach (var group in rows.GroupBy(r => items[r.ClipId].Set).Append(rows.GroupBy(_ => "all").First()))
        {
            int real = 0, oldFires = 0, newFires = 0, oldCaught = 0, newCaught = 0;
            int errorsAsIs = 0, errorsOld = 0, errorsNew = 0, errorsNewTidy = 0, errorsOldTidy = 0, words = 0;
            foreach (var r in group)
            {
                var item = items[r.ClipId];
                var final = item.Score(r.Text);
                var raw = item.Score(r.RawText!);
                var lost = final.LongestDeletionRun >= 4 && raw.LongestDeletionRun < 4;
                var old = VoxType.Core.Transcription.DeletionGuard.MissingRun(r.RawText, r.Text) >= 4;
                var neu = !VoxType.Core.Transcription.WriterCheck.Keeps(r.RawText!, r.Text);
                real += lost ? 1 : 0;
                oldFires += old ? 1 : 0;
                newFires += neu ? 1 : 0;
                oldCaught += old && lost ? 1 : 0;
                newCaught += neu && lost ? 1 : 0;

                // WER with each policy: the rescue's answer where the check fired (when there is one), else Live's.
                var rescue = rescues.TryGetValue(r.ClipId, out var other) ? item.Score(other.Text) : null;
                var tidy = item.Score(VoxType.Core.Transcription.WriterCheck.Tidy(r.RawText!));
                words += final.ReferenceWords;
                errorsAsIs += final.Errors;
                errorsOld += old && rescue is not null ? rescue.Errors : final.Errors;
                errorsNew += neu && rescue is not null ? rescue.Errors : final.Errors;
                errorsNewTidy += neu ? tidy.Errors : final.Errors;
                errorsOldTidy += old ? tidy.Errors : final.Errors;
            }
            Console.WriteLine($"{group.Key,-10} {group.Count(),4} clips | real drops {real,3} | shipped rule fires {oldFires,3}, catches {oldCaught,3} | " +
                $"new rule fires {newFires,3}, catches {newCaught,3} | WER: no check {Pct(errorsAsIs, words)}, shipped+{rescueEngine} {Pct(errorsOld, words)}, " +
                $"new+{rescueEngine} {Pct(errorsNew, words)}, new+raw tidied {Pct(errorsNewTidy, words)}, shipped+raw tidied {Pct(errorsOldTidy, words)}");
        }
        return 0;

        static string Pct(int errors, int words) => words == 0 ? "-" : $"{100.0 * errors / words:F1}%";
    }

    private static int List()
    {
        foreach (var c in DictationSet.Cases) Console.WriteLine($"{c.Id}\t{c.Spoken}");
        return 0;
    }

    private static int Canon(List<string> args)
    {
        var text = string.Join(' ', args);
        Console.WriteLine("dictation: " + string.Join(' ', BenchText.Canonical(text)));
        Console.WriteLine("verbatim:  " + string.Join(' ', BenchText.Canonical(text, CanonicalOptions.Verbatim)));
        Console.WriteLine("strict:    " + string.Join(" | ", BenchText.StrictTokens(text)));
        return 0;
    }

    // ---------------------------------------------------------------- models

    private sealed record ModelArchive(string Folder, string Name, string? Sha256, string[] Files);

    private static readonly ModelArchive[] ModelArchives =
    [
        new("parakeet-tdt-0.6b-v3-int8", "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8", "5793d0fd397c5778d2cf2126994d58e9d56b1be7c04d13c7a15bb1b4eafb16bf",
            ["encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt"]),
        // Digests from the GitHub release's asset list (2026-10-19).
        new("parakeet-tdt-0.6b-v2-int8", "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8", "157c157bc51155e03e37d2466522a3a737dd9c72bb25f36eb18912964161e1ad",
            ["encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt"]),
        new("parakeet-unified-en-0.6b-int8", "sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-non-streaming", "99f63605b3a85a54c250c0869670a687b7d6598a47bf2421515e1f839a76e150",
            ["encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt"]),
        // No digest is published for this older release asset; its size is checked instead (563,790,207 bytes).
        new("whisper-turbo", "sherpa-onnx-whisper-turbo", null, ["turbo-encoder.int8.onnx", "turbo-decoder.int8.onnx", "turbo-tokens.txt"]),
    ];

    /// <summary>
    /// The official sherpa-onnx model archives (GitHub release asr-models): ONNX weights and token lists only. Each goes in
    /// its own folder and is unpacked with Windows' own tar; nothing in them is executed.
    /// </summary>
    private static async Task ModelsAsync(BenchPaths paths, HttpClient http, CancellationToken ct)
    {
        foreach (var model in ModelArchives)
        {
            var folder = Path.Combine(paths.Models, model.Folder);
            var unpacked = Path.Combine(folder, model.Name);
            if (model.Files.All(f => File.Exists(Path.Combine(unpacked, f))))
            {
                Log($"model {model.Name}: ready");
                continue;
            }
            Directory.CreateDirectory(folder);
            var archive = Path.Combine(folder, model.Name + ".tar.bz2");
            if (!File.Exists(archive))
            {
                var url = $"https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/{model.Name}.tar.bz2";
                Log($"model {model.Name}: downloading {url}");
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                await using (var file = File.Create(archive + ".partial"))
                    await response.Content.CopyToAsync(file, ct);
                File.Move(archive + ".partial", archive);
            }
            if (model.Sha256 is { } expected)
            {
                await using var stream = File.OpenRead(archive);
                var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
                if (actual != expected) throw new InvalidDataException($"{archive}: SHA-256 {actual}, expected {expected}. Delete it and try again.");
            }
            var tar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe");
            var start = new ProcessStartInfo(tar) { UseShellExecute = false };
            foreach (var arg in new[] { "-xjf", archive, "-C", folder }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0 || !model.Files.All(f => File.Exists(Path.Combine(unpacked, f))))
                throw new InvalidDataException($"Unpacking {archive} failed.");
            Log($"model {model.Name}: ready");
        }

        // Writer models: one GGUF file each from Hugging Face, checked against the digest the Hub lists for it.
        foreach (var writer in WriterModel.All)
        {
            var file = writer.PathIn(paths);
            if (File.Exists(file))
            {
                Log($"writer {writer.Id}: ready");
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            Log($"writer {writer.Id}: downloading {writer.Url}");
            using (var response = await http.GetAsync(writer.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var partial = File.Create(file + ".partial");
                await response.Content.CopyToAsync(partial, ct);
            }
            await using (var stream = File.OpenRead(file + ".partial"))
            {
                var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
                if (actual != writer.Sha256) throw new InvalidDataException($"{file}: SHA-256 {actual}, expected {writer.Sha256}.");
            }
            File.Move(file + ".partial", file);
            Log($"writer {writer.Id}: ready ({writer.License})");
        }
    }

    // ---------------------------------------------------------------- helpers

    private static string? ApiKey() => SettingsStore.ResolveApiKey(new SettingsStore().Load());

    private static IReadOnlySet<string> Sets(string? list)
    {
        var sets = (list ?? string.Join(",", DatasetBuilder.AllSets)).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        foreach (var set in sets)
            if (!DatasetBuilder.AllSets.Contains(set)) throw new InvalidOperationException($"Unknown set {set}. Sets: {string.Join(", ", DatasetBuilder.AllSets)}");
        return sets;
    }

    // An even spread of at most `limit` items, for quick runs that still cover every voice and category.
    private static IEnumerable<BenchItem> Spread(List<BenchItem> items, int limit)
    {
        if (items.Count <= limit) return items;
        return Enumerable.Range(0, limit).Select(i => items[(int)((long)i * items.Count / limit)]);
    }

    private static string? Take(List<string> args, string name)
    {
        var at = args.IndexOf(name);
        if (at < 0 || at + 1 >= args.Count) return null;
        var value = args[at + 1];
        args.RemoveRange(at, 2);
        return value;
    }

    public static void Log(string message)
    {
        lock (LogGate) Console.WriteLine($"{DateTime.Now:HH:mm:ss} {message}");
    }
}
