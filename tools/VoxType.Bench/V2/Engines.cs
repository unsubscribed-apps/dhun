using System.Diagnostics;
using SherpaOnnx;
using VoxType.Core.Audio;
using VoxType.Core.Bench;
using VoxType.Core.Transcription;

namespace VoxType.Bench.V2;

/// <summary>What one engine made of one clip.</summary>
internal sealed record EngineOutput
{
    public string Text { get; init; } = "";

    /// <summary>Live's last raw guess, before SMART cleanup.</summary>
    public string? RawText { get; init; }

    /// <summary>
    /// The wait a speaker sees. Dhun engines: from the end of the audio (key released) to the final text.
    /// Batch: request time once the clip is complete. Local: compute time on this machine's CPU.
    /// </summary>
    public double LatencyMs { get; init; }

    public double? ComputeMs { get; init; }

    public int? PromptTokens { get; init; }

    public int? OutputTokens { get; init; }

    public double CostUsd { get; init; }

    /// <summary>generateContent requests the clip took (Economy's pause guesses included); 1 for a Live session.</summary>
    public int Requests { get; init; }

    public bool Partial { get; init; }

    public string? Error { get; init; }

    public string? ErrorKind { get; init; }

    /// <summary>Worth trying again later: rate limits, overload, the network.</summary>
    public bool Transient { get; init; }
}

internal interface IBenchEngine : IDisposable
{
    string Id { get; }

    string Name { get; }

    string Model { get; }

    /// <summary>Calls Gemini: costs money, counts against the concurrency limit, sampled at default temperature.</summary>
    bool Remote { get; }

    /// <summary>Price for the cost estimate before a run, per hour of audio.</summary>
    double EstimatedCostPerHour { get; }

    Task<EngineOutput> RunAsync(BenchItem item, byte[] pcm16, CancellationToken ct);
}

internal static class Engines
{
    /// <summary>What `v2 run` runs when no --engines are given.</summary>
    public static readonly string[] AllIds = ["live", "economy", "transcribe", "parakeet", "whisper", "parakeet-cleanup", "live-verbatim"];

    /// <summary>
    /// More engines, on request. Recognizers: parakeet2 (Parakeet TDT 0.6B v2, English only), parakeet-unified, groq-turbo,
    /// groq-v3. Writers on another engine's saved words, named "words+writer": a local writer from <see cref="WriterModel.All"/>
    /// (parakeet2+s1mini) or gptoss, Groq's gpt-oss-20b (groq-turbo+gptoss). Run the words engine first.
    /// </summary>
    public static readonly string[] MoreIds = ["private", "parakeet2", "parakeet-unified", "groq-turbo", "groq-v3"];

    /// <summary>Engines that call Gemini and need the API key.</summary>
    public static bool NeedsKey(string id) => id is "live" or "economy" or "transcribe" or "parakeet-cleanup" or "live-verbatim";

    /// <summary>Gemini 3 models sample at their default temperature, so they run the dictation and no-speech sets more than once.</summary>
    public static bool Samples(string id) => id is "live" or "economy" or "transcribe";

    /// <summary>Engines that run on this PC only and cost nothing.</summary>
    public static bool IsLocal(string id) =>
        id is "parakeet" or "whisper" or "parakeet2" or "parakeet-unified" or "private"
        || Guarded(id) is { } inner && IsLocal(inner)
        || Guarded(id) is null && Split(id) is { } pair && IsLocal(pair.Words) && WriterModel.Find(pair.Writer) is not null;

    /// <summary>"guard_parakeet2+s1mini": that engine's results behind the deletion check (<see cref="GuardEngine"/>).</summary>
    public static string? Guarded(string id) => id.StartsWith("guard_", StringComparison.Ordinal) ? id["guard_".Length..] : null;

    /// <summary>
    /// Extra configurations, measured to explain the main engines rather than as products: only on the dictation and real
    /// sets, once each.
    /// </summary>
    public static readonly IReadOnlySet<string> ExtraSets = new HashSet<string> { "dictation", "real" };

