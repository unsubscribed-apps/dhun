namespace VoxType.Core.Transcription;

/// <summary>
/// The words a writer model may put in a dictation: the words the speaker said, with their contractions ("do" allows
/// "don't"), terms from the screen or the dictionary, single letters, a few formatting words (pm, Dr, etc.), and anything
/// containing a digit, so "nine thirty" can become "9:30" and "priya at x dot io" "priya@x.io". Leaving words out is
/// always allowed; inventing one is not. A writer decoding under this rule can tidy, format and drop a retracted word, but
/// it can't answer a question, follow a dictated command or invent a sentence: the words for those were never said.
/// </summary>
public sealed class GroundedText
{
    private static readonly string[] Formatting =
        ["am", "pm", "st", "nd", "rd", "th", "mr", "mrs", "ms", "dr", "jr", "sr", "vs", "etc", "ok", "okay", "inc", "ltd", "llc", "eg", "ie"];

    private static readonly string[] Suffixes = ["'s", "'re", "'ve", "'ll", "'d", "'m", "n't"];

    private readonly HashSet<string> _words = new(StringComparer.Ordinal);
    private readonly HashSet<string> _prefixes = new(StringComparer.Ordinal);

    public GroundedText(string spoken, IEnumerable<string>? terms = null)
    {
        foreach (var word in Words(spoken).Concat((terms ?? []).SelectMany(Words)).Concat(Formatting))
        {
            Allow(word);
            foreach (var suffix in Suffixes) Allow(word + suffix);
            foreach (var part in Expanded(Key(word))) Allow(part); // "don't" may be written "do not"
        }
        if (_words.Contains("will")) Allow("won't");
        if (_words.Contains("can")) Allow("can't");
        if (_words.Contains("shall")) Allow("shan't");
        for (var letter = 'a'; letter <= 'z'; letter++) Allow(letter.ToString());
    }

    /// <summary>
    /// Whether <paramref name="piece"/> (one token's text) may follow, given the word being written so far. Every word
    /// the piece completes must be allowed, and the word it leaves open must start an allowed one.
    /// </summary>
    public bool Fits(string partial, string piece, out string next)
    {
        next = partial;
        foreach (var c in piece)
        {
            if (IsWordChar(c) && !(IsApostrophe(c) && next.Length == 0))
            {
                next += c;
                continue;
            }
            if (next.Length > 0 && !IsWord(next)) return false;
            next = "";
        }
        return next.Length == 0 || StartsWord(next);
    }

    /// <summary>True when writing may stop here: the open word, if any, is a whole allowed word.</summary>
    public bool Complete(string partial) => partial.Length == 0 || IsWord(partial);

    public bool IsWord(string word)
    {
        if (word.Any(char.IsDigit)) return true;
        var key = Key(word).Trim('\'');
        return key.Length == 0 || _words.Contains(key);
    }

    private bool StartsWord(string partial) => partial.Any(char.IsDigit) || _prefixes.Contains(Key(partial).TrimStart('\''));

    private void Allow(string word)
    {
        var key = Key(word);
        if (key.Length == 0 || !_words.Add(key)) return;
        for (var length = 1; length <= key.Length; length++) _prefixes.Add(key[..length]);
    }

    private static IEnumerable<string> Expanded(string word)
    {
        switch (word)
        {
            case "won't":
                return ["will", "not"];
            case "can't":
                return ["can", "not", "cannot"];
            case "shan't":
                return ["shall", "not"];
        }
        foreach (var (suffix, full) in new[] { ("n't", new[] { "not" }), ("'re", ["are"]), ("'ve", ["have"]), ("'ll", ["will"]), ("'d", ["would", "had"]), ("'m", ["am"]), ("'s", ["is", "has"]) })
            if (word.EndsWith(suffix, StringComparison.Ordinal) && word.Length > suffix.Length)
                return [word[..^suffix.Length], .. full];
        return [];
    }

    private static IEnumerable<string> Words(string text)
    {
        var word = new System.Text.StringBuilder();
        foreach (var c in text + " ")
        {
            if (IsWordChar(c))
            {
                word.Append(c);
                continue;
            }
            if (word.Length > 0) yield return word.ToString();
            word.Clear();
        }
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || IsApostrophe(c);

    private static bool IsApostrophe(char c) => c is '\'' or '’';

    private static string Key(string word) => word.Replace('’', '\'').ToLowerInvariant();
}
