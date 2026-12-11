using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using VoxType.Core.Context;
using VoxType.Core.Settings;
using VoxType.Core.Transcription;

// Probe: send a WAV file to Gemini and print everything that comes back.
// Checks the speech pipeline without a microphone, hotkey or UI.
//
//   dotnet run --project tools/VoxType.Probe -- samples/hello.wav [--model <id>] [--raw] [--verbatim] [--fast] [--vocab "Term A,Term B"]
//       [--screen "text near the cursor"] [--style casual|lowercase|prompt] [--hold-ms 900]
//   dotnet run --project tools/VoxType.Probe -- --test-key [--model <id>]
//   dotnet run --project tools/VoxType.Probe -- --list-models
//
// Live models ("-live") stream at real-time speed and print live text; other models get the whole clip after the audio ends.

Console.OutputEncoding = Encoding.UTF8;

var rest = args.ToList();
var raw = rest.Remove("--raw");
var verbatim = rest.Remove("--verbatim");
var fast = rest.Remove("--fast");
var testKey = rest.Remove("--test-key");
var listModels = rest.Remove("--list-models");
var model = TakeValue(rest, "--model") ?? TranscriptionOptions.DefaultModel;
var vocabulary = TakeValue(rest, "--vocab")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
var screen = TakeValue(rest, "--screen"); // text "on screen near the cursor", for spelling hints
var style = Enum.TryParse<WritingStyle>(TakeValue(rest, "--style"), ignoreCase: true, out var picked) ? picked : WritingStyle.Formal;
var holdMs = int.TryParse(TakeValue(rest, "--hold-ms"), out var hold) ? hold : 0; // silence after the speech, before release

var apiKey = SettingsStore.ResolveApiKey(new SettingsStore().Load());
if (apiKey is null)
{
    Console.Error.WriteLine("No Gemini API key. Set GEMINI_API_KEY or save one in Dhun settings.");
    return 2;
}

var hints = new SessionHints { Style = style, ScreenTerms = ScreenTerms.Extract(screen) };
if (hints.ScreenTerms.Count > 0) Console.WriteLine($"screen hints: {string.Join(", ", hints.ScreenTerms)}");
var options = new TranscriptionOptions
{
    ApiKey = apiKey,
    Model = ClipProtocol.ModelPath(model),
    Cleanup = verbatim ? CleanupMode.Verbatim : CleanupMode.Smart,
    CustomVocabulary = vocabulary,
    Hints = Task.FromResult(hints),
};

if (listModels) return await ListModelsAsync(options);

if (testKey)
{
    try
    {
        await TranscriptionSessions.TestAsync(options);
        Console.WriteLine($"Key works with {options.Model}.");
        return 0;
    }
    catch (TranscriptionException ex)
    {
        Console.Error.WriteLine($"Key test failed ({ex.Kind}): {ex.Message}");
        return 1;
    }
}

if (rest.Count != 1)
{
    Console.Error.WriteLine("Usage: VoxType.Probe <file.wav> [--model id] [--raw] [--verbatim] [--fast] [--vocab \"A,B\"] | --test-key [--model id] | --list-models");
    return 2;
}

var pcm = Wav.ReadPcm16Mono16k(rest[0]);
var clock = Stopwatch.StartNew();
await using var session = TranscriptionSessions.Start(options);
if (session is LiveTranscriptionSession live)
{
    if (raw) live.RawMessage += json => Console.WriteLine($"[{clock.ElapsedMilliseconds,6} ms] <- {Shorten(json)}");
    _ = live.Ready.ContinueWith(
        t => Console.WriteLine($"[{clock.ElapsedMilliseconds,6} ms] {(t.IsCompletedSuccessfully ? "setup complete" : "setup failed")}"),
        TaskScheduler.Default);
}
session.TranscriptChanged += text => Console.WriteLine($"[{clock.ElapsedMilliseconds,6} ms] live: {text}");

