using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VoxType.Core.Bench;

/// <summary>How far <see cref="BenchText.Canonical"/> goes in making two transcripts comparable.</summary>
/// <param name="DropFillers">Remove um, uh, hmm and the like from both sides. On for verbatim references, where cleanup is not the point.</param>
/// <param name="CollapseRepeats">"I I think" counts as "I think": stutters are cleanup, not recognition.</param>
public sealed record CanonicalOptions(bool DropFillers = false, bool CollapseRepeats = false)
{
    /// <summary>Dictation against the intended clean text: fillers and stutters the engine kept are errors.</summary>
    public static CanonicalOptions Dictation { get; } = new();

    /// <summary>Human speech against a word-for-word reference: only the words count.</summary>
    public static CanonicalOptions Verbatim { get; } = new(DropFillers: true, CollapseRepeats: true);
}

/// <summary>
/// Normalizers for Dhun Bench v2 (docs/bench.md). <see cref="Canonical"/> makes formatting irrelevant, so word error rate
/// measures the words: case, punctuation, list numbering, "twenty five" against "25", "quill dot com" against "quill.com",
/// "9:30 a.m." against "nine thirty AM". Numbers are compared digit by digit, so "nineteen eighty four", "1984" and
/// "19 84" are all the same. <see cref="StrictTokens"/> keeps case and punctuation, for the text a user would have to fix.
/// </summary>
public static partial class BenchText
{
    /// <summary>Formatting-insensitive tokens of <paramref name="text"/>.</summary>
    public static string[] Canonical(string text, CanonicalOptions? options = null)
    {
        options ??= CanonicalOptions.Dictation;
        var t = Prepare(text).ToLowerInvariant();

        t = Bracketed().Replace(t, " ");                      // <laugh>, [no speech], [inaudible]
        foreach (var (pattern, replacement) in Contractions)  // gonna -> going to, I'm -> I am, as Whisper's normalizer does
            t = pattern.Replace(t, replacement);
        t = Urls().Replace(t, "");                            // https://
        t = Meridiem().Replace(t, " ${m}m ");                 // a.m. / p. m. -> am / pm
        t = OClockColon().Replace(t, "$1");                   // 3:00 -> 3
        t = OClockWord().Replace(t, "$1");                    // 3 o'clock -> 3
        t = Times().Replace(t, "$1 $2");                      // 9:30 -> 9 30
        t = DottedTimes().Replace(t, "$1 $2");                // 9.30 am -> 9 30 am
        t = Currency().Replace(t, CurrencyWords);             // $4.2M -> 4.2 million dollars
        t = t.Replace("%", " percent ").Replace("per cent", "percent");
        t = Degrees().Replace(t, "$1 degrees ");
        t = Dimensions().Replace(t, "$1 by $2");              // 30 x 40 -> 30 by 40
        t = Units().Replace(t, UnitWords);                    // 120 ms -> 120 milliseconds
        t = OrdinalDigits().Replace(t, "$1");                 // 21st -> 21
        t = NumberGroups().Replace(t, "");                    // 1,250 -> 1250
        t = DecimalPoint().Replace(t, "$1 point ");           // 4.2 -> 4 point 2
        t = AtSign().Replace(t, " at ");                      // priya@quill.com
        t = DomainDot().Replace(t, " dot ");                  // quill.com -> quill dot com
        t = t.Replace("/", " slash ").Replace("&", " and ");
        t = ListNumbering().Replace(t, " ");                  // "1. Book" -> "Book"
        t = NonWord().Replace(t, " ");                        // other punctuation, hyphens and dashes included

        var tokens = new List<string>();
        foreach (var raw in t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) // any whitespace: lists come one item a line
        {
            var token = raw.Trim('\'');
            if (token.Length == 0) continue;
            // "p95" -> "p 95": letters and digits are compared separately
            foreach (var part in LetterDigit().Split(token))
            {
                if (part.Length == 0) continue;
                tokens.Add(Spelling.TryGetValue(part, out var american) ? american : part);
            }
        }

        var words = Numbers.ToDigits(JoinLetters(tokens));
        var result = new List<string>(words.Count);
        foreach (var word in words)
        {
            if (options.DropFillers && Fillers.Contains(word)) continue;
            if (word.Length > 1 && word.All(char.IsAsciiDigit))
            {
                foreach (var digit in word) result.Add(digit.ToString()); // digit by digit
                continue;
            }
            result.Add(word);
        }

        if (!options.CollapseRepeats) return [.. result];
        var collapsed = new List<string>(result.Count);
        foreach (var word in result)
            if (collapsed.Count == 0 || collapsed[^1] != word || word.All(char.IsAsciiDigit)) collapsed.Add(word);
        return [.. collapsed];
    }

