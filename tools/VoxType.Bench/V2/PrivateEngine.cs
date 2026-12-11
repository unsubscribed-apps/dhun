using System.Diagnostics;
using VoxType.Core.Bench;
using VoxType.Core.Transcription;
using VoxType.Local;

namespace VoxType.Bench.V2;

/// <summary>
/// Dhun Private exactly as the app runs it: <see cref="LocalTranscriptionSession"/> fed in 64 ms chunks at the pace of
/// speech, so phrases are heard and written while the "speaker" talks, then <see cref="ITranscriptionSession.FinishAsync"/>
/// as the key comes up. The wait is what the user sees after release. <see cref="EngineOutput.Requests"/> counts the
/// pieces the check pasted as heard.
/// </summary>
internal sealed class PrivateEngine : IBenchEngine
{
    private const int Chunk = 2048;
    private readonly LocalEngine _engine;

    public PrivateEngine(BenchPaths paths, int threads)
    {
        var parakeet = SherpaEngine.ParakeetFolder(paths, SherpaEngine.ParakeetV2);
        var writer = WriterModel.Find("s1mini")!.PathIn(paths);
        if (!File.Exists(Path.Combine(parakeet, "encoder.int8.onnx")) || !File.Exists(writer))
            throw new FileNotFoundException("Private mode's models are missing. Run: dotnet run --project tools/VoxType.Bench -- v2 prepare --models-only");
        _engine = new LocalEngine(() => parakeet, () => writer, threads);
        _engine.WarmUpAsync().GetAwaiter().GetResult();
    }

    public string Id => "private";

    public string Name => "Dhun Private (Parakeet v2 + S1-mini, grounded and checked, as the app runs it)";

    public string Model => SpeechEngines.Private.Model;

    public bool Remote => false;

    public double EstimatedCostPerHour => 0;

    public async Task<EngineOutput> RunAsync(BenchItem item, byte[] pcm16, CancellationToken ct)
    {
        var session = LocalTranscriptionSession.Start(new TranscriptionOptions { ApiKey = "", Model = SpeechEngines.Private.Model }, _engine);
        if (Environment.GetEnvironmentVariable("DHUN_BENCH_TRACE") == "1") session.Trace += line => BenchV2.Log($"  private {item.Id} {line}");
        try
        {
            var clock = Stopwatch.StartNew();
            for (int offset = 0, k = 1; offset < pcm16.Length; offset += Chunk, k++)
            {
                session.AddAudio(pcm16.AsSpan(offset, Math.Min(Chunk, pcm16.Length - offset)));
                var due = TimeSpan.FromMilliseconds(64.0 * k) - clock.Elapsed;
                if (due > TimeSpan.Zero) await Task.Delay(due, ct);
            }
            var result = await session.FinishAsync(cancellationToken: ct);
            return new EngineOutput
            {
                Text = result.Text,
                RawText = result.RawText,
                LatencyMs = result.FinalizeLatency.TotalMilliseconds,
                Requests = session.PiecesAsHeard,
            };
        }
        catch (TranscriptionException ex) when (ex.Kind == TranscriptionErrorKind.NoSpeech)
        {
            return new EngineOutput();
        }
        catch (TranscriptionException ex)
        {
            return new EngineOutput { Error = ex.Message, ErrorKind = ex.Kind.ToString() };
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    public void Dispose() => _engine.Dispose();
}
