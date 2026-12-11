using System.Text.RegularExpressions;
using VoxType.Core.Context;

namespace VoxType.Core.Editing;

public enum EditKind
{
    /// <summary>"Scratch that": take the last dictation out.</summary>
    Undo,

    /// <summary>"Change Tuesday to Wednesday".</summary>
    Replace,

    /// <summary>"Make it shorter", "translate that into Spanish": a model rewrites the last dictation.</summary>
    Rewrite,

    /// <summary>"Try that again": the same audio, transcribed again with Live.</summary>
    Retry,
}

/// <param name="Unmistakable">
/// Said only to Dhun ("scratch that", "try that again"). When the edit can't be applied, such a phrase is dropped with a
/// message; any other command phrase is pasted as the dictation it might have been, so no words are lost.
/// </param>
public sealed record EditCommand(EditKind Kind, string? Find = null, string? Replacement = null, string? Instruction = null, bool Unmistakable = false);

/// <summary>
/// Spoken edits to the dictation that was just pasted. Only a whole utterance that is nothing but a short command counts:
/// "make it shorter" is an edit, "make it shorter and add a joke" or "summarize this article" is dictation. In AI chats
/// and terminals, rewrites and retries are left alone, because "fix this" and "try again" are things people say to them.
/// </summary>
public static partial class VoiceEdit
{
    /// <summary>Commands are short; anything longer is someone talking.</summary>
    public const int MaxWords = 12;

    private static readonly HashSet<string> Vague = new(StringComparer.OrdinalIgnoreCase)
    {
        "it", "this", "that", "these", "those", "them", "the", "a", "an", "he", "she", "they", "we", "you", "i", "me", "him",
        "her", "us", "one", "there", "here", "something", "everything", "all",
    };

    /// <summary>The command in <paramref name="utterance"/>, or null when it is ordinary dictation.</summary>
    public static EditCommand? Parse(string utterance, string lastText, AppKind app = AppKind.Other)
    {
        var said = Normalize(utterance);
        if (said.Length == 0 || said.Split(' ').Length > MaxWords) return null;

        if (UnmistakableUndo().IsMatch(said)) return new EditCommand(EditKind.Undo, Unmistakable: true);
        if (UndoPhrase().IsMatch(said)) return new EditCommand(EditKind.Undo);

        // "Change X to Y" counts only when X is a real word or phrase that appears exactly once in the last dictation.
        if (ReplacePhrase().Match(said) is { Success: true } replace)
        {
            var find = Unquote(replace.Groups["find"].Value);
            var replacement = Unquote(replace.Groups["with"].Value);
            if (find.Length > 0 && replacement.Length > 0 && !Vague.Contains(find) && replacement.Split(' ').Length <= 8
                && Occurrence(find).Matches(lastText).Count == 1)
                return new EditCommand(EditKind.Replace, find, replacement);
            return null;
        }

        if (app is AppKind.AiChat or AppKind.Terminal) return null;
        if (RetryPhrase().IsMatch(said)) return new EditCommand(EditKind.Retry, Unmistakable: true);
        return RewritePhrase().IsMatch(said) ? new EditCommand(EditKind.Rewrite, Instruction: utterance.Trim()) : null;
    }

    /// <summary>The one <paramref name="find"/> in <paramref name="text"/> replaced; null unless it appears exactly once.</summary>
    public static string? ApplyReplace(string text, string find, string replacement)
    {
        var pattern = Occurrence(find);
        if (pattern.Matches(text).Count != 1) return null;
        return pattern.Replace(text, match =>
            char.IsUpper(match.Value[0]) && replacement.Length > 0 && char.IsLower(replacement[0])
                ? char.ToUpperInvariant(replacement[0]) + replacement[1..] // keep a capital at the start of a sentence
                : replacement);
    }

    private static Regex Occurrence(string find)
    {
        var escaped = Regex.Escape(find);
        var start = char.IsLetterOrDigit(find[0]) ? @"\b" : "";
        var end = char.IsLetterOrDigit(find[^1]) ? @"\b" : "";
        return new Regex(start + escaped + end, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string Normalize(string text) => Spaces().Replace(text.Trim().TrimEnd('.', '!', '?', ',').Trim(), " ");

    private static string Unquote(string text) => text.Trim().Trim('"', '“', '”', '\'', '‘', '’', ',', '.').Trim();

    [GeneratedRegex(@"^(?:please\s+)?(?:scratch|undo)\s+that(?:\s+last\s+(?:bit|part|sentence))?$", RegexOptions.IgnoreCase)]
    private static partial Regex UnmistakableUndo();

    [GeneratedRegex(@"^(?:please\s+)?(?:delete|remove|erase)\s+that(?:\s+last\s+(?:bit|part|sentence))?$", RegexOptions.IgnoreCase)]
    private static partial Regex UndoPhrase();

    [GeneratedRegex(@"^(?:please\s+)?(?:try\s+that\s+again|retry\s+that|redo\s+that)$", RegexOptions.IgnoreCase)]
    private static partial Regex RetryPhrase();

    [GeneratedRegex(@"^(?:please\s+)?(?:change|replace|swap)\s+(?<find>.+?)\s+(?:to|with|for|into)\s+(?<with>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ReplacePhrase();

    [GeneratedRegex(@"^(?:please\s+|can you\s+|could you\s+)?(?:" +
                    @"(?:make|keep)\s+(?:it|that|this)\s+(?:a\s+(?:bit|little)\s+|much\s+|way\s+|slightly\s+|even\s+)?(?:shorter|longer|simpler|clearer|friendlier|nicer|warmer|softer|stronger|punchier|tighter|more\s+\w+|less\s+\w+|formal|casual|polite|professional|concise|better)" +
                    @"|(?:rewrite|rephrase|reword|polish|shorten|tighten|expand|proofread|clean\s+up)\s+(?:it|that|this)" +
                    @"|translate\s+(?:it|that|this)\s+(?:to|into)\s+\w+" +
                    @"|(?:turn|convert|format)\s+(?:it|that|this)\s+(?:into|as)\s+(?:a\s+|an\s+)?(?:list|bulleted\s+list|numbered\s+list|bullet\s+points|bullets|email|paragraph|table|tweet)" +
                    @"|fix\s+the\s+(?:grammar|spelling|punctuation)" +
                    @")(?:\s+please)?$", RegexOptions.IgnoreCase)]
    private static partial Regex RewritePhrase();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
