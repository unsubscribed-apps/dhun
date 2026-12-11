using System.Text;
using VoxType.Core.Context;

namespace VoxType.Core.Transcription;

public enum CleanupMode
{
    /// <summary>Drops filler words and self-corrections and formats the text (Gemini "SMART" mode).</summary>
    Smart,

    /// <summary>Word-for-word transcript.</summary>
    Verbatim,
}

public sealed record TranscriptionOptions
{
    /// <summary>Streams over the Live WebSocket and shows words while you talk. Model ids ending in "-live" take this path.</summary>
    public const string DefaultModel = "models/gemini-3.5-transcribe-live";

    /// <summary>The same transcription model for whole clips: SMART cleanup and custom vocabulary, final text only.</summary>
    public const string TranscribeModel = "models/gemini-3.5-transcribe";

    /// <summary>Cheapest audio-capable model: one clip per dictation, cleaned up by a prompt. Google limits 2.5 models to keys that used them before.</summary>
    public const string FlashLite25Model = "models/gemini-2.5-flash-lite";

    /// <summary>Current Flash-Lite: same audio price as 2.5, dearer output, thinking cannot be fully turned off.</summary>
    public const string FlashLite35Model = "models/gemini-3.5-flash-lite";

    public const string DefaultEndpoint =
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

    /// <summary>Base URL for REST calls (clip transcription, model metadata).</summary>
    public const string DefaultRestEndpoint = "https://generativelanguage.googleapis.com/v1beta";

    public required string ApiKey { get; init; }

    public string Model { get; init; } = DefaultModel;

    public string Endpoint { get; init; } = DefaultEndpoint;

    public string RestEndpoint { get; init; } = DefaultRestEndpoint;

    /// <summary>
    /// Sampling temperature for prompted clip models. Null uses Dhun's pick per model family: 0 for Gemini 2.x,
    /// the model default for Gemini 3 and later (Google warns that lower values can make them loop).
    /// </summary>
    public double? Temperature { get; init; }

    public CleanupMode Cleanup { get; init; } = CleanupMode.Smart;

    /// <summary>BCP-47 hints such as "en-US". Empty means automatic language detection.</summary>
    public IReadOnlyList<string> LanguageCodes { get; init; } = [];

    /// <summary>Names and terms to favor. Google suggests about 100 for best results.</summary>
    public IReadOnlyList<string> CustomVocabulary { get; init; } = [];

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Names on screen, past fixes and the app's style, gathered while the key goes down. Sessions use whatever is ready
    /// when they need it (Live: before its setup message; clips: when the request is built), and never wait long for it.
    /// </summary>
    public Task<SessionHints>? Hints { get; init; }

    /// <summary>The hints, if they are ready within <paramref name="wait"/>; nothing otherwise.</summary>
    public async Task<SessionHints> HintsAsync(TimeSpan wait)
    {
        if (Hints is null) return SessionHints.None;
        try
        {
            return await Hints.WaitAsync(wait).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return SessionHints.None; // late or failed: dictate without them
        }
    }

    // Keep the API key out of ToString(), logs and debugger displays.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Model = {Model}, Cleanup = {Cleanup}, Languages = {LanguageCodes.Count}, Vocabulary = {CustomVocabulary.Count}, Temperature = {Temperature}");
        return true;
    }
}