    /// <summary>Case- and punctuation-sensitive tokens: words as written, and each punctuation mark on its own.</summary>
    public static string[] StrictTokens(string text) =>
        StrictToken().Matches(Prepare(text)).Select(match => match.Value).ToArray();

    /// <summary>Words in a transcript: zero for an empty one or for one that only says it heard nothing.</summary>
    public static int WordCount(string? text) => string.IsNullOrWhiteSpace(text) ? 0 : Canonical(text).Length;

    /// <summary>Unicode and typography normalized: curly quotes, non-breaking spaces, ellipses.</summary>
    internal static string Prepare(string text)
    {
        var t = text.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(t.Length);
        foreach (var c in t)
        {
            builder.Append(c switch
            {
                '‘' or '’' or 'ʼ' or '`' or '´' => '\'',
                '“' or '”' or '„' => '"',
                ' ' or ' ' or ' ' or '\t' => ' ',
                '−' => '-',
                _ => c,
            });
        }
        return builder.ToString().Replace("\r\n", "\n").Trim();
    }

    // Runs of single letters spelled out ("e u", "a m", "c d n") become one word, the way they are usually written.
    private static List<string> JoinLetters(List<string> tokens)
    {
        var result = new List<string>(tokens.Count);
        var run = new StringBuilder();
        var runLength = 0;
        foreach (var token in tokens)
        {
            if (token.Length == 1 && char.IsLetter(token[0]))
            {
                run.Append(token);
                runLength++;
                continue;
            }
            Flush();
            result.Add(token);
        }
        Flush();
        return result;

        void Flush()
        {
            if (runLength == 0) return;
            result.Add(run.ToString());
            run.Clear();
            runLength = 0;
        }
    }

    private static string CurrencyWords(Match match)
    {
        var amount = match.Groups["amount"].Value;
        var scale = match.Groups["scale"].Value.ToLowerInvariant() switch
        {
            "k" => " thousand",
            "m" or "mm" => " million",
            "b" or "bn" => " billion",
            "" => "",
            var word => " " + word,
        };
        var unit = match.Groups["symbol"].Value switch
        {
            "£" => "pounds",
            "€" => "euros",
            "¥" => "yen",
            "₹" => "rupees",
            _ => "dollars",
        };
        return $" {amount}{scale} {unit} ";
    }

    private static string UnitWords(Match match)
    {
        var unit = match.Groups["unit"].Value.ToLowerInvariant() switch
        {
            "kg" or "kgs" => "kilograms",
            "g" => "grams",
            "km" => "kilometers",
            "cm" => "centimeters",
            "mm" => "millimeters",
            "ms" => "milliseconds",
            "min" or "mins" => "minutes",
            "hr" or "hrs" => "hours",
            "sec" or "secs" => "seconds",
            "lb" or "lbs" => "pounds",
            "mph" => "miles per hour",
            "kb" => "kilobytes",
            "mb" => "megabytes",
            "gb" => "gigabytes",
            "tb" => "terabytes",
            var other => other,
        };
        return $"{match.Groups["number"].Value} {unit}";
    }

