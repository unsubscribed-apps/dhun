using System.Text;
using LLama;
using LLama.Common;
using LLama.Sampling;
using SherpaOnnx;
using VoxType.Core.Transcription;

namespace VoxType.Local;

/// <summary>
/// The two models Private mode runs on this PC's CPU: Parakeet hears, S1-mini writes. Loaded once (Parakeet takes several
/// seconds the first time, so the app warms it up ahead of the first dictation), run one call at a time since both want
/// every core, and unloaded after a long idle to give the memory back (about 1.5 GB while loaded).
/// </summary>
public sealed class LocalEngine : IDisposable
{
    private static readonly string[] Stops = ["<|im_end|>", "<|endoftext|>", "<|im_start|>"];

    // S1-mini's system prompt and control line, exactly as its model card documents them (https://huggingface.co/superwhisper/s1-mini).
    private const string WriterSystem =
        "You are a text normalizer for speech-to-text transcripts. The input begins with a control line specifying the styling, structure, and context settings; clean the transcript to match those settings and output only the cleaned text.";
    private const string Control = "[Styling: semi-formal] [Structure: prose] [Context: general]";

    private readonly Func<string> _parakeetFolder;
    private readonly Func<string> _writerFile;
    private readonly SemaphoreSlim _loading = new(1, 1);
    private readonly SemaphoreSlim _working = new(1, 1);
    private readonly Timer _idle;
    private OfflineRecognizer? _recognizer;
    private LLamaWeights? _weights;
    private StatelessExecutor? _executor;
    private string[] _pieces = [];
    private HashSet<int> _ends = [];
    private int _stop;
    private bool _disposed;

