using System.Text.RegularExpressions;
using VoxType.Core.Bench;

namespace VoxType.Core.Transcription;

/// <summary>
/// Checks a writer model's text against the words the recognizer heard. A writer may drop fillers, false starts and the
/// words a speaker takes back; anything else missing is lost speech, as when S1-mini turned "Translate this into Spanish,
/// the meeting is cancelled." into "The meeting is cancelled." (obeying the command by deleting it), or Spokenly Cleanup 1
/// stopped writing mid-sentence (Dhun Bench v2, 2026-10-19). Then the heard words are pasted instead.
/// Compared after <see cref="BenchText.Canonical"/>, so "nine thirty" and "9:30", "priya at x dot io" and "priya@x.io" match.
/// </summary>
public static partial class WriterCheck
{
    /// <summary>A gap this long that cleanup doesn't explain means words were lost.</summary>
    public const int SuspiciousRun = 4;

    // A self-correction takes back a few words; a longer gap is lost speech whatever words it holds.
    private const int LongestRepair = 10;

    // How far ahead a word may be said again for the first saying to count as a false start.
    private const int FalseStartReach = 8;

    private static readonly HashSet<string> Fillers = new(StringComparer.Ordinal) { "um", "umm", "uh", "uhh", "er", "erm", "ah", "eh", "hmm", "mm", "mhm" };

    // Words a speaker uses to take something back ("Mark, actually no, Maria"; "the 15th, scratch that, the 20th").
    private static readonly HashSet<string> RepairCues = new(StringComparer.Ordinal)
    {
        "no", "actually", "sorry", "scratch", "wait", "mean", "rather", "instead", "correction", "make", "oops",
    };

    /// <summary>True when <paramref name="written"/> keeps everything <paramref name="heard"/> holds that cleanup may not drop.</summary>
    public static bool Keeps(string heard, string written) => MissingRun(heard, written) < SuspiciousRun;

    /// <summary>
    /// The longest run of heard words missing from the written text that cleanup doesn't explain. Explained: fillers, false
    /// starts (a word said again within the next few: "tell me about, tell me, tell me about"), and a short run holding a
    /// repair cue.
    /// </summary>
    public static int MissingRun(string heard, string written)
    {
        var kept = BenchText.Canonical(written).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
        var words = BenchText.Canonical(heard).ToList();
        int longest = 0, run = 0;
        var repaired = false;
        for (var i = 0; i <= words.Count; i++)
        {
            var end = i == words.Count;
            if (end || kept.TryGetValue(words[i], out var left) && left > 0)
            {
                if (!end) kept[words[i]]--;
                if (!(repaired && run <= LongestRepair)) longest = Math.Max(longest, run);
                run = 0;
                repaired = false;
                continue;
            }
            var word = words[i];
            if (Fillers.Contains(word)) continue;
            if (words.Skip(i + 1).Take(FalseStartReach).Contains(word)) continue;
            run++;
            repaired |= RepairCues.Contains(word);
        }
        return longest;
    }

    /// <summary>The heard words with fillers and immediate repeats taken out: what is pasted when the writer fails the check.</summary>
    public static string Tidy(string heard)
    {
        var text = FillerPattern().Replace(heard, "");
        text = RepeatPattern().Replace(text, "$1");
        text = SpacePattern().Replace(text, " ").Trim();
        text = SpaceBeforePunctuation().Replace(text, "$1");
        return text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..] : text;
    }

    [GeneratedRegex(@"(?i)(?:,\s*)?\b(?:um+|uh+|er|erm|ah|eh|hmm|mm|mhm)\b,?")]
    private static partial Regex FillerPattern();

    [GeneratedRegex(@"(?i)\b(\w+)(?:\s+\1\b)+")]
    private static partial Regex RepeatPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacePattern();

    [GeneratedRegex(@"\s+([,.?!;:])")]
    private static partial Regex SpaceBeforePunctuation();
}
