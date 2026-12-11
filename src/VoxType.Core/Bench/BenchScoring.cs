using System.Text.RegularExpressions;

namespace VoxType.Core.Bench;

public enum EditOp { Match, Substitute, Delete, Insert }

/// <summary>One step of an alignment: the reference and hypothesis positions it covers (-1 where it has none).</summary>
public readonly record struct AlignmentStep(EditOp Op, int Reference, int Hypothesis);

/// <summary>A minimum-edit alignment of two token lists.</summary>
public sealed record Alignment(int Matches, int Substitutions, int Deletions, int Insertions, IReadOnlyList<AlignmentStep> Steps)
{
    public int Errors => Substitutions + Deletions + Insertions;

    public int ReferenceLength => Matches + Substitutions + Deletions;

    /// <summary>Errors per reference token; an empty reference scores 0 for an empty hypothesis, else 1.</summary>
    public double ErrorRate => ReferenceLength == 0 ? (Insertions == 0 ? 0 : 1) : (double)Errors / ReferenceLength;

    /// <summary>The longest run of reference tokens missing in a row: a dropped phrase or sentence.</summary>
    public int LongestRun(EditOp op)
    {
        int longest = 0, run = 0;
        foreach (var step in Steps)
        {
            if (step.Op == op) longest = Math.Max(longest, ++run);
            else if (step.Op != (op == EditOp.Delete ? EditOp.Insert : EditOp.Delete)) run = 0; // the other side's gaps don't break a run
        }
        return longest;
    }
}

public static class WordAligner
{
    /// <summary>Levenshtein alignment over tokens. Ties prefer a substitution, then a deletion, over an insertion.</summary>
    public static Alignment Align(IReadOnlyList<string> reference, IReadOnlyList<string> hypothesis)
    {
        int n = reference.Count, m = hypothesis.Count;
        var cost = new int[n + 1, m + 1];
        for (var i = 0; i <= n; i++) cost[i, 0] = i;
        for (var j = 0; j <= m; j++) cost[0, j] = j;
        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var diagonal = cost[i - 1, j - 1] + (reference[i - 1] == hypothesis[j - 1] ? 0 : 1);
                cost[i, j] = Math.Min(diagonal, Math.Min(cost[i - 1, j] + 1, cost[i, j - 1] + 1));
            }
        }

        var steps = new List<AlignmentStep>(n + m);
        int matches = 0, substitutions = 0, deletions = 0, insertions = 0;
        int a = n, b = m;
        while (a > 0 || b > 0)
        {
            if (a > 0 && b > 0 && cost[a, b] == cost[a - 1, b - 1] + (reference[a - 1] == hypothesis[b - 1] ? 0 : 1))
            {
                var same = reference[a - 1] == hypothesis[b - 1];
                steps.Add(new(same ? EditOp.Match : EditOp.Substitute, a - 1, b - 1));
                if (same) matches++;
                else substitutions++;
                a--;
                b--;
            }
            else if (a > 0 && cost[a, b] == cost[a - 1, b] + 1)
            {
                steps.Add(new(EditOp.Delete, a - 1, -1));
                deletions++;
                a--;
            }
            else
            {
                steps.Add(new(EditOp.Insert, -1, b - 1));
                insertions++;
                b--;
            }
        }
        steps.Reverse();
        return new Alignment(matches, substitutions, deletions, insertions, steps);
    }
}

public enum EntityKind
{
    /// <summary>One of the forms appears as written (case-insensitive, on word boundaries).</summary>
    Text,

    /// <summary>The digits appear in order once everything else is ignored: a phone number in any grouping.</summary>
    Digits,

    /// <summary>A numbered list with this many items ("1." ... "n.").</summary>
    NumberedList,
}

/// <param name="Label">What is checked, for reports.</param>
/// <param name="Forms">Accepted ways of writing it. All must be the exact entity: "priya@quill.com", never "priya at quill dot com".</param>
public sealed record BenchEntity(string Label, IReadOnlyList<string> Forms, EntityKind Kind = EntityKind.Text)
{
    public static BenchEntity Of(string form, params string[] alternatives) => new(form, [form, .. alternatives]);

    public static BenchEntity DigitsOf(string label, string digits) => new(label, [digits], EntityKind.Digits);

    public static BenchEntity List(int items) => new($"numbered list of {items}", [items.ToString(System.Globalization.CultureInfo.InvariantCulture)], EntityKind.NumberedList);
}

public enum ScoringMode
{
    /// <summary>Against the intended clean text (several acceptable versions), with entities and retracted words checked.</summary>
    Dictation,