    public static bool IsExtra(string id) => id is "parakeet-cleanup" or "live-verbatim" || Split(id) is not null || Guarded(id) is not null;

    /// <summary>"parakeet2+s1mini": the words engine and the writer.</summary>
    public static (string Words, string Writer)? Split(string id) =>
        id.IndexOf('+') is var at and > 0 && at < id.Length - 1 ? (id[..at], id[(at + 1)..]) : null;

    /// <summary>Paid tier, per 1M tokens (https://ai.google.dev/gemini-api/docs/pricing, checked 2026-10-17).</summary>
    public const double TranscribeInput = 2.00, TranscribeOutput = 12.00;

    public static IBenchEngine Create(string id, string? apiKey, BenchPaths paths, int threads) => id switch
    {
        "live" => new DhunSessionEngine("live", "Dhun Live", SpeechEngines.Live, Key(apiKey)),
        "economy" => new DhunSessionEngine("economy", "Dhun Economy", SpeechEngines.Economy, Key(apiKey)),
        "live-verbatim" => new DhunSessionEngine("live-verbatim", "Dhun Live, Smart cleanup off (VERBATIM)", SpeechEngines.Live, Key(apiKey), CleanupMode.Verbatim),
        "transcribe" => new GeminiBatchEngine(Key(apiKey)),
        "parakeet" => SherpaEngine.Parakeet(paths, threads),
        "parakeet2" => SherpaEngine.Parakeet(paths, threads, SherpaEngine.ParakeetV2),
        "parakeet-unified" => SherpaEngine.Parakeet(paths, threads, SherpaEngine.ParakeetUnified),
        "private" => new PrivateEngine(paths, threads),
        "whisper" => SherpaEngine.Whisper(paths, threads),
        "parakeet-cleanup" => new LocalCleanupEngine(SherpaEngine.Parakeet(paths, threads), Key(apiKey)),
        // Groq paid prices per hour of audio (https://console.groq.com/docs/speech-to-text, 2026-10-18); the bench uses the free tier.
        "groq-turbo" => new GroqWhisperEngine("groq-turbo", "whisper-large-v3-turbo", 0.04, GroqKey()),
        "groq-v3" => new GroqWhisperEngine("groq-v3", "whisper-large-v3", 0.111, GroqKey()),
        _ when Guarded(id) is { } inner => new GuardEngine(id, inner, Saved(paths, inner)),
        _ when Split(id) is { } pair => CreateWriter(id, pair.Words, pair.Writer, paths, threads),
        _ => throw new ArgumentException($"Unknown engine {id}. Engines: {string.Join(", ", AllIds.Concat(MoreIds))}, or words+writer"),
    };

    private static Dictionary<string, ResultRecord> Saved(BenchPaths paths, string engine)
    {
        var source = new ResultStore(paths.Results).Load(engine).Where(r => r.Key.Repeat == 0).ToDictionary(r => r.Key.Clip, r => r.Value);
        if (source.Count == 0) throw new FileNotFoundException($"No saved results for {engine} in {paths.Results}. Run --engines {engine} first.");
        return source;
    }

    private static IBenchEngine CreateWriter(string id, string words, string writer, BenchPaths paths, int threads)
    {
        var source = Saved(paths, words);
        if (writer == "gptoss") return new GroqCleanupEngine(id, source, words, "openai/gpt-oss-20b", GroqKey());
        var model = WriterModel.Find(writer)
            ?? throw new ArgumentException($"Unknown writer {writer}. Writers: gptoss, {string.Join(", ", WriterModel.All.Select(w => w.Id))}");
        return new LocalWriterEngine(id, source, words, IsLocal(words), model, WriterModel.Grounded(writer), paths, threads);
    }

    private static string GroqKey() =>
        Groq.ApiKey() ?? throw new InvalidOperationException("No Groq API key. Set GROQ_API_KEY (a free key from https://console.groq.com).");

    private static string Key(string? apiKey) =>
        apiKey ?? throw new InvalidOperationException("No Gemini API key. Set GEMINI_API_KEY or save one in Dhun settings.");

