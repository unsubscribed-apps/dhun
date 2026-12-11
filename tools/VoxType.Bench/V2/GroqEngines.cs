using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using VoxType.Core.Bench;
using VoxType.Core.Transcription;

namespace VoxType.Bench.V2;

/// <summary>
/// Groq's hosted Whisper (https://console.groq.com/docs/speech-to-text, read 2026-10-18): the whole clip in one request
/// once the key is released, like an Economy without pause guesses. Segments Whisper itself marks as no speech
/// (no_speech_prob over 0.6 with avg_logprob under -1, Whisper's own rule) are dropped, against "Thank you." from silence;
/// <see cref="EngineOutput.RawText"/> keeps every segment.
/// </summary>
internal sealed class GroqWhisperEngine(string id, string model, double pricePerHour, string apiKey) : IBenchEngine, IDisposable
{
    private const string Endpoint = "https://api.groq.com/openai/v1/audio/transcriptions";
    private readonly HttpClient _http = Groq.Client(apiKey);

    public string Id => id;

    public string Name => $"Groq {model} (no cleanup)";

    public string Model => model;

    public bool Remote => true;

    // Each request is billed at 10 s at least.
    public double EstimatedCostPerHour => pricePerHour * 1.3;

    public async Task<EngineOutput> RunAsync(BenchItem item, byte[] pcm16, CancellationToken ct)
    {
        var seconds = BenchAudio.Seconds(pcm16);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(ClipProtocol.Wav(pcm16));
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "clip.wav");
        form.Add(new StringContent(model), "model");
        form.Add(new StringContent("verbose_json"), "response_format");
        form.Add(new StringContent("en"), "language");
        form.Add(new StringContent("0"), "temperature");