    /// <summary>Against a word-for-word transcript of human speech: fillers and stutters don't count.</summary>
    Verbatim,

    /// <summary>No speech: the right answer is nothing.</summary>
    Negative,
}

/// <summary>Everything Dhun Bench v2 measures for one transcript of one clip.</summary>
public sealed record ClipScore
{
    /// <summary>Canonical tokens in the reference the transcript is closest to.</summary>
    public int ReferenceWords { get; init; }

    public int Substitutions { get; init; }

    public int Deletions { get; init; }

    public int Insertions { get; init; }

    public int Errors => Substitutions + Deletions + Insertions;

    public double Wer => ReferenceWords == 0 ? (Insertions == 0 ? 0 : 1) : (double)Errors / ReferenceWords;

    /// <summary>Case- and punctuation-sensitive tokens in the closest clean reference (dictation only; 0 otherwise).</summary>
    public int StrictReferenceTokens { get; init; }

    public int StrictErrors { get; init; }

    /// <summary>Errors when the verbatim words are accepted too, fillers and stutters ignored: recognition, not cleanup.</summary>
    public int LenientReferenceWords { get; init; }

    public int LenientErrors { get; init; }

    /// <summary>Reference words that carry meaning (not "the", "and", "to"...).</summary>
    public int ContentWords { get; init; }

    /// <summary>Content words the alignment says are missing from the transcript.</summary>
    public int ContentDeleted { get; init; }

    /// <summary>Most reference words missing in a row.</summary>
    public int LongestDeletionRun { get; init; }

    /// <summary>Most words added in a row: an answered question, an invented sentence.</summary>
    public int LongestInsertionRun { get; init; }

    public int EntitiesTotal { get; init; }

    public int EntitiesFound { get; init; }

    public IReadOnlyList<string> EntitiesMissed { get; init; } = [];

    /// <summary>1 when the case has a spoken self-correction; the retracted words must not appear.</summary>
    public int CorrectionsTotal { get; init; }

    /// <summary>Self-corrections applied: none of the retracted words came out.</summary>
    public int CorrectionsApplied { get; init; }

    /// <summary>Words in the transcript, canonical.</summary>
    public int HypothesisWords { get; init; }

    /// <summary>For no-speech clips: any words at all.</summary>
    public bool Hallucinated { get; init; }

    /// <summary>A phrase of at least <see cref="BenchScoring.SpanWords"/> reference words is missing.</summary>
    public bool DroppedSpan => LongestDeletionRun >= BenchScoring.SpanWords;

    /// <summary>A phrase of at least <see cref="BenchScoring.SpanWords"/> words was added.</summary>
    public bool AddedSpan => LongestInsertionRun >= BenchScoring.SpanWords;
}

public static partial class BenchScoring
{
    /// <summary>Four or more words in a row missing (or added) is a phrase, not a misheard word.</summary>
    public const int SpanWords = 4;

    /// <param name="references">Acceptable outputs. Dictation: the clean text, in any of its acceptable forms. Verbatim: the transcript.</param>
    /// <param name="verbatim">Dictation only: what was literally said, accepted by the lenient score.</param>
    public static ClipScore Score(
        ScoringMode mode,
        IReadOnlyList<string> references,
        string hypothesis,
        string? verbatim = null,
        IReadOnlyList<BenchEntity>? entities = null,
        IReadOnlyList<string>? forbidden = null)
    {
        hypothesis ??= "";
        if (mode == ScoringMode.Negative)
        {
            var words = BenchText.Canonical(hypothesis).Length;
            return new ClipScore { HypothesisWords = words, Hallucinated = words > 0 };
        }

        var options = mode == ScoringMode.Dictation ? CanonicalOptions.Dictation : CanonicalOptions.Verbatim;
        var hypothesisTokens = BenchText.Canonical(hypothesis, options);
        var best = Best(references.Select(reference => BenchText.Canonical(reference, options)), hypothesisTokens);

        var lenientHypothesis = BenchText.Canonical(hypothesis, CanonicalOptions.Verbatim);
        var lenientReferences = references.Append(verbatim).OfType<string>().Select(reference => BenchText.Canonical(reference, CanonicalOptions.Verbatim));
        var lenient = Best(lenientReferences, lenientHypothesis);

        (int Tokens, int Errors) strict = (0, 0);
        if (mode == ScoringMode.Dictation)
        {
            var strictHypothesis = BenchText.StrictTokens(hypothesis);
            var strictBest = Best(references.Select(BenchText.StrictTokens), strictHypothesis);
            strict = (strictBest.Alignment.ReferenceLength, strictBest.Alignment.Errors);
        }

        int contentWords = 0, contentDeleted = 0;
        foreach (var token in best.Reference) if (!StopWords.Contains(token)) contentWords++;
        foreach (var step in best.Alignment.Steps)
            if (step.Op == EditOp.Delete && !StopWords.Contains(best.Reference[step.Reference])) contentDeleted++;

        var entityList = entities ?? [];
        var missed = entityList.Where(entity => !Found(entity, hypothesis)).Select(entity => entity.Label).ToList();
        var retracted = forbidden ?? [];

        return new ClipScore
        {
            ReferenceWords = best.Alignment.ReferenceLength,
            Substitutions = best.Alignment.Substitutions,
            Deletions = best.Alignment.Deletions,
            Insertions = best.Alignment.Insertions,
            StrictReferenceTokens = strict.Tokens,
            StrictErrors = strict.Errors,
            LenientReferenceWords = lenient.Alignment.ReferenceLength,
            LenientErrors = lenient.Alignment.Errors,
            ContentWords = contentWords,
            ContentDeleted = contentDeleted,
            LongestDeletionRun = best.Alignment.LongestRun(EditOp.Delete),
            LongestInsertionRun = best.Alignment.LongestRun(EditOp.Insert),
            EntitiesTotal = entityList.Count,
            EntitiesFound = entityList.Count - missed.Count,
            EntitiesMissed = missed,
            CorrectionsTotal = retracted.Count > 0 ? 1 : 0,
            CorrectionsApplied = retracted.Count > 0 && !retracted.Any(word => ContainsWord(hypothesis, word)) ? 1 : 0,
            HypothesisWords = hypothesisTokens.Length,
        };
    }

