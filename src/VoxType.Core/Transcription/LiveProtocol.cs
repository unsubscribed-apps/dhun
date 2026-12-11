using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using VoxType.Core.Context;

namespace VoxType.Core.Transcription;

/// <summary>What one server message told us. Fields are null or false when absent.</summary>
public sealed record ServerEvent
{
    public bool SetupComplete { get; init; }

    /// <summary>Live guess for the segment in progress.</summary>
    public string? InterimText { get; init; }

    /// <summary>Confirmed text for a segment (cleaned up in SMART mode).</summary>
    public string? FinalText { get; init; }

    public string? LanguageCode { get; init; }

    public bool TurnComplete { get; init; }

    /// <summary>Gemini is done with the turn. After activityEnd it arrives right behind the final text.</summary>
    public bool GenerationComplete { get; init; }

    /// <summary>The server's end-of-speech marker. With push-to-talk it follows our activityEnd, even when nothing was said.</summary>
    public bool ActivityEnded { get; init; }

    public TimeSpan? GoAwayIn { get; init; }

    public int? PromptTokens { get; init; }

    public string? Error { get; init; }
}

/// <summary>
/// Message shapes for the Gemini Live API (see docs/gemini-live.md).
/// Pure functions, so they are unit-tested without a network.
/// </summary>
public static class LiveProtocol
{
    public const int SampleRate = 16_000;
    public const string AudioMimeType = "audio/pcm;rate=16000";

    public const string ActivityStart = """{"realtimeInput":{"activityStart":{}}}""";
    public const string ActivityEnd = """{"realtimeInput":{"activityEnd":{}}}""";

    /// <param name="hints">Names on screen and past fixes join the dictionary as vocabulary. Live takes no prompt, so styles happen later.</param>
    public static string Setup(TranscriptionOptions options, SessionHints? hints = null)
    {
        var transcription = new JsonObject
        {
            ["languageCodes"] = ToJsonArray(options.LanguageCodes),
            ["mode"] = options.Cleanup == CleanupMode.Smart ? "SMART" : "VERBATIM",
        };
        var vocabulary = ClipProtocol.Vocabulary(options, hints);
        if (vocabulary.Count > 0)
            transcription["customVocabulary"] = ToJsonArray(vocabulary);

        var message = new JsonObject
        {
            ["setup"] = new JsonObject
            {
                ["model"] = options.Model,
                ["generationConfig"] = new JsonObject { ["responseModalities"] = ToJsonArray(["TEXT"]) },
                ["inputAudioTranscription"] = transcription,
                // Push-to-talk: we mark the start and end of speech ourselves.
                ["realtimeInputConfig"] = new JsonObject
                {
                    ["automaticActivityDetection"] = new JsonObject { ["disabled"] = true },
                },
            },
        };
        return message.ToJsonString();
    }

    private const string AudioPrefix = "{\"realtimeInput\":{\"audio\":{\"data\":\"";
    private const string AudioSuffix = "\",\"mimeType\":\"" + AudioMimeType + "\"}}}";

    public static string Audio(ReadOnlySpan<byte> pcm16) =>
        string.Concat(AudioPrefix, Convert.ToBase64String(pcm16), AudioSuffix);

    public static ServerEvent Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var result = new ServerEvent();

        if (root.TryGetProperty("setupComplete", out _))
            result = result with { SetupComplete = true };

        if (root.TryGetProperty("serverContent", out var content))
        {
            if (content.TryGetProperty("interimInputTranscription", out var interim))
                result = result with { InterimText = TextOf(interim) };

            if (content.TryGetProperty("inputTranscription", out var final))
            {
                result = result with { FinalText = TextOf(final) };
                if (final.TryGetProperty("languageCode", out var language))
                    result = result with { LanguageCode = language.GetString() };
            }

            if (content.TryGetProperty("turnComplete", out var turnComplete) && turnComplete.ValueKind == JsonValueKind.True)
                result = result with { TurnComplete = true };

            if (content.TryGetProperty("generationComplete", out var generationComplete) && generationComplete.ValueKind == JsonValueKind.True)
                result = result with { GenerationComplete = true };
        }

        if (root.TryGetProperty("voiceActivity", out var voice)
            && voice.TryGetProperty("type", out var voiceType)
            && voiceType.GetString() == "ACTIVITY_END")
            result = result with { ActivityEnded = true };

        if (root.TryGetProperty("goAway", out var goAway) && goAway.TryGetProperty("timeLeft", out var timeLeft))
            result = result with { GoAwayIn = ParseDuration(timeLeft.GetString()) };

        if (root.TryGetProperty("usageMetadata", out var usage)
            && usage.TryGetProperty("promptTokenCount", out var promptTokens)
            && promptTokens.TryGetInt32(out var tokens))
            result = result with { PromptTokens = tokens };

        if (root.TryGetProperty("error", out var error))
        {
            var detail = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message)
                ? message.GetString()
                : error.ToString();
            result = result with { Error = detail };
        }

        return result;
    }

    /// <summary>Protobuf JSON durations look like "12.5s".</summary>
    internal static TimeSpan? ParseDuration(string? value) =>
        value is { Length: > 1 } && value.EndsWith('s')
        && double.TryParse(value.AsSpan(0, value.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private static string? TextOf(JsonElement transcription) =>
        transcription.TryGetProperty("text", out var text) ? text.GetString() : null;

    private static JsonArray ToJsonArray(IEnumerable<string> items) =>
        new(items.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray());
}
