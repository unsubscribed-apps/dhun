using System.Diagnostics;
using System.Text;
using LLama;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;
using VoxType.Core.Bench;
using VoxType.Core.Transcription;

namespace VoxType.Bench.V2;

/// <summary>A small model on this PC that turns spoken words into written text, and how to ask it.</summary>
internal sealed record WriterModel(string Id, string Name, string File, string Url, string Sha256, Func<string, string> Prompt, string License)
{
    private const string Think = "<|im_start|>assistant\n<think>\n\n</think>\n\n"; // Qwen3 with thinking off

    private static string Chat(string system, string user) =>
        $"<|im_start|>system\n{system}<|im_end|>\n<|im_start|>user\n{user}<|im_end|>\n{Think}";

    public static readonly WriterModel[] All =
    [
        // https://huggingface.co/superwhisper/s1-mini: system prompt and control line exactly as documented.
        new("s1mini", "S1-mini by Superwhisper", "s1-mini-q4_k_m.gguf",
            "https://huggingface.co/superwhisper/s1-mini-GGUF/resolve/main/s1-mini-q4_k_m.gguf",
            "3b41ebe2502cbd03e811d5d16b022f5ab551eda58d62597d152f89535003c634",
            raw => Chat("You are a text normalizer for speech-to-text transcripts. The input begins with a control line specifying the styling, structure, and context settings; clean the transcript to match those settings and output only the cleaned text.",
                $"[Styling: semi-formal] [Structure: prose] [Context: general]\n{raw}"),
            "Apache-2.0 + naming clause"),
        // https://huggingface.co/spokenly/cleanup-1: "key: value" lines, then "out:" (its chat_template.jinja).
        new("spokenly", "Spokenly Cleanup 1", "cleanup-1-q8_0.gguf",
            "https://huggingface.co/spokenly/cleanup-1-gguf/resolve/main/cleanup-1-q8_0.gguf",
            "66509e0fe1578d2ac4b0773c79a6c83e8d6f218618dfe11e4532beacd999b6e8",
            raw => $"text: {raw}\nout:",
            "Apache-2.0"),
        // Plain Qwen3 with Economy's cleanup rules: what a prompt alone gets from a small model.
        new("qwen3", "Qwen3-0.6B, prompted", "Qwen3-0.6B-Q8_0.gguf",
            "https://huggingface.co/Qwen/Qwen3-0.6B-GGUF/resolve/main/Qwen3-0.6B-Q8_0.gguf",
            "9465e63a22add5354d9bb4b99e90117043c7124007664907259bd16d043bb031",
            raw => Chat(BenchGemini.CleanupInstructions, raw),
            "Apache-2.0"),
        new("qwen3-1.7b", "Qwen3-1.7B, prompted", "Qwen3-1.7B-Q8_0.gguf",
            "https://huggingface.co/Qwen/Qwen3-1.7B-GGUF/resolve/main/Qwen3-1.7B-Q8_0.gguf",
            "061b54daade076b5d3362dac252678d17da8c68f07560be70818cace6590cb1a",
            raw => Chat(BenchGemini.CleanupInstructions, raw),
            "Apache-2.0"),
    ];

    /// <summary>A writer id, with "-g" for grounded decoding (<see cref="GroundedSampler"/>).</summary>
    public static WriterModel? Find(string id) => All.FirstOrDefault(w => w.Id == (Grounded(id) ? id[..^2] : id));

    public static bool Grounded(string id) => id.EndsWith("-g", StringComparison.Ordinal);

    public string PathIn(BenchPaths paths) => Path.Combine(paths.Models, "writers", File);
}

/// <summary>
/// Another engine's words (read from its results, so the recognizer runs once) through a local writer model on the CPU,
/// greedy, through llama.cpp. The wait is the recognizer's compute plus the writer's, both after release: what an app
/// that cleans only at the end would show. Cleaning phrase by phrase while the speaker talks would hide most of it.
/// </summary>
internal sealed class LocalWriterEngine : IBenchEngine
{
    private static readonly string[] Stops = ["<|im_end|>", "<|endoftext|>", "<|im_start|>"];
    private readonly IReadOnlyDictionary<string, ResultRecord> _source;
    private readonly string _sourceName;
    private readonly WriterModel _writer;
    private readonly LLamaWeights _weights;
    private readonly StatelessExecutor _executor;