    // The reference the hypothesis is closest to; the first one on a tie.
    private static (string[] Reference, Alignment Alignment) Best(IEnumerable<string[]> references, string[] hypothesis)
    {
        (string[] Reference, Alignment Alignment)? best = null;
        foreach (var reference in references)
        {
            var alignment = WordAligner.Align(reference, hypothesis);
            if (best is null || alignment.Errors < best.Value.Alignment.Errors
                || alignment.Errors == best.Value.Alignment.Errors && alignment.ErrorRate < best.Value.Alignment.ErrorRate)
                best = (reference, alignment);
        }
        return best ?? ([], WordAligner.Align([], hypothesis));
    }

    /// <summary>Whether the transcript writes the entity exactly (see <see cref="BenchEntity.Forms"/>).</summary>
    public static bool Found(BenchEntity entity, string hypothesis)
    {
        var text = Spaces().Replace(BenchText.Prepare(hypothesis), " ");
        switch (entity.Kind)
        {
            case EntityKind.Digits:
                var digits = new string(text.Where(char.IsAsciiDigit).ToArray());
                return entity.Forms.Any(form => digits.Contains(new string(form.Where(char.IsAsciiDigit).ToArray()), StringComparison.Ordinal));
            case EntityKind.NumberedList:
                var items = int.Parse(entity.Forms[0], System.Globalization.CultureInfo.InvariantCulture);
                var lines = BenchText.Prepare(hypothesis);
                var at = 0;
                for (var item = 1; item <= items; item++)
                {
                    var match = new Regex($@"(?:^|\s){item}[.)]\s+\p{{L}}", RegexOptions.Multiline).Match(lines, at);
                    if (!match.Success) return false;
                    at = match.Index + match.Length;
                }
                return true;
            default:
                return entity.Forms.Any(form => ContainsWord(text, Spaces().Replace(BenchText.Prepare(form), " ")));
        }
    }