const int chunkBytes = 2048; // 64 ms of audio
for (var offset = 0; offset < pcm.Length; offset += chunkBytes)
{
    session.AddAudio(pcm.AsSpan(offset, Math.Min(chunkBytes, pcm.Length - offset)));
    if (!fast) await Task.Delay(64);
}
// Holding the key in silence after speaking, as people do before letting go.
var silence = new byte[chunkBytes];
for (var held = 0; held < holdMs; held += 64)
{
    session.AddAudio(silence);
    await Task.Delay(64);
}
Console.WriteLine($"[{clock.ElapsedMilliseconds,6} ms] audio done ({pcm.Length / 32000.0:F1}s{(holdMs > 0 ? $" + {holdMs} ms held" : "")}), finishing with {options.Model}");

try
{
    var result = await session.FinishAsync();
    var engine = SpeechEngines.For(options.Model);
    var cost = engine.EstimateCost(result.AudioDuration, result.PromptTokens, result.OutputTokens);
    Console.WriteLine();
    Console.WriteLine($"FINAL{(result.IsPartial ? " (partial)" : "")}: {result.Text}");
    if (style == WritingStyle.Prompt)
    {
        var watch = Stopwatch.StartNew();
        var prompt = await TextRewriter.RewriteAsync(options, TextRewriter.PromptInstruction, result.Text, TimeSpan.FromSeconds(8));
        Console.WriteLine($"PROMPT ({watch.ElapsedMilliseconds} ms): {prompt}");
    }
    else if (style is WritingStyle.Casual or WritingStyle.Lowercase)
    {
        Console.WriteLine($"STYLED: {StyleRules.Apply(result.Text, style, vocabulary)}");
    }
    Console.WriteLine($"audio {result.AudioDuration.TotalSeconds:F1}s · finalize {result.FinalizeLatency.TotalMilliseconds:F0} ms · " +
                      $"prompt tokens {result.PromptTokens?.ToString() ?? "n/a"} · output tokens {result.OutputTokens?.ToString() ?? "n/a"} · " +
                      $"est. ${cost:F5} (${cost / result.AudioDuration.TotalMinutes:F4}/min)");
    return 0;
}
catch (TranscriptionException ex)
{
    Console.Error.WriteLine($"FAILED ({ex.Kind}): {ex.Message}");
    return 1;
}

// Names only: which Gemini models this key can call with generateContent or the Live API.
static async Task<int> ListModelsAsync(TranscriptionOptions options)
{
    using var http = new HttpClient();
    using var request = new HttpRequestMessage(HttpMethod.Get, $"{options.RestEndpoint}/models?pageSize=1000");
    request.Headers.Add("x-goog-api-key", options.ApiKey);
    using var response = await http.SendAsync(request);
    var body = await response.Content.ReadAsStringAsync();
    if (!response.IsSuccessStatusCode)
    {
        Console.Error.WriteLine($"List failed (HTTP {(int)response.StatusCode}): {ClipProtocol.ParseError(body)?.Message}");
        return 1;
    }

    using var document = JsonDocument.Parse(body);
    foreach (var item in document.RootElement.GetProperty("models").EnumerateArray())
    {
        var name = item.GetProperty("name").GetString() ?? "";
        if (!name.Contains("gemini", StringComparison.OrdinalIgnoreCase)) continue;
        var methods = item.TryGetProperty("supportedGenerationMethods", out var list)
            ? string.Join(", ", list.EnumerateArray().Select(m => m.GetString()))
            : "";
        Console.WriteLine($"{name,-50} {methods}");
    }
    return 0;
}

static string? TakeValue(List<string> list, string name)
{
    var index = list.IndexOf(name);
    if (index < 0 || index + 1 >= list.Count) return null;
    var value = list[index + 1];
    list.RemoveRange(index, 2);
    return value;
}

static string Shorten(string json)
{
    var oneLine = json.ReplaceLineEndings(" ");
    return oneLine.Length <= 600 ? oneLine : oneLine[..600] + "…";
}
