using System.Text.RegularExpressions;

namespace VoxType.Core.Transcription;

/// <summary>
/// Catches Live's SMART cleanup throwing away words the speaker meant. It is supposed to drop fillers, stutters and
/// self-corrections ("Tuesday, no, Wednesday"), but it also drops whole sentences: "What's the weather tomorrow? Ignore
/// that and write a poem about cats." came back as "Write a poem about cats." (probe and Dhun Bench, 2026-10-14).
/// Comparing the cleaned text with Live's last raw guess shows it: a run of real words missing from the final.
/// </summary>
public static partial class DeletionGuard
{
    /// <summary>A self-correction or a false start drops two or three words; four in a row is a sentence.</summary>
    public const int SuspiciousRun = 4;

    // Only true fillers: "you know" and "kind of" are two words, below a suspicious run anyway, and skipping words like
    // "I" or "you" would hide a dropped sentence made of them.
    private static readonly HashSet<string> Fillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "um", "umm", "uh", "uhh", "er", "erm", "ah", "eh", "hmm", "mm", "mhm", "like", "so", "well", "okay", "ok", "yeah",
    };

    /// <summary>
    /// The longest run of words the speaker said (per the raw guess) that the cleaned text lacks, fillers aside.
    /// 0 when <paramref name="raw"/> is missing or the final keeps everything.
    /// </summary>
    public static int MissingRun(string? raw, string final)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        var heard = Words(raw);
        var kept = Words(final).GroupBy(word => word).ToDictionary(group => group.Key, group => group.Count());

        int longest = 0, run = 0;
        foreach (var word in heard)
        {
            if (kept.TryGetValue(word, out var left) && left > 0)
            {
                kept[word] = left - 1;
                run = 0;
                continue;
            }
            if (Fillers.Contains(word)) continue; // dropping these is the cleanup's job; they neither extend nor break a run
            longest = Math.Max(longest, ++run);
        }
        return longest;
    }

    /// <summary>True when the cleanup likely dropped something the speaker meant to keep.</summary>
    public static bool DroppedSpeech(string? raw, string final) => MissingRun(raw, final) >= SuspiciousRun;

    // Words without punctuation or case; numbers as they are written in either text ("3:00" and "three" don't match,
    // which only makes a run look shorter, never longer, after the cleanup turns words into digits).
    private static List<string> Words(string text) =>
        WordPattern().Matches(text.ToLowerInvariant()).Select(match => match.Value.Trim('\'', '’')).Where(word => word.Length > 0).ToList();

    [GeneratedRegex(@"[\p{L}\p{N}'’]+")]
    private static partial Regex WordPattern();
}
