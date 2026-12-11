namespace VoxType.Core.Bench;

/// <summary>One clip of Dhun Bench v2, with where it came from and what a perfect engine writes for it.</summary>
public sealed record BenchItem
{
    /// <summary>Unique and stable, e.g. "dictation/sapi-zira/names-anya" or "real/librispeech/3538-142836-0012".</summary>
    public required string Id { get; init; }

    /// <summary>dictation, real, noisy or negatives.</summary>
    public required string Set { get; init; }

    /// <summary>The voice, corpus or noise condition within the set, for breakdowns ("tts-sapi-zira", "edacc", "babble-5db").</summary>
    public required string Subset { get; init; }

    public required ScoringMode Scoring { get; init; }

    /// <summary>16 kHz mono 16-bit WAV, relative to the dataset folder.</summary>
    public required string Audio { get; init; }

    public double Seconds { get; init; }

    /// <summary>Dictation category, accent, or kind of noise.</summary>
    public string Category { get; init; } = "";

    /// <summary>Where the audio came from: a dataset row, a voice, the clips it was mixed from.</summary>
    public string Source { get; init; } = "";

    public string License { get; init; } = "";

    public string? Speaker { get; init; }

    /// <summary>Acceptable transcripts (see <see cref="ScoringMode"/>); empty for no-speech clips.</summary>
    public IReadOnlyList<string> References { get; init; } = [];

    public string? Verbatim { get; init; }

    public IReadOnlyList<BenchEntity> Entities { get; init; } = [];

    public IReadOnlyList<string> Forbidden { get; init; } = [];

    /// <summary>Flags for filtering: "gemini-tts" marks audio from Google's own voices (scored apart: Gemini on Gemini is biased).</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>For a noisy clip: the clean clip it was made from.</summary>
    public string? BaseId { get; init; }

    public ClipScore Score(string hypothesis) => BenchScoring.Score(Scoring, References, hypothesis, Verbatim, Entities, Forbidden);
}

/// <param name="Name">Short name used in subsets.</param>
/// <param name="Revision">Dataset revision the rows came from, when the source has one.</param>
public sealed record DatasetSource(string Name, string Description, string Url, string License, string? Revision = null);

public sealed record BenchManifest(DateTimeOffset Created, IReadOnlyList<DatasetSource> Sources, IReadOnlyList<BenchItem> Items);