    /// <summary>
    /// Contractions and colloquial spellings written out, after Whisper's English normalizer (the one behind the Open ASR
    /// Leaderboard), so "gonna" and "going to", "'cause" and "because", "I'm" and "I am" are the same words. Both sides
    /// get the same treatment, so a possessive turned into "is" still matches.
    /// </summary>
    private static readonly (Regex Pattern, string Replacement)[] Contractions =
    [
        (new(@"\bwon't\b"), "will not"), (new(@"\bcan't\b"), "can not"), (new(@"\bcannot\b"), "can not"), (new(@"\blet's\b"), "let us"),
        (new(@"\bain't\b"), "aint"), (new(@"\by'all\b"), "you all"), (new(@"\bwanna\b"), "want to"), (new(@"\bgotta\b"), "got to"),
        (new(@"\bgonna\b"), "going to"), (new(@"\bi'ma\b"), "i am going to"), (new(@"\bimma\b"), "i am going to"),
        (new(@"\bkinda\b"), "kind of"), (new(@"\bsorta\b"), "sort of"), (new(@"\blemme\b"), "let me"), (new(@"\bgimme\b"), "give me"),
        (new(@"\bdunno\b"), "do not know"), (new(@"(?<![\p{L}'])'cause\b|\bcuz\b"), "because"), (new(@"\bma'am\b"), "madam"),
        (new(@"'d been\b"), " had been"), (new(@"'s been\b"), " has been"), (new(@"'s got\b"), " has got"),
        (new(@"n't\b"), " not"), (new(@"'re\b"), " are"), (new(@"'s\b"), " is"), (new(@"'d\b"), " would"), (new(@"'ll\b"), " will"),
        (new(@"'ve\b"), " have"), (new(@"'m\b"), " am"),
    ];

    /// <summary>Fillers dropped by <see cref="CanonicalOptions.DropFillers"/>.</summary>
    public static readonly IReadOnlySet<string> Fillers = new HashSet<string>(StringComparer.Ordinal)
    {
        "um", "umm", "ummm", "uh", "uhh", "uhm", "er", "erm", "ah", "ahh", "eh", "hmm", "hmmm", "hm", "mm", "mmm", "mhm", "mmhmm", "uhhuh",
    };

    // British spellings in books and from some engines, read as American so a spelling never counts as a word error.
    private static readonly Dictionary<string, string> Spelling = BuildSpelling();