    private readonly bool _grounded;
    private readonly string[] _pieces = [];
    private readonly HashSet<int> _ends = [];

    public LocalWriterEngine(string id, IReadOnlyDictionary<string, ResultRecord> source, string sourceName, bool sourceLocal, WriterModel writer, bool grounded, BenchPaths paths, int threads)
    {
        Id = id;
        _source = source;
        _sourceName = sourceName;
        _writer = writer;
        _grounded = grounded;
        SourceLocal = sourceLocal;
        var file = writer.PathIn(paths);
        if (!System.IO.File.Exists(file))
            throw new FileNotFoundException($"Writer model missing: {file}. Run: dotnet run --project tools/VoxType.Bench -- v2 prepare --models-only");
        var parameters = new ModelParams(file) { ContextSize = 4096, GpuLayerCount = 0, Threads = threads, BatchThreads = threads };
        _weights = LLamaWeights.LoadFromFile(parameters);
        _executor = new StatelessExecutor(_weights, parameters);
        if (!grounded) return;
        var vocab = _weights.NativeHandle.Vocab;
        _pieces = new string[vocab.Count];
        for (var token = 0; token < vocab.Count; token++)
        {
            _pieces[token] = vocab.LLamaTokenToString((LLamaToken)token, true) ?? "";
            if (Stops.Contains(_pieces[token])) _ends.Add(token);
        }
        foreach (var end in new[] { vocab.EOS, vocab.EOT })
            if (end is { } e) _ends.Add((int)e);
    }

    public string Id { get; }

    /// <summary>True when the words came from this PC too: nothing left it.</summary>
    public bool SourceLocal { get; }

    public string Name => $"{_sourceName} + {_writer.Name} (local writer{(_grounded ? ", grounded" : "")})";

    public string Model => $"{_sourceName} + {_writer.File}";

    public bool Remote => false;

    public double EstimatedCostPerHour => 0;

    public Task<EngineOutput> RunAsync(BenchItem item, byte[] pcm16, CancellationToken ct) => Task.Run(async () =>
    {
        if (!_source.TryGetValue(item.Id, out var words) || words.Error is not null)
            return new EngineOutput { Error = "no source transcript for this clip", ErrorKind = "NoSource" };
        var raw = words.Text.Trim();
        if (raw.Length == 0) return new EngineOutput { RawText = "", LatencyMs = words.LatencyMs };

        var prompt = _writer.Prompt(raw);
        var promptTokens = _weights.Tokenize(prompt, false, true, Encoding.UTF8).Length;
        var inference = new InferenceParams
        {
            MaxTokens = (int)(promptTokens * 1.3) + 64,
            AntiPrompts = Stops,
            SamplingPipeline = _grounded ? new VoxType.Local.GroundedSampler(_pieces, _ends, new GroundedText(raw), _weights.NativeHandle.Vocab.EOS is { } eos ? (int)eos : _ends.First()) : new GreedySamplingPipeline(),
        };
        var text = new StringBuilder();
        var outputTokens = 0;
        var clock = Stopwatch.StartNew();
        await foreach (var piece in _executor.InferAsync(prompt, inference, ct))
        {
            text.Append(piece);
            outputTokens++;
        }
        clock.Stop();
        var written = text.ToString();
        foreach (var stop in Stops) written = written.Replace(stop, "", StringComparison.Ordinal);
        return new EngineOutput
        {
            Text = written.Trim(),
            RawText = raw,
            LatencyMs = (words.ComputeMs ?? words.LatencyMs) + clock.Elapsed.TotalMilliseconds,
            ComputeMs = clock.Elapsed.TotalMilliseconds,
            PromptTokens = promptTokens,
            OutputTokens = outputTokens,
            Requests = 0,
        };
    }, ct);

    public void Dispose() => _weights.Dispose();
}
