using System.Text.RegularExpressions;

namespace VoxType.Core.Context;

/// <summary>
/// Casual and lowercase styles are punctuation rules, so they run here, instantly and for free, on either engine.
/// The prompt style needs a model; see <c>ClipProtocol</c> and <c>TextRewriter</c>.
/// </summary>
public static partial class StyleRules
{
    private static readonly HashSet<string> AlwaysCapital = new(StringComparer.Ordinal) { "I", "I'm", "I'll", "I've", "I'd", "I’m", "I’ll", "I’ve", "I’d" };

    /// <param name="keepCapitalized">Names that keep their capital at the start of a sentence (the dictionary, names on screen).</param>
    public static string Apply(string text, WritingStyle style, IEnumerable<string>? keepCapitalized = null) => style switch
    {
        WritingStyle.Casual => DropFinalPeriod(text),
        WritingStyle.Lowercase => LowercaseSentenceStarts(DropFinalPeriod(text), keepCapitalized),
        _ => text,
    };

    /// <summary>"Sounds good." becomes "Sounds good". Lists and multi-line text keep their punctuation.</summary>
    public static string DropFinalPeriod(string text)
    {
        var trimmed = text.TrimEnd();
        if (trimmed.Contains('\n') || !trimmed.EndsWith('.') || trimmed.EndsWith("..", StringComparison.Ordinal)) return text;
        return trimmed[..^1];
    }

    private static string LowercaseSentenceStarts(string text, IEnumerable<string>? keepCapitalized)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in keepCapitalized ?? [])
        {
            var first = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (first is not null) names.Add(first);
        }

        return SentenceStart().Replace(text, match =>
        {
            var word = match.Groups["word"].Value;
            // Only plain capitalized words: "iPhone", "NASA", "I'm" and known names stay as they are.
            if (AlwaysCapital.Contains(word) || names.Contains(word) || !PlainCapitalized().IsMatch(word)) return match.Value;
            return match.Groups["lead"].Value + char.ToLowerInvariant(word[0]) + word[1..];
        });
    }

    [GeneratedRegex(@"(?<lead>(?:^|[.!?]\s+|\n\s*))(?<word>[\p{L}][\p{L}'’]*)")]
    private static partial Regex SentenceStart();

    [GeneratedRegex(@"^\p{Lu}[\p{Ll}'’]*$")]
    private static partial Regex PlainCapitalized();
}