    private static Dictionary<string, string> BuildSpelling()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ok"] = "okay", ["mr"] = "mister", ["mrs"] = "missus", ["dr"] = "doctor", ["vs"] = "versus",
            ["grey"] = "gray", ["greys"] = "grays", ["cheque"] = "check", ["cheques"] = "checks", ["plough"] = "plow",
            ["mould"] = "mold", ["jewellery"] = "jewelry", ["programme"] = "program", ["programmes"] = "programs",
            ["catalogue"] = "catalog", ["dialogue"] = "dialog", ["defence"] = "defense", ["offence"] = "offense",
            ["licence"] = "license", ["practise"] = "practice", ["practised"] = "practiced", ["ageing"] = "aging",
            ["judgement"] = "judgment", ["towards"] = "toward", ["afterwards"] = "afterward", ["whilst"] = "while",
            ["amongst"] = "among", ["learnt"] = "learned", ["spelt"] = "spelled", ["burnt"] = "burned", ["dreamt"] = "dreamed",
            ["leant"] = "leaned", ["spoilt"] = "spoiled", ["kerb"] = "curb", ["tyre"] = "tire", ["tyres"] = "tires",
            ["pyjamas"] = "pajamas", ["sceptic"] = "skeptic", ["sceptical"] = "skeptical", ["aluminium"] = "aluminum",
            ["moustache"] = "mustache", ["storey"] = "story", ["draught"] = "draft", ["gaol"] = "jail", ["axe"] = "ax",
        };
        // -our / -or
        foreach (var stem in new[] { "colo", "hono", "favo", "labo", "neighbo", "behavio", "humo", "harbo", "rumo", "vapo", "valo",
                     "splendo", "odo", "ardo", "parlo", "armo", "clamo", "savo", "endeavo", "flavo", "glamo", "rigo", "tumo", "vigo", "fervo" })
        {
            map[stem + "ur"] = stem + "r";
            map[stem + "urs"] = stem + "rs";
            map[stem + "ured"] = stem + "red";
            map[stem + "uring"] = stem + "ring";
            map[stem + "urite"] = stem + "rite";
            map[stem + "urable"] = stem + "rable";
            map[stem + "urably"] = stem + "rably";
            map[stem + "urful"] = stem + "rful";
            map[stem + "urless"] = stem + "rless";
            map[stem + "urhood"] = stem + "rhood";
        }
        // -re / -er
        foreach (var stem in new[] { "cent", "theat", "met", "lit", "fib", "somb", "lust", "meag", "spect", "calib", "sab" })
        {
            map[stem + "re"] = stem + "er";
            map[stem + "res"] = stem + "ers";
            map[stem + "red"] = stem + "ered";
        }
        // -ise / -ize, a common set
        foreach (var stem in new[] { "real", "recogn", "organ", "apolog", "critic", "emphas", "sympath", "civil", "real", "util", "special",
                     "author", "minim", "maxim", "summar", "categor", "priorit", "visual", "memor", "familiar", "normal", "agon", "patron",
                     "standard", "character", "fantas", "harmon", "jeopard", "mobil", "modern", "neutral", "optim", "personal", "public",
                     "scrutin", "subsid", "symbol", "terror", "theor", "tranquil", "vandal", "colon", "capital", "central", "custom" })
        {
            map[stem + "ise"] = stem + "ize";
            map[stem + "ises"] = stem + "izes";
            map[stem + "ised"] = stem + "ized";
            map[stem + "ising"] = stem + "izing";
            map[stem + "isation"] = stem + "ization";
            map[stem + "isations"] = stem + "izations";
        }
        map["analyse"] = "analyze";
        map["analysed"] = "analyzed";
        map["analysing"] = "analyzing";
        map["paralyse"] = "paralyze";
        map["paralysed"] = "paralyzed";
        // doubled l
        foreach (var stem in new[] { "travel", "cancel", "model", "label", "level", "signal", "fuel", "marvel", "quarrel", "jewel", "dial",
                     "duel", "tunnel", "channel", "counsel", "equal", "total", "rival", "shovel", "travel" })
        {
            map[stem + "led"] = stem + "ed";
            map[stem + "ling"] = stem + "ing";
            map[stem + "ler"] = stem + "er";
            map[stem + "lers"] = stem + "ers";
        }
        map["marvellous"] = "marvelous";
        map["woollen"] = "woolen";
        return map;
    }

    [GeneratedRegex(@"<[^<>]{0,40}>|\[[^\[\]]{0,40}\]")]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"\bhttps?://|\bwww\.(?=\S)")]
    private static partial Regex Urls();

    // "a.m.", "a. m.", and after a number "am", "a m": all "am".
    [GeneratedRegex(@"\b(?<m>[ap])\.\s?m\.?(?!\p{L})|(?<=\d\s?)(?<m>[ap])\s?m\b", RegexOptions.IgnoreCase)]
    private static partial Regex Meridiem();

    [GeneratedRegex(@"\b(\d{1,2}):00\b")]
    private static partial Regex OClockColon();

    [GeneratedRegex(@"\b(\w+)\s+o'?\s?clock\b")]
    private static partial Regex OClockWord();

    [GeneratedRegex(@"\b(\d{1,2}):(\d{2})\b")]
    private static partial Regex Times();

    // British style, "9.30 a.m.": a time, not a decimal, when am or pm follows.
    [GeneratedRegex(@"\b(\d{1,2})\.(\d{2})(?=\s*[ap]m\b)")]
    private static partial Regex DottedTimes();

    [GeneratedRegex(@"(?<symbol>[$£€¥₹])\s?(?<amount>\d[\d,]*(?:\.\d+)?)(?:\s?(?<scale>k|mm|m|bn|b|thousand|million|billion|trillion)\b)?", RegexOptions.IgnoreCase)]
    private static partial Regex Currency();

    [GeneratedRegex(@"(\d)\s?°\s?[cf]?\b|(\d)\s?°")]
    private static partial Regex Degrees();

    [GeneratedRegex(@"(\d)\s?[x×]\s?(\d)")]
    private static partial Regex Dimensions();

    [GeneratedRegex(@"(?<number>\d)\s?(?<unit>kgs?|g|km|cm|mm|ms|mins?|hrs?|secs?|lbs?|mph|kb|mb|gb|tb)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Units();

    [GeneratedRegex(@"\b(\d+)(?:st|nd|rd|th)\b")]
    private static partial Regex OrdinalDigits();

    [GeneratedRegex(@"(?<=\d),(?=\d{3}(?!\d))")]
    private static partial Regex NumberGroups();

    [GeneratedRegex(@"(\d)\.(?=\d)")]
    private static partial Regex DecimalPoint();

    [GeneratedRegex(@"@")]
    private static partial Regex AtSign();

    // A dot between a word and two or more letters: a domain or a file name, not the end of a sentence or "U.S.".
    [GeneratedRegex(@"(?<=[\p{L}\p{N}])\.(?=\p{L}{2,})")]
    private static partial Regex DomainDot();

    // "1." or "1)" at the start of a line or after a sentence: list numbering.
    [GeneratedRegex(@"(?:^|(?<=[.!?:\n]))\s*\d{1,2}[.)](?=\s)", RegexOptions.Multiline)]
    private static partial Regex ListNumbering();

    [GeneratedRegex(@"[^\p{L}\p{N}'\s]+")]
    private static partial Regex NonWord();

    [GeneratedRegex(@"(?<=\p{L})(?=\p{N})|(?<=\p{N})(?=\p{L})")]
    private static partial Regex LetterDigit();

    // A word with what can sit inside it (quill.com, don't, 9:30, 1,250, 2.3.1, priya@x.io, $4.2, 25%), or one punctuation mark.
    [GeneratedRegex(@"[\p{L}\p{N}$£€¥₹#@]+(?:[.'\-:/@_+,&][\p{L}\p{N}]+)*%?|[^\s\p{L}\p{N}]")]
    private static partial Regex StrictToken();
}

/// <summary>Spelled-out numbers to digits: "twenty five" is 25, "one thousand two hundred and fifty" is 1250, "five oh three" is 5 0 3.</summary>
internal static class Numbers
{
    private static readonly Dictionary<string, int> Units = new(StringComparer.Ordinal)
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8,
        ["nine"] = 9, ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14, ["fifteen"] = 15,
        ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19,
    };

    private static readonly Dictionary<string, int> Tens = new(StringComparer.Ordinal)
    {
        ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fourty"] = 40, ["fifty"] = 50, ["sixty"] = 60, ["seventy"] = 70,
        ["eighty"] = 80, ["ninety"] = 90,
    };

    private static readonly Dictionary<string, int> OrdinalUnits = new(StringComparer.Ordinal)
    {
        ["first"] = 1, ["second"] = 2, ["third"] = 3, ["fourth"] = 4, ["fifth"] = 5, ["sixth"] = 6, ["seventh"] = 7, ["eighth"] = 8,
        ["ninth"] = 9, ["tenth"] = 10, ["eleventh"] = 11, ["twelfth"] = 12, ["thirteenth"] = 13, ["fourteenth"] = 14,
        ["fifteenth"] = 15, ["sixteenth"] = 16, ["seventeenth"] = 17, ["eighteenth"] = 18, ["nineteenth"] = 19,
    };

    private static readonly Dictionary<string, int> OrdinalTens = new(StringComparer.Ordinal)
    {
        ["twentieth"] = 20, ["thirtieth"] = 30, ["fortieth"] = 40, ["fiftieth"] = 50, ["sixtieth"] = 60, ["seventieth"] = 70,
        ["eightieth"] = 80, ["ninetieth"] = 90,
    };

    private enum Kind { None, Unit, Teen, Tens, Hundred, Thousand, Ordinal }

    public static List<string> ToDigits(IReadOnlyList<string> tokens)
    {
        var output = new List<string>(tokens.Count);
        var i = 0;
        while (i < tokens.Count)
        {
            if (!StartsNumber(tokens, i))
            {
                output.Add(tokens[i]);
                i++;
                continue;
            }
            var (value, next) = Parse(tokens, i);
            if (next <= i)
            {
                output.Add(tokens[i]); // never drop a word the parser couldn't read
                i++;
                continue;
            }
            output.Add(value.ToString(CultureInfo.InvariantCulture));
            i = next;
        }
        return output;
    }

    private static bool StartsNumber(IReadOnlyList<string> tokens, int i)
    {
        var token = tokens[i];
        if (Units.ContainsKey(token) || Tens.ContainsKey(token) || OrdinalUnits.ContainsKey(token) || OrdinalTens.ContainsKey(token))
            return true;
        if (token == "a" && i + 1 < tokens.Count && tokens[i + 1] is "hundred" or "thousand") return true;
        // "oh" is a zero only between numbers: "five oh three", "nineteen oh five"
        if (token == "oh" && i > 0 && IsNumeric(tokens[i - 1]) && i + 1 < tokens.Count && (IsNumeric(tokens[i + 1]) || tokens[i + 1] == "oh"))
            return true;
        return false;
    }

    private static bool IsNumeric(string token) =>
        token.All(char.IsAsciiDigit) || Units.ContainsKey(token) || Tens.ContainsKey(token) || token == "oh";

    // One number: digits after "and" only follow a hundred or a thousand; a word that can't continue the number starts the next one.
    private static (long Value, int Next) Parse(IReadOnlyList<string> tokens, int start)
    {
        long total = 0, current = 0;
        var last = Kind.None;
        var i = start;
        while (i < tokens.Count)
        {
            var token = tokens[i];
            if (token == "a" && last == Kind.None && i + 1 < tokens.Count && tokens[i + 1] is "hundred" or "thousand")
            {
                current = 1;
                last = Kind.Unit;
                i++;
                continue;
            }
            if ((token == "oh" || token == "zero") && last == Kind.None)
            {
                return (0, i + 1); // a zero is its own digit
            }
            if (Units.TryGetValue(token, out var unit))
            {
                var teen = unit >= 10;
                if (unit == 0) { if (last == Kind.None) return (0, i + 1); break; }
                if (last is Kind.Unit or Kind.Teen or Kind.Ordinal) break;
                if (last == Kind.Tens && (teen || current % 10 != 0)) break;
                if (last == Kind.Hundred && current % 100 != 0) break;
                current += unit;
                last = teen ? Kind.Teen : Kind.Unit;
                i++;
                continue;
            }
            if (Tens.TryGetValue(token, out var tens))
            {
                if (last is Kind.Unit or Kind.Teen or Kind.Tens or Kind.Ordinal) break;
                if (last == Kind.Hundred && current % 100 != 0) break;
                current += tens;
                last = Kind.Tens;
                i++;
                continue;
            }
            if (OrdinalUnits.TryGetValue(token, out var ordinal))
            {
                var teen = ordinal >= 10;
                if (last is Kind.Unit or Kind.Teen or Kind.Ordinal) break;
                if (last == Kind.Tens && (teen || current % 10 != 0)) break;
                current += ordinal;
                i++;
                last = Kind.Ordinal;
                break; // an ordinal ends the number
            }
            if (OrdinalTens.TryGetValue(token, out var ordinalTens))
            {
                if (last is Kind.Unit or Kind.Teen or Kind.Tens or Kind.Ordinal) break;
                current += ordinalTens;
                i++;
                last = Kind.Ordinal;
                break;
            }
            if (token is "hundred" or "hundredth")
            {
                // "nineteen hundred" is 1900; "one hundred five hundred" is two numbers
                if (last is not (Kind.Unit or Kind.Teen or Kind.Tens) || current >= 100) break;
                current *= 100;
                last = Kind.Hundred;
                i++;
                if (token == "hundredth") break;
                continue;
            }
            if (token is "thousand" or "thousandth")
            {
                if (last is not (Kind.Unit or Kind.Teen or Kind.Tens or Kind.Hundred) || current == 0) break;
                if (total > 0 && total % 1_000_000 != 0) break; // a second thousand in one number
                total += current * 1000;
                current = 0;
                last = Kind.Thousand;
                i++;
                if (token == "thousandth") break;
                continue;
            }
            if (token == "and" && last is Kind.Hundred or Kind.Thousand && i + 1 < tokens.Count
                && (Units.ContainsKey(tokens[i + 1]) || Tens.ContainsKey(tokens[i + 1]) || OrdinalUnits.ContainsKey(tokens[i + 1]) || OrdinalTens.ContainsKey(tokens[i + 1]))
                && tokens[i + 1] != "zero")
            {
                i++;
                continue;
            }
            break;
        }
        return (total + current, i);
    }
}
