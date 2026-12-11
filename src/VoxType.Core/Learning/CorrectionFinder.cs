using System.Text.RegularExpressions;

namespace VoxType.Core.Learning;

/// <summary>A fix the speaker made after a paste: Gemini wrote <see cref="Heard"/>, they meant <see cref="Meant"/>.</summary>
public sealed class LearnedCorrection
{
    public string Heard { get; set; } = "";

    public string Meant { get; set; } = "";

    /// <summary>How many times the same fix was made.</summary>
    public int Count { get; set; } = 1;
}

/// <summary>
/// Compares a text field right after a paste with the same field a little later and finds spelling fixes
/// inside the pasted words ("will.com" changed to "quill.com"). Rewrites, additions and grammar fixes are ignored.
/// </summary>
public static partial class CorrectionFinder
{
    public const int MaxPerPaste = 3;

    // Fixes to everyday words are grammar or wording, not a spelling to learn.
    private static readonly HashSet<string> Everyday = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "and", "or", "but", "if", "of", "to", "in", "on", "at", "for", "with", "by", "from", "as", "is", "are", "was",
        "were", "be", "been", "it", "its", "it's", "this", "that", "these", "those", "there", "their", "they're", "then", "than", "too",
        "two", "your", "you're", "you", "we", "he", "she", "they", "i", "me", "my", "our", "us", "them", "his", "her", "not", "no", "yes",
        "do", "does", "did", "have", "has", "had", "will", "would", "can", "could", "should", "may", "might", "must", "so", "very",
        "just", "also", "all", "any", "some", "one", "more", "most", "here", "where", "when", "what", "who", "how", "why", "which",
        "about", "into", "over", "after", "before", "up", "down", "out", "now", "new", "good", "great", "ok", "okay", "thanks", "please",
        "know", "affect", "effect", "accept", "except", "lose", "loose", "we're",
        // Swapping one day or month for another is a change of plan, not a misheard word.
        "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday", "today", "tomorrow", "yesterday",
        "january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december",
    };

    /// <param name="pasted">The text Dhun pasted.</param>
    /// <param name="before">The field's text right after the paste.</param>
    /// <param name="after">The field's text once the speaker stopped editing.</param>
    public static IReadOnlyList<LearnedCorrection> Find(string pasted, string before, string after)
    {
        var pastedText = pasted.Trim();
        if (pastedText.Length == 0 || before == after) return [];
        var start = before.LastIndexOf(pastedText, StringComparison.Ordinal);
        if (start < 0) return [];
        var end = start + pastedText.Length;

        var old = Tokens(before);
        var current = Tokens(after);
        var pastedWords = old.Count(token => token.Start >= start && token.End <= end);
        if (pastedWords == 0) return [];

        var corrections = new List<LearnedCorrection>();
        var changed = 0;
        foreach (var (removed, added) in Hunks(old, current))
        {
            // Only edits inside the pasted words count.
            if (removed.Count == 0 || removed[0].Start < start || removed[^1].End > end) continue;
            changed += removed.Count;
            if (added.Count == 0 || removed.Count > 3 || added.Count > 3) continue;

            var heard = Clean(string.Join(' ', removed.Select(token => token.Text)));
            var meant = Clean(string.Join(' ', added.Select(token => token.Text)));
            if (IsSpellingFix(heard, meant)) corrections.Add(new LearnedCorrection { Heard = heard, Meant = meant });
        }

        // More than half the dictation changed: that's a rewrite, not a misheard word.
        if (changed * 2 > pastedWords) return [];
        return corrections.DistinctBy(fix => fix.Meant, StringComparer.OrdinalIgnoreCase).Take(MaxPerPaste).ToList();
    }

    /// <summary>
    /// True when the two read like the same sound written two ways ("will.com", "quill.com"). What gets learned goes into
    /// every later prompt, so anything that could be grammar, a change of mind, code or a secret is left alone.
    /// </summary>
    public static bool IsSpellingFix(string heard, string meant)
    {
        if (meant.Length is < 2 or > MaxLength || heard.Length == 0 || heard.Length > MaxLength) return false;
        if (!Plain().IsMatch(meant) || !Plain().IsMatch(heard)) return false; // code, paths, symbols
        if (meant.Any(char.IsDigit)) return false; // numbers change on purpose; and digits are how secrets look
        if (Everyday.Contains(heard) || Everyday.Contains(meant)) return false; // "for" to "four", "the" to "The": grammar
        var heardKey = Key(heard);
        var meantKey = Key(meant);
        if (heardKey.Length == 0 || meantKey.Length == 0) return false;

        // Same letters, new capitals: a name ("dhun" to "Dhun", "github" to "GitHub"), but not words joined into code
        // ("user id" to "userId").
        if (heardKey == meantKey) return meant != heard && meant.Any(char.IsUpper) && heard.Split(' ').Length == meant.Split(' ').Length;

        var distance = Levenshtein(heardKey, meantKey);
        return 1.0 - (double)distance / Math.Max(heardKey.Length, meantKey.Length) >= 0.45;
    }

    private const int MaxLength = 40;

    private static string Key(string text) => KeyChars().Replace(text.ToLowerInvariant(), "");

    private static string Clean(string text) => text.Trim().Trim('.', ',', ';', ':', '!', '?', '"', '“', '”', '(', ')', '\'');

    private sealed record Token(string Text, int Start)
    {
        public int End => Start + Text.Length;

        public string Word { get; } = Clean(Text).ToLowerInvariant();
    }

    private static List<Token> Tokens(string text) =>
        Words().Matches(text).Select(match => new Token(match.Value, match.Index)).ToList();

    // Runs of removed and added tokens, from a longest-common-subsequence diff of the two texts.
    private static IEnumerable<(List<Token> Removed, List<Token> Added)> Hunks(List<Token> old, List<Token> current)
    {
        var prefix = 0;
        while (prefix < old.Count && prefix < current.Count && old[prefix].Text == current[prefix].Text) prefix++;
        var suffix = 0;
        while (suffix < old.Count - prefix && suffix < current.Count - prefix
               && old[^(suffix + 1)].Text == current[^(suffix + 1)].Text) suffix++;

        var a = old.Skip(prefix).Take(old.Count - prefix - suffix).ToList();
        var b = current.Skip(prefix).Take(current.Count - prefix - suffix).ToList();
        if (a.Count * b.Count > 250_000) yield break; // a big rewrite; nothing to learn

        var lcs = new int[a.Count + 1, b.Count + 1];
        for (var i = a.Count - 1; i >= 0; i--)
        for (var j = b.Count - 1; j >= 0; j--)
            lcs[i, j] = a[i].Text == b[j].Text ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        var removed = new List<Token>();
        var added = new List<Token>();
        int x = 0, y = 0;
        while (x < a.Count || y < b.Count)
        {
            if (x < a.Count && y < b.Count && a[x].Text == b[y].Text)
            {
                if (removed.Count > 0 || added.Count > 0)
                {
                    yield return (removed, added);
                    removed = [];
                    added = [];
                }
                x++;
                y++;
            }
            else if (y < b.Count && (x == a.Count || lcs[x, y + 1] >= lcs[x + 1, y])) added.Add(b[y++]);
            else removed.Add(a[x++]);
        }
        if (removed.Count > 0 || added.Count > 0) yield return (removed, added);
    }

    private static int Levenshtein(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var row = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
                row[j] = Math.Min(Math.Min(row[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, row) = (row, previous);
        }
        return previous[b.Length];
    }

    [GeneratedRegex(@"\S+")]
    private static partial Regex Words();

    [GeneratedRegex(@"[^\p{L}\p{N}]")]
    private static partial Regex KeyChars();

    // Words, names, emails and web addresses: letters, digits and a little punctuation, at most three words.
    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{N}.'’@&+-]*(?: [\p{L}\p{N}][\p{L}\p{N}.'’@&+-]*){0,2}$")]
    private static partial Regex Plain();
}