        await Groq.PaceAsync(model, Math.Max(10, seconds), ct);
        var clock = Stopwatch.StartNew();
        using var response = await _http.PostAsync(Endpoint, form, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        clock.Stop();
        if (Groq.Failure(response, body) is { } failure) return failure;

        using var json = JsonDocument.Parse(body);
        var all = new StringBuilder();
        var kept = new StringBuilder();
        if (json.RootElement.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
        {
            foreach (var segment in segments.EnumerateArray())
            {
                var text = segment.GetProperty("text").GetString() ?? "";
                all.Append(text);
                var noSpeech = segment.TryGetProperty("no_speech_prob", out var n) ? n.GetDouble() : 0;
                var logProb = segment.TryGetProperty("avg_logprob", out var l) ? l.GetDouble() : 0;
                if (!(noSpeech > 0.6 && logProb < -1.0)) kept.Append(text);
            }
        }
        else
        {
            var text = json.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            all.Append(text);
            kept.Append(text);
        }
        return new EngineOutput
        {
            Text = kept.ToString().Trim(),
            RawText = all.ToString().Trim(),
            LatencyMs = clock.Elapsed.TotalMilliseconds,
            CostUsd = Math.Max(10, seconds) / 3600 * pricePerHour,
            Requests = 1,
        };
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// Words from another engine's results, then a text-only pass with Economy's cleanup rules
/// (<see cref="BenchGemini.CleanupInstructions"/>) through a Groq-hosted open model: a free cloud pipeline with no Google in it.
/// </summary>
internal sealed class GroqCleanupEngine(string id, IReadOnlyDictionary<string, ResultRecord> source, string sourceName, string model, string apiKey)
    : IBenchEngine, IDisposable
{
    private const string Endpoint = "https://api.groq.com/openai/v1/chat/completions";
    private readonly HttpClient _http = Groq.Client(apiKey);

    public string Id => id;

    public string Name => $"{sourceName} + {model} text cleanup (Groq)";

    public string Model => $"{sourceName} + {model}";

    public bool Remote => true;

    public double EstimatedCostPerHour => 0.05;

    public async Task<EngineOutput> RunAsync(BenchItem item, byte[] pcm16, CancellationToken ct)
    {
        if (!source.TryGetValue(item.Id, out var words) || words.Error is not null)
            return new EngineOutput { Error = "no source transcript for this clip", ErrorKind = "NoSource" };
        if (words.Text.Trim().Length == 0) return new EngineOutput { RawText = "", LatencyMs = words.LatencyMs };

        var request = new
        {
            model,
            messages = new object[]
            {
                new { role = "system", content = BenchGemini.CleanupInstructions },
                new { role = "user", content = words.Text },
            },
            reasoning_effort = "low",
            include_reasoning = false,
            max_completion_tokens = 2048,
        };
        await Groq.PaceAsync(model, 0, ct);
        var clock = Stopwatch.StartNew();
        using var response = await _http.PostAsync(Endpoint, new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json"), ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        clock.Stop();
        if (Groq.Failure(response, body) is { } failure) return failure with { RawText = words.Text };

        using var json = JsonDocument.Parse(body);
        var choice = json.RootElement.GetProperty("choices")[0];
        var text = choice.GetProperty("message").TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
        var usage = json.RootElement.TryGetProperty("usage", out var u) ? u : default;
        return new EngineOutput
        {
            Text = text.Trim(),
            RawText = words.Text,
            LatencyMs = words.LatencyMs + clock.Elapsed.TotalMilliseconds,
            PromptTokens = usage.ValueKind == JsonValueKind.Object ? usage.GetProperty("prompt_tokens").GetInt32() : null,
            OutputTokens = usage.ValueKind == JsonValueKind.Object ? usage.GetProperty("completion_tokens").GetInt32() : null,
            Requests = 1,
            Partial = choice.TryGetProperty("finish_reason", out var f) && f.GetString() is not (null or "stop"),
        };
    }

    public void Dispose() => _http.Dispose();
}

internal static class Groq
{
    /// <summary>The key from GROQ_API_KEY (this process, else the user's saved environment). Never printed.</summary>
    public static string? ApiKey() =>
        Environment.GetEnvironmentVariable("GROQ_API_KEY") is { Length: > 0 } key ? key
        : Environment.GetEnvironmentVariable("GROQ_API_KEY", EnvironmentVariableTarget.User) is { Length: > 0 } saved ? saved
        : null;

    // When each model may take its next request. The free tier allows 20 requests a minute per speech model and 7,200
    // billed audio seconds an hour; the chat models 8,000 tokens a minute, about 10 cleanup requests
    // (https://console.groq.com/docs/rate-limits). Requests are spaced to stay under these, so the runner's quota logic
    // only sees a 429 when a daily limit is really used up.
    private static readonly Dictionary<string, DateTime> NextStart = [];
    private static readonly Lock PaceGate = new();

    public static async Task PaceAsync(string model, double billedAudioSeconds, CancellationToken ct)
    {
        var gap = TimeSpan.FromSeconds(Math.Max(model.StartsWith("whisper", StringComparison.Ordinal) ? 3.2 : 6.5, billedAudioSeconds * 3600 / 7000));
        DateTime start;
        lock (PaceGate)
        {
            var now = DateTime.UtcNow;
            start = NextStart.TryGetValue(model, out var next) && next > now ? next : now;
            NextStart[model] = start + gap;
        }
        var wait = start - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
    }

    public static HttpClient Client(string apiKey)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DhunBench/2");
        return http;
    }

    /// <summary>
    /// A failed request as the runner understands it: 429 is a quota error with Groq's retry-after spelled the way
    /// <see cref="Runner.RetryAfter"/> reads Google's ("retry in 37s"), so a used-up daily limit stops the engine.
    /// </summary>
    public static EngineOutput? Failure(HttpResponseMessage response, string body)
    {
        if (response.IsSuccessStatusCode) return null;
        var status = (int)response.StatusCode;
        var message = Runner.Shorten(body, 400);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var wait = response.Headers.RetryAfter?.Delta?.TotalSeconds
                ?? (double.TryParse(response.Headers.TryGetValues("retry-after", out var values) ? values.FirstOrDefault() : null,
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 10);
            return new EngineOutput { Error = $"HTTP 429: {message}; retry in {wait.ToString("F1", CultureInfo.InvariantCulture)}s", ErrorKind = "Quota", Transient = true };
        }
        return new EngineOutput { Error = $"HTTP {status}: {message}", ErrorKind = $"HTTP {status}", Transient = status >= 500 };
    }
}