    public static bool IsTransient(TranscriptionException ex) =>
        ex.Kind is TranscriptionErrorKind.Quota or TranscriptionErrorKind.Network or TranscriptionErrorKind.Timeout
        || ex.Message.Contains("overloaded", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("HTTP 50", StringComparison.Ordinal)
        || ex.Message.Contains("UNAVAILABLE", StringComparison.Ordinal);
}

/// <summary>
/// Dhun's own engines, exactly as the app runs them: <see cref="TranscriptionSessions.Start"/> with SMART cleanup and no
/// dictionary, audio fed in 64 ms chunks at the pace of speech (the clock, not a sum of delays, keeps the pace), then
/// <see cref="ITranscriptionSession.FinishAsync"/> as the key comes up.
/// </summary>
internal sealed class DhunSessionEngine(string id, string name, SpeechEngine engine, string apiKey, CleanupMode cleanup = CleanupMode.Smart) : IBenchEngine
{
    private const int Chunk = 2048; // 64 ms of 16 kHz 16-bit mono
    private readonly TranscriptionOptions _options = new() { ApiKey = apiKey, Model = engine.Model, Cleanup = cleanup };
    private readonly long _requestOverhead = ClipProtocol.Request(new TranscriptionOptions { ApiKey = "x", Model = engine.Model }, ClipProtocol.Wav([])).Length;

    public string Id => id;

    public string Name => name;

    public string Model => engine.Model;

    public bool Remote => true;

    public double EstimatedCostPerHour => engine.TypicalCostPerMinute * 60 * (engine.LiveText ? 1 : 1.4); // Economy: short clips and guesses cost more