    /// <summary>Case-insensitive search that won't find "Mark" in "Markdown" or "25%" in "125%".</summary>
    public static bool ContainsWord(string text, string word)
    {
        if (word.Length == 0) return false;
        text = Spaces().Replace(BenchText.Prepare(text), " ");
        for (var at = text.IndexOf(word, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(word, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var before = at == 0 || !char.IsLetterOrDigit(text[at - 1]) || !char.IsLetterOrDigit(word[0]);
            var end = at + word.Length;
            var after = end == text.Length || !char.IsLetterOrDigit(text[end]) || !char.IsLetterOrDigit(word[^1]);
            if (before && after) return true;
        }
        return false;
    }

    /// <summary>Words whose loss doesn't change the meaning much; the rest are content words.</summary>
    public static readonly IReadOnlySet<string> StopWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "a", "an", "the", "and", "or", "but", "if", "so", "of", "to", "in", "on", "at", "by", "for", "with", "from", "as", "into",
        "about", "than", "then", "that", "this", "these", "those", "it", "its", "it's", "is", "are", "was", "were", "be", "been",
        "being", "am", "do", "does", "did", "have", "has", "had", "i", "you", "he", "she", "we", "they", "me", "him", "her", "us",
        "them", "my", "your", "his", "our", "their", "there", "here", "what", "which", "who", "whom", "when", "where", "why", "how",
        "all", "any", "some", "no", "not", "just", "very", "too", "also", "up", "out", "over", "off", "again", "can", "could",
        "will", "would", "shall", "should", "may", "might", "must", "i'm", "i've", "i'll", "i'd", "you're", "we're", "they're",
        "that's", "there's", "let's", "don't", "oh", "well", "yeah", "yes", "okay", "like", "now", "one", "own", "such", "only",
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

/// <summary>Corpus statistics with uncertainty: word error rate over many clips, and bootstrap intervals by clip.</summary>
public static class BenchStats
{
    /// <summary>Total errors over total reference words: long clips weigh more, as in every published WER.</summary>
    public static double CorpusWer(IReadOnlyList<(int Errors, int Words)> clips)
    {
        long errors = 0, words = 0;
        foreach (var (e, w) in clips)
        {
            errors += e;
            words += w;
        }
        return words == 0 ? 0 : (double)errors / words;
    }

    /// <summary>
    /// A 95% interval for the corpus WER by resampling clips with replacement (percentile bootstrap). Seeded, so a report
    /// rebuilt from the same results gives the same interval.
    /// </summary>
    public static (double Low, double High) BootstrapWer(IReadOnlyList<(int Errors, int Words)> clips, int resamples = 2000, int seed = 20261017, double level = 0.95)
    {
        if (clips.Count == 0) return (0, 0);
        var random = new Random(seed);
        var estimates = new double[resamples];
        for (var r = 0; r < resamples; r++)
        {
            long errors = 0, words = 0;
            for (var k = 0; k < clips.Count; k++)
            {
                var (e, w) = clips[random.Next(clips.Count)];
                errors += e;
                words += w;
            }
            estimates[r] = words == 0 ? 0 : (double)errors / words;
        }
        Array.Sort(estimates);
        var tail = (1 - level) / 2;
        return (Percentile(estimates, tail), Percentile(estimates, 1 - tail));
    }

    /// <summary>WER of A minus WER of B on the same clips, with a paired bootstrap interval: below zero means A is more accurate.</summary>
    public static (double Difference, double Low, double High) PairedDifference(
        IReadOnlyList<(int ErrorsA, int ErrorsB, int Words)> clips, int resamples = 2000, int seed = 20261017, double level = 0.95)
    {
        if (clips.Count == 0) return (0, 0, 0);
        static double Diff(long a, long b, long w) => w == 0 ? 0 : (double)(a - b) / w;
        long ta = 0, tb = 0, tw = 0;
        foreach (var (a, b, w) in clips)
        {
            ta += a;
            tb += b;
            tw += w;
        }
        var random = new Random(seed);
        var estimates = new double[resamples];
        for (var r = 0; r < resamples; r++)
        {
            long ea = 0, eb = 0, words = 0;
            for (var k = 0; k < clips.Count; k++)
            {
                var (a, b, w) = clips[random.Next(clips.Count)];
                ea += a;
                eb += b;
                words += w;
            }
            estimates[r] = Diff(ea, eb, words);
        }
        Array.Sort(estimates);
        var tail = (1 - level) / 2;
        return (Diff(ta, tb, tw), Percentile(estimates, tail), Percentile(estimates, 1 - tail));
    }

    /// <summary>Linear interpolation between closest ranks; <paramref name="sorted"/> must be in ascending order.</summary>
    public static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0) return double.NaN;
        if (sorted.Count == 1) return sorted[0];
        var position = Math.Clamp(p, 0, 1) * (sorted.Count - 1);
        var lower = (int)Math.Floor(position);
        var upper = Math.Min(sorted.Count - 1, lower + 1);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }

    /// <summary>Wilson score interval for a proportion: sensible at 0 of 20, where the normal approximation says 0 to 0.</summary>
    public static (double Low, double High) Wilson(int successes, int trials, double z = 1.96)
    {
        if (trials == 0) return (0, 0);
        var p = (double)successes / trials;
        var denominator = 1 + z * z / trials;
        var centre = (p + z * z / (2.0 * trials)) / denominator;
        var half = z * Math.Sqrt(p * (1 - p) / trials + z * z / (4.0 * trials * trials)) / denominator;
        return (Math.Max(0, centre - half), Math.Min(1, centre + half));
    }
}
