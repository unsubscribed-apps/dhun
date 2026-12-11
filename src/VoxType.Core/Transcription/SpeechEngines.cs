namespace VoxType.Core.Transcription;

/// <summary>
/// A model Dhun offers in Settings, with Google's paid-tier prices per million tokens
/// (https://ai.google.dev/gemini-api/docs/pricing, checked 2026-10-13). docs/cost.md has the details.
/// </summary>
/// <param name="InputPerMillion">Audio and text in. Prompted models also pay for their instructions on every dictation.</param>
/// <param name="PromptTokens">Instruction tokens sent with every dictation (measured; 0 for transcription models).</param>
public sealed record SpeechEngine(
    string Model, string Name, string Summary, double InputPerMillion, double OutputPerMillion, int PromptTokens = 0)
{
    private const double AudioTokensPerMinute = 1500; // Google bills audio at 25 tokens a second
    private const double TextTokensPerMinute = 190; // the written text of a minute of normal speech
    private const double DictationsPerMinute = 3; // a typical dictation is about 20 seconds

    /// <summary>Words show while you talk: Live's as they come, the local engine's a phrase at a time.</summary>
    public bool LiveText => TranscriptionSessions.IsLive(Model) || IsLocal;

    /// <summary>Runs on this PC: nothing is sent anywhere, no key, no cost.</summary>
    public bool IsLocal => TranscriptionSessions.IsLocal(Model);

    public double TypicalCostPerMinute =>
        ((AudioTokensPerMinute + PromptTokens * DictationsPerMinute) * InputPerMillion + TextTokensPerMinute * OutputPerMillion) / 1_000_000;

    /// <summary>From the tokens Gemini reported when it reported them, else from the length of the audio.</summary>
    public double EstimateCost(TimeSpan audio, int? promptTokens, int? outputTokens) =>
        ((promptTokens ?? audio.TotalMinutes * AudioTokensPerMinute + PromptTokens) * InputPerMillion
         + (outputTokens ?? audio.TotalMinutes * TextTokensPerMinute) * OutputPerMillion) / 1_000_000;
}

public static class SpeechEngines
{
    public static readonly SpeechEngine Live = new(
        TranscriptionOptions.DefaultModel, "Live", "Words appear while you talk.", InputPerMillion: 3.50, OutputPerMillion: 21.00);

    public static readonly SpeechEngine Economy = new(
        TranscriptionOptions.FlashLite35Model, "Economy", "Gemini Flash-Lite writes it up when you let go.",
        InputPerMillion: 0.30, OutputPerMillion: 2.50, PromptTokens: 375);

    /// <summary>
    /// Parakeet TDT 0.6B v2 hears, S1-mini writes, both on this PC's CPU (Dhun Bench v2, 2026-10-19: 1.9% on dictation
    /// against Live's 2.2%, docs/bench.md).
    /// </summary>
    public static readonly SpeechEngine Private = new(
        TranscriptionSessions.LocalPrefix + "parakeet-tdt-0.6b-v2+s1-mini", "Private", "Runs on this PC. Nothing leaves it, and it's free.",
        InputPerMillion: 0, OutputPerMillion: 0);

    /// <summary>Settings offers these, in this order.</summary>
    public static IReadOnlyList<SpeechEngine> All { get; } = [Live, Economy, Private];

    /// <summary>The engine for a model id. A model typed into settings.json by hand is priced like Live, the dearest.</summary>
    public static SpeechEngine For(string model) =>
        All.FirstOrDefault(engine => Same(engine.Model, model))
        ?? new SpeechEngine(model, model.Trim().Split('/')[^1], "A model set in settings.json.", Live.InputPerMillion, Live.OutputPerMillion);

    private static bool Same(string a, string b) =>
        TranscriptionSessions.IsLocal(a) || TranscriptionSessions.IsLocal(b)
            ? string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)
            : string.Equals(ClipProtocol.ModelPath(a), ClipProtocol.ModelPath(b), StringComparison.OrdinalIgnoreCase);
}