    public async Task<EngineOutput> RunAsync(BenchItem item, byte[] pcm16, CancellationToken ct)
    {
        using var requests = RequestTap.Begin();
        var session = TranscriptionSessions.Start(_options);
        var finish = new Stopwatch();
        try
        {
            var clock = Stopwatch.StartNew();
            for (int offset = 0, k = 1; offset < pcm16.Length; offset += Chunk, k++)
            {
                session.AddAudio(pcm16.AsSpan(offset, Math.Min(Chunk, pcm16.Length - offset)));
                var due = TimeSpan.FromMilliseconds(64.0 * k) - clock.Elapsed;
                if (due > TimeSpan.Zero) await Task.Delay(due, ct);
            }
            finish.Start();
            var result = await session.FinishAsync(cancellationToken: ct);
            var bodies = requests.Bodies;
            var cost = engine.EstimateCost(result.AudioDuration, result.PromptTokens, result.OutputTokens) + WastedGuesses(bodies);
            return new EngineOutput
            {
                Text = result.Text,
                RawText = result.RawText,
                LatencyMs = result.FinalizeLatency.TotalMilliseconds,
                PromptTokens = result.PromptTokens,
                OutputTokens = result.OutputTokens,
                CostUsd = cost,
                Requests = engine.LiveText ? 1 : bodies.Count,
                Partial = result.IsPartial,
            };
        }
        catch (TranscriptionException ex) when (ex.Kind == TranscriptionErrorKind.NoSpeech)
        {
            // Nothing came back (or, on Economy, nothing was worth sending): the right answer for silence, a miss for speech.
            var bodies = requests.Bodies;
            var sent = engine.LiveText ? TimeSpan.FromSeconds(BenchAudio.Seconds(pcm16)) : TimeSpan.Zero;
            var cost = engine.LiveText ? engine.EstimateCost(sent, null, 0) : WastedGuesses(bodies, all: true);
            return new EngineOutput { LatencyMs = finish.Elapsed.TotalMilliseconds, CostUsd = cost, Requests = engine.LiveText ? 1 : bodies.Count };
        }
        catch (TranscriptionException ex)
        {
            return new EngineOutput { Error = ex.Message, ErrorKind = ex.Kind.ToString(), Transient = Engines.IsTransient(ex), Requests = requests.Bodies.Count };
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    // Pause guesses that were sent and then not used still cost their audio and instructions (an estimate: Google
    // doesn't say whether a cancelled request is billed, so this assumes it is). Output tokens of a dropped guess are not counted.
    private double WastedGuesses(IReadOnlyList<long> bodies, bool all = false)
    {
        if (engine.LiveText) return 0;
        var wasted = all ? bodies : bodies.Take(Math.Max(0, bodies.Count - 1));
        double cost = 0;
        foreach (var bytes in wasted)
        {
            var audioSeconds = Math.Max(0, bytes - _requestOverhead) * 3.0 / 4 / (LiveProtocol.SampleRate * 2);
            cost += (audioSeconds * 25 + engine.PromptTokens) * engine.InputPerMillion / 1_000_000;
        }
        return cost;
    }

    public void Dispose()
    {
    }
}

/// <summary>Google's batch transcription model, one request per finished clip (see <see cref="BenchGemini"/>).</summary>
internal sealed class GeminiBatchEngine(string apiKey) : IBenchEngine
{
    private readonly TranscriptionOptions _options = new() { ApiKey = apiKey, Model = TranscriptionOptions.TranscribeModel, Cleanup = CleanupMode.Smart };

    public string Id => "transcribe";

    public string Name => "Gemini 3.5 Transcribe (batch)";

    public string Model => TranscriptionOptions.TranscribeModel;

    public bool Remote => true;

    public double EstimatedCostPerHour => (1500 * Engines.TranscribeInput + 190 * Engines.TranscribeOutput) / 1_000_000 * 60;

    public async Task<EngineOutput> RunAsync(BenchItem item, byte[] pcm16, CancellationToken ct)
    {
        var audio = TimeSpan.FromSeconds(BenchAudio.Seconds(pcm16));
        var timeout = TimeSpan.FromSeconds(Math.Min(120, 30 + audio.TotalSeconds));
        var result = await BenchGemini.TranscribeAsync(_options, pcm16, timeout, ct);
        var input = result.PromptTokens ?? audio.TotalMinutes * 1500;
        var output = result.OutputTokens ?? audio.TotalMinutes * 190;
        var cost = result.Ok || result.Status == 200 ? (input * Engines.TranscribeInput + output * Engines.TranscribeOutput) / 1_000_000 : 0;
        return new EngineOutput
        {
            Text = result.Text,
            LatencyMs = result.Latency.TotalMilliseconds,
            PromptTokens = result.PromptTokens,
            OutputTokens = result.OutputTokens,
            CostUsd = cost,
            Requests = 1,
            Partial = result.FinishReason is not (null or "STOP"),
            Error = result.Error,
            ErrorKind = result.ErrorKind?.ToString() ?? (result.Status != 200 && result.Error is not null ? $"HTTP {result.Status}" : null),
            Transient = !result.Ok && result.Transient,
        };
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Open models on this PC's CPU through sherpa-onnx: what Handy, OpenWhispr, VoiceInk and Superwhisper-class apps run.
/// The whole clip after release, no cleanup: their text is what those apps paste.
/// </summary>
internal sealed class SherpaEngine : IBenchEngine
{
    private readonly OfflineRecognizer _recognizer;
    private readonly bool _whisper;
    private readonly Lock _gate = new();

    private SherpaEngine(string id, string name, string model, OfflineRecognizerConfig config, bool whisper)
    {
        Id = id;
        Name = name;
        Model = model;
        _whisper = whisper;
        _recognizer = new OfflineRecognizer(config);
    }

    public string Id { get; }

    public string Name { get; }

    public string Model { get; }

    public bool Remote => false;

    public double EstimatedCostPerHour => 0;

    /// <summary>A NeMo transducer from the sherpa-onnx asr-models release, unpacked in its own folder.</summary>
    internal sealed record ParakeetModel(string Id, string Name, string Model, string Folder, string Archive);

    public static readonly ParakeetModel ParakeetV3 = new("parakeet", "Parakeet TDT 0.6B v3 (int8, CPU)", "nvidia/parakeet-tdt-0.6b-v3 (sherpa-onnx int8)",
        "parakeet-tdt-0.6b-v3-int8", "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8");

    public static readonly ParakeetModel ParakeetV2 = new("parakeet2", "Parakeet TDT 0.6B v2, English (int8, CPU)", "nvidia/parakeet-tdt-0.6b-v2 (sherpa-onnx int8)",
        "parakeet-tdt-0.6b-v2-int8", "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8");

    public static readonly ParakeetModel ParakeetUnified = new("parakeet-unified", "Parakeet Unified EN 0.6B (int8, CPU)", "nvidia/parakeet-unified-en-0.6b (sherpa-onnx int8, offline)",
        "parakeet-unified-en-0.6b-int8", "sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-non-streaming");

    public static string ParakeetFolder(BenchPaths paths, ParakeetModel? model = null) =>
        Path.Combine(paths.Models, (model ?? ParakeetV3).Folder, (model ?? ParakeetV3).Archive);

    public static string WhisperFolder(BenchPaths paths) => Path.Combine(paths.Models, "whisper-turbo", "sherpa-onnx-whisper-turbo");

    public static SherpaEngine Parakeet(BenchPaths paths, int threads, ParakeetModel? model = null)
    {
        model ??= ParakeetV3;
        var folder = Require(ParakeetFolder(paths, model), "encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt");
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = BenchAudio.Rate;
        config.FeatConfig.FeatureDim = 128;
        config.ModelConfig.Transducer.Encoder = Path.Combine(folder, "encoder.int8.onnx");
        config.ModelConfig.Transducer.Decoder = Path.Combine(folder, "decoder.int8.onnx");
        config.ModelConfig.Transducer.Joiner = Path.Combine(folder, "joiner.int8.onnx");
        config.ModelConfig.Tokens = Path.Combine(folder, "tokens.txt");
        config.ModelConfig.ModelType = "nemo_transducer";
        config.ModelConfig.NumThreads = threads;
        config.ModelConfig.Provider = "cpu";
        config.DecodingMethod = "greedy_search";
        return new SherpaEngine(model.Id, model.Name, model.Model, config, whisper: false);
    }

    public static SherpaEngine Whisper(BenchPaths paths, int threads)
    {
        var folder = Require(WhisperFolder(paths), "turbo-encoder.int8.onnx", "turbo-decoder.int8.onnx", "turbo-tokens.txt");
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = BenchAudio.Rate;
        config.FeatConfig.FeatureDim = 128;
        config.ModelConfig.Whisper.Encoder = Path.Combine(folder, "turbo-encoder.int8.onnx");
        config.ModelConfig.Whisper.Decoder = Path.Combine(folder, "turbo-decoder.int8.onnx");
        config.ModelConfig.Whisper.Language = "en";
        config.ModelConfig.Whisper.Task = "transcribe";
        config.ModelConfig.Tokens = Path.Combine(folder, "turbo-tokens.txt");
        config.ModelConfig.NumThreads = threads;
        config.ModelConfig.Provider = "cpu";
        config.DecodingMethod = "greedy_search";
        return new SherpaEngine("whisper", "Whisper large-v3-turbo (int8, CPU)", "openai/whisper-large-v3-turbo (sherpa-onnx int8)", config, whisper: true);
    }

    private static string Require(string folder, params string[] files)
    {
        foreach (var file in files)
            if (!File.Exists(Path.Combine(folder, file)))
                throw new FileNotFoundException($"Model file missing: {Path.Combine(folder, file)}. Run: dotnet run --project tools/VoxType.Bench -- v2 prepare --models-only");
        return folder;
    }

    public Task<EngineOutput> RunAsync(BenchItem item, byte[] pcm16, CancellationToken ct) => Task.Run(() =>
    {
        lock (_gate)
        {
            var samples = BenchAudio.ToFloat(pcm16);
            var clock = Stopwatch.StartNew();
            var texts = new List<string>();
            // Whisper reads 30 s at a time; longer clips are cut at the quietest moment, as whisper apps do.
            foreach (var piece in _whisper ? Split(samples, maxSeconds: 28) : [samples])
            {
                using var stream = _recognizer.CreateStream();
                stream.AcceptWaveform(BenchAudio.Rate, piece);
                _recognizer.Decode(stream);
                var text = stream.Result.Text.Trim();
                if (text.Length > 0) texts.Add(text);
            }
            clock.Stop();
            return new EngineOutput
            {
                Text = string.Join(" ", texts),
                LatencyMs = clock.Elapsed.TotalMilliseconds,
                ComputeMs = clock.Elapsed.TotalMilliseconds,
                Requests = 0,
            };
        }
    }, ct);

    /// <summary>Pieces of at most <paramref name="maxSeconds"/>, cut in the quietest 200 ms after the first half of each.</summary>
    internal static List<float[]> Split(float[] samples, double maxSeconds)
    {
        var max = (int)(maxSeconds * BenchAudio.Rate);
        var pieces = new List<float[]>();
        var start = 0;
        while (samples.Length - start > max)
        {
            var from = start + max / 2;
            var to = start + max;
            var window = BenchAudio.Rate / 5;
            var best = to;
            var quietest = double.MaxValue;
            for (var at = from; at + window <= to; at += BenchAudio.Rate / 50)
            {
                double energy = 0;
                for (var i = at; i < at + window; i++) energy += samples[i] * samples[i];
                if (energy < quietest)
                {
                    quietest = energy;
                    best = at + window / 2;
                }
            }
            pieces.Add(samples[start..best]);
            start = best;
        }
        pieces.Add(samples[start..]);
        return pieces;
    }

    public void Dispose() => _recognizer.Dispose();
}

/// <summary>
/// Parakeet on this PC for the words, then a text-only Flash-Lite pass with Economy's cleanup rules
/// (<see cref="BenchGemini.CleanupInstructions"/>): no audio leaves the PC, and the cleanup costs text tokens only.
/// </summary>
internal sealed class LocalCleanupEngine(SherpaEngine local, string apiKey) : IBenchEngine
{
    private readonly TranscriptionOptions _options = new() { ApiKey = apiKey, Model = TranscriptionOptions.FlashLite35Model };

    public string Id => "parakeet-cleanup";

    public string Name => "Parakeet (local) + Flash-Lite text cleanup";

    public string Model => $"{local.Model} + {TranscriptionOptions.FlashLite35Model} (text only)";

    public bool Remote => true;

    // About 250 tokens of words a minute plus the instructions three times a minute in, the cleaned words out.
    public double EstimatedCostPerHour => ((250 + 3 * 450) * SpeechEngines.Economy.InputPerMillion + 250 * SpeechEngines.Economy.OutputPerMillion) / 1_000_000 * 60;

    public async Task<EngineOutput> RunAsync(BenchItem item, byte[] pcm16, CancellationToken ct)
    {
        var words = await local.RunAsync(item, pcm16, ct);
        if (words.Error is not null || words.Text.Trim().Length == 0) return words with { RawText = words.Text };
        var clean = await BenchGemini.CleanupAsync(_options, words.Text, TimeSpan.FromSeconds(30), ct);
        var cost = clean.Ok
            ? ((clean.PromptTokens ?? 0) * SpeechEngines.Economy.InputPerMillion + (clean.OutputTokens ?? 0) * SpeechEngines.Economy.OutputPerMillion) / 1_000_000
            : 0;
        return new EngineOutput
        {
            Text = clean.Text,
            RawText = words.Text,
            LatencyMs = words.LatencyMs + clean.Latency.TotalMilliseconds, // the local words, then the cleanup request
            PromptTokens = clean.PromptTokens,
            OutputTokens = clean.OutputTokens,
            CostUsd = cost,
            Requests = 1,
            Partial = clean.FinishReason is not (null or "STOP"),
            Error = clean.Error,
            ErrorKind = clean.ErrorKind?.ToString(),
            Transient = !clean.Ok && clean.Transient,
        };
    }

    public void Dispose() => local.Dispose();
}

internal static class Gate
{
    /// <summary>What Dhun's paste gate (<see cref="SpeechGate"/>) decides for this audio and text: only Speech is pasted.</summary>
    public static SpeechVerdict Verdict(byte[] pcm16, string text) => SpeechGate.Judge(SpeechDetector.Analyze(pcm16), text);
}
