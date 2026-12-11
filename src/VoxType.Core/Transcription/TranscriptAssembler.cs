using System.Text;

namespace VoxType.Core.Transcription;

/// <summary>
/// Builds the transcript from Gemini's confirmed segments plus the live guess for the segment in progress.
/// Assumes each interim message replaces the previous guess; docs/gemini-live.md tracks that assumption.
/// </summary>
public sealed class TranscriptAssembler
{
    private readonly List<string> _finals = [];
    private string _interim = "";

    public bool HasFinal => _finals.Count > 0;

    public bool HasInterim => _interim.Length > 0;

    /// <summary>Confirmed text only.</summary>
    public string FinalText => TextJoin.Join(_finals);

    /// <summary>Confirmed text followed by the live guess.</summary>
    public string DisplayText => TextJoin.Join([.. _finals, _interim]);

    public void SetInterim(string? text) => _interim = text?.Trim() ?? "";

    public void AddFinal(string? text)
    {
        var trimmed = text?.Trim();
        if (!string.IsNullOrEmpty(trimmed)) _finals.Add(trimmed);
        _interim = "";
    }
}

internal static class TextJoin
{
    public static string Join(IEnumerable<string> parts)
    {
        var builder = new StringBuilder();
        foreach (var raw in parts)
        {
            var part = raw.Trim();
            if (part.Length == 0) continue;
            if (builder.Length > 0 && NeedsSpace(builder[^1], part[0])) builder.Append(' ');
            builder.Append(part);
        }
        return builder.ToString();
    }

    private static bool NeedsSpace(char before, char after) =>
        !char.IsWhiteSpace(before)
        && after is not ('.' or ',' or '!' or '?' or ';' or ':' or ')' or ']' or '}')
        && !(IsCjk(before) && IsCjk(after));

    // Chinese and Japanese put no spaces between words.
    private static bool IsCjk(char c) =>
        c is >= '　' and <= 'ヿ' // CJK punctuation, hiragana, katakana
            or >= '一' and <= '鿿' // CJK unified ideographs
            or >= '＀' and <= '￯'; // full-width forms
}