    public LocalEngine(Func<string> parakeetFolder, Func<string> writerFile, int? threads = null)
    {
        _parakeetFolder = parakeetFolder;
        _writerFile = writerFile;
        Threads = threads ?? Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        _idle = new Timer(_ => Unload(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>The app's engine, on the models <see cref="LocalModels"/> installs.</summary>
    public static LocalEngine Shared { get; } = new(
        () => Path.Combine(LocalModels.Root, LocalModels.Parakeet.Folder),
        () => LocalModels.PathOf(LocalModels.Writer, LocalModels.Writer.Files[0].Name));

    /// <summary>How long the models stay in memory after their last use.</summary>
    public static TimeSpan KeepLoaded { get; set; } = TimeSpan.FromMinutes(30);

    public int Threads { get; }

    public bool Loaded => _recognizer is not null && _executor is not null;

    /// <summary>Load both models now, if they aren't loaded, without waiting for a dictation to need them.</summary>
    public Task WarmUpAsync(CancellationToken cancellationToken = default) => EnsureLoadedAsync(cancellationToken);

    /// <summary>The words in 16 kHz mono audio, punctuated and capitalized the way Parakeet writes them.</summary>
    public async Task<string> HearAsync(float[] samples, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken);
        await _working.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                using var stream = _recognizer!.CreateStream();
                stream.AcceptWaveform(16_000, samples);
                _recognizer.Decode(stream);
                return stream.Result.Text.Trim();
            }, cancellationToken);
        }
        finally
        {
            _working.Release();
            Touch();
        }
    }

    /// <summary>
    /// <paramref name="heard"/> as the speaker meant to type it, written under <see cref="GroundedText"/>: only words that
    /// were said, or <paramref name="terms"/> from the screen and the dictionary, plus digits and formatting.
    /// </summary>
    public async Task<string> WriteAsync(string heard, IReadOnlyList<string> terms, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken);
        await _working.WaitAsync(cancellationToken);
        try
        {
            var prompt = $"<|im_start|>system\n{WriterSystem}<|im_end|>\n<|im_start|>user\n{Control}\n{heard}<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n";
            var promptTokens = _weights!.Tokenize(prompt, false, true, Encoding.UTF8).Length;
            var inference = new InferenceParams
            {
                MaxTokens = (int)(promptTokens * 1.3) + 64, // S1-mini's own ceiling for a cleaned transcript
                AntiPrompts = Stops,
                SamplingPipeline = new GroundedSampler(_pieces, _ends, new GroundedText(heard, terms), _stop),
            };
            var text = new StringBuilder();
            await foreach (var piece in _executor!.InferAsync(prompt, inference, cancellationToken)) text.Append(piece);
            var written = text.ToString();
            foreach (var stop in Stops) written = written.Replace(stop, "", StringComparison.Ordinal);
            return written.Trim();
        }
        finally
        {
            _working.Release();
            Touch();
        }
    }

    /// <summary>Free the models' memory; the next call loads them again.</summary>
    public void Unload()
    {
        _loading.Wait();
        _working.Wait();
        try
        {
            _recognizer?.Dispose();
            _weights?.Dispose();
            _recognizer = null;
            _weights = null;
            _executor = null;
        }
        finally
        {
            _working.Release();
            _loading.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idle.Dispose();
        Unload();
    }

    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (Loaded) return;
        await _loading.WaitAsync(cancellationToken);
        try
        {
            if (Loaded) return;
            await Task.Run(Load, cancellationToken);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or TranscriptionException))
        {
            throw new TranscriptionException($"Private mode couldn't load its models ({ex.GetType().Name}: {ex.Message}). Reinstall them in Settings > Dictation.", TranscriptionErrorKind.Local, ex);
        }
        finally
        {
            _loading.Release();
        }
        Touch();
    }

    private void Load()
    {
        var folder = _parakeetFolder();
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = 16_000;
        config.FeatConfig.FeatureDim = 128;
        config.ModelConfig.Transducer.Encoder = Required(Path.Combine(folder, "encoder.int8.onnx"));
        config.ModelConfig.Transducer.Decoder = Required(Path.Combine(folder, "decoder.int8.onnx"));
        config.ModelConfig.Transducer.Joiner = Required(Path.Combine(folder, "joiner.int8.onnx"));
        config.ModelConfig.Tokens = Required(Path.Combine(folder, "tokens.txt"));
        config.ModelConfig.ModelType = "nemo_transducer";
        config.ModelConfig.NumThreads = Threads;
        config.ModelConfig.Provider = "cpu";
        config.DecodingMethod = "greedy_search";
        var recognizer = new OfflineRecognizer(config);

        // A cleaned chunk is a few sentences: 2,048 tokens of context holds the prompt and the answer with room to spare.
        var parameters = new ModelParams(Required(_writerFile())) { ContextSize = 2048, GpuLayerCount = 0, Threads = Threads, BatchThreads = Threads };
        var weights = LLamaWeights.LoadFromFile(parameters);
        var vocab = weights.NativeHandle.Vocab;
        var pieces = new string[vocab.Count];
        var ends = new HashSet<int>();
        for (var token = 0; token < vocab.Count; token++)
        {
            pieces[token] = vocab.LLamaTokenToString((LLama.Native.LLamaToken)token, true) ?? "";
            if (Stops.Contains(pieces[token])) ends.Add(token);
        }
        foreach (var end in new[] { vocab.EOS, vocab.EOT })
            if (end is { } e) ends.Add((int)e);

        _recognizer = recognizer;
        _weights = weights;
        _pieces = pieces;
        _ends = ends;
        _stop = vocab.EOS is { } eos ? (int)eos : ends.First();
        _executor = new StatelessExecutor(weights, parameters);
    }

    private void Touch()
    {
        if (!_disposed) _idle.Change(KeepLoaded, Timeout.InfiniteTimeSpan);
    }

    private static string Required(string path) =>
        File.Exists(path) ? path : throw new TranscriptionException($"Private mode's model file is missing: {Path.GetFileName(path)}. Download it again in Settings > Dictation.", TranscriptionErrorKind.Local);
}
