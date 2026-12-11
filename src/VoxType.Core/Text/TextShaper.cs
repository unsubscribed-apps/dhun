using System.Text.RegularExpressions;

namespace VoxType.Core.Text;

public static partial class TextShaper
{
    /// <summary>Prepare a transcript for pasting.</summary>
    /// <param name="text">The transcript.</param>
    /// <param name="singleLine">Join lines with spaces. In a terminal, a newline would run the command.</param>
    /// <param name="trailingSpace">Add one space so the next dictation does not run into this one.</param>
    public static string ForInsertion(string text, bool singleLine, bool trailingSpace)
    {
        var result = text.Trim();
        if (singleLine) result = LineBreaks().Replace(result, " ");
        if (trailingSpace && result.Length > 0) result += " ";
        return result;
    }

    [GeneratedRegex(@"\s*[\r\n]+\s*")]
    private static partial Regex LineBreaks();
}
