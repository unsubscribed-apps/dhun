using System.Text.RegularExpressions;

namespace VoxType.Core.Context;

/// <summary>
/// Finds the names and terms in the text around the cursor (an email thread, a Slack channel) so Gemini can spell them:
/// people, companies, products, email and web addresses. Only these terms leave the PC, never the text they came from,
/// and never anything shaped like a secret: no token with a digit in it (passwords like "Welcome2026", one-time codes,
/// account numbers, half of all Google API keys), nothing long, nothing that looks random.
/// </summary>
public static partial class ScreenTerms
{
    /// <summary>Google suggests about 100 vocabulary terms for Live; the dictionary and past fixes come first.</summary>
    public const int DefaultMax = 25;

    private const int MaxTermLength = 40;

    // Capitalized words that say nothing about spelling: greetings, days, UI labels.
    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "I", "I'm", "I'll", "I've", "I'd", "A", "An", "The", "This", "That", "These", "Those", "It", "Its", "We", "You", "He", "She", "They",
        "My", "Our", "Your", "His", "Her", "Their", "Me", "Us", "Them", "And", "But", "Or", "So", "If", "When", "Then", "There", "Here",
        "What", "Why", "How", "Who", "Where", "Which", "Can", "Could", "Would", "Should", "Will", "Do", "Does", "Did", "Is", "Are", "Was",
        "Were", "Be", "Have", "Has", "Had", "Let", "Let's", "Just", "Also", "Not", "No", "Yes", "Ok", "Okay", "Sure", "Please", "Thanks",
        "Thank", "Hi", "Hello", "Hey", "Dear", "Regards", "Best", "Cheers", "Sincerely", "Re", "Fwd", "Fw", "Cc", "Bcc", "To", "From",
        "Subject", "Sent", "Date", "Inbox", "Drafts", "Draft", "Reply", "Forward", "Send", "Search", "Home", "New", "Edit", "View",
        "File", "Help", "Settings", "Chat", "Message", "Messages", "Channel", "Channels", "Threads", "Thread", "Activity", "Today",
        "Tomorrow", "Yesterday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday", "January", "February",
        "March", "April", "May", "June", "July", "August", "September", "October", "November", "December", "Am", "Pm", "In", "On", "At",
        "For", "With", "Of", "By", "As", "All", "Any", "Some", "One", "Two", "More", "Most", "Good", "Great", "Thanks!", "Sounds",
    };

    /// <summary>Spelling hints from the text near the cursor and the window title, the most telling first.</summary>
    public static IReadOnlyList<string> Extract(string? text, string? windowTitle = null, int max = DefaultMax)
    {
        var scores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var spelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        Collect(windowTitle, weight: 2);
        Collect(text, weight: 1);

        return scores
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key.Length)
            .Select(pair => spelling[pair.Key])
            .Take(max)
            .ToList();

        void Collect(string? source, double weight)
        {
            if (string.IsNullOrWhiteSpace(source)) return;

            foreach (Match match in Special().Matches(source)) Add(match.Value.TrimEnd('.', ','), 3 * weight);

            foreach (Match match in CapitalizedRun().Matches(source))
            {
                var words = match.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(word => !Common.Contains(word)).ToList();
                if (words.Count == 0) continue;
                var midSentence = !IsSentenceStart(source, match.Index);
                if (words.Count > 1) Add(string.Join(' ', words), (midSentence ? 2.5 : 1.5) * weight);
                // "Ping Daniel Okafor": the first word may only be capitalized because it starts the sentence.
                if (!midSentence && words.Count > 2) Add(string.Join(' ', words.Skip(1)), 2.5 * weight);
                for (var i = 0; i < words.Count; i++) Add(words[i], (midSentence || i > 0 ? 1.5 : 0.5) * weight);
            }
        }

        void Add(string term, double score)
        {
            term = Whitespace().Replace(term, " ").Trim(); // a line break inside a term must never reach the prompt
            if (term.Length is < 2 or > MaxTermLength || Common.Contains(term) || CountOrTime().IsMatch(term) || LooksSecret(term)) return;
            scores[term] = scores.GetValueOrDefault(term) + score;
            spelling.TryAdd(term, term);
        }
    }

    /// <summary>
    /// Anything a secret could be: a digit anywhere (passwords, codes, keys, account and card numbers), characters names
    /// don't use, or letters that flip case like a random string. Emails and web addresses pass only without digits.
    /// </summary>
    public static bool LooksSecret(string term)
    {
        if (term.Any(char.IsDigit)) return true;
        if (term.Any(c => !(char.IsLetter(c) || c is ' ' or '.' or '-' or '\'' or '’' or '@' or '#' or '&' or '+'))) return true;
        var flips = 0;
        for (var i = 1; i < term.Length; i++)
            if (char.IsLetter(term[i - 1]) && char.IsLetter(term[i]) && char.IsUpper(term[i - 1]) != char.IsUpper(term[i])) flips++;
        return flips > 4; // "PowerPoint", "JavaScript" and "YouTube" flip 2 to 3 times; "XkPqWzTmRb" flips 9
    }

    /// <summary>
    /// True when the window is somewhere nothing should be read: a password manager, or a private browser window.
    /// </summary>
    public static bool IsPrivateWindow(string processName, string? windowTitle)
    {
        if (PasswordManagers.Contains(processName)) return true;
        if (string.IsNullOrEmpty(windowTitle)) return false;
        return windowTitle.Contains("InPrivate", StringComparison.OrdinalIgnoreCase)
            || windowTitle.Contains("Incognito", StringComparison.OrdinalIgnoreCase)
            || windowTitle.Contains("Private Browsing", StringComparison.OrdinalIgnoreCase)
            || windowTitle.Contains("Private Window", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> PasswordManagers = new(StringComparer.OrdinalIgnoreCase)
    {
        "KeePass", "KeePassXC", "1Password", "Bitwarden", "Dashlane", "LastPass", "Enpass", "RoboForm", "NordPass", "Keeper",
        "KeeperPasswordManager", "Proton Pass", "ProtonPass",
    };

    // A capitalized word that only ever starts a sentence is weak evidence of a name.
    private static bool IsSentenceStart(string text, int index)
    {
        var i = index - 1;
        while (i >= 0 && text[i] is ' ' or '\t' or '"' or '“' or '(') i--;
        return i < 0 || text[i] is '.' or '!' or '?' or '\n' or '\r' or ':';
    }

    // Emails, domains, @handles, #tags, camelCase and product names with digits, ACRONYMS.
    [GeneratedRegex(@"[\w.+-]+@[\w-]+(?:\.[\w-]+)+|\b(?:[\w-]+\.)+(?:com|org|net|io|ai|app|dev|co|so|me|ly|gg|tv|us|uk|in|np|xyz|tech|cloud)\b|[@#][\p{L}\p{N}_.-]{2,}|\b\p{Ll}+\p{Lu}[\p{L}\p{N}]*\b|\b\p{Lu}\p{Ll}+\p{Lu}[\p{L}\p{N}]*\b|\b(?=[\p{L}\p{N}-]*\p{N})(?=[\p{L}\p{N}-]*\p{L})[\p{L}\p{N}]+(?:-[\p{L}\p{N}]+)*\b|\b\p{Lu}{2,6}s?\b")]
    private static partial Regex Special();

    // "2nd", "10am", "5k": numbers, not names.
    [GeneratedRegex(@"^\d+(?:st|nd|rd|th|am|pm|s|k|m|x|h)?$", RegexOptions.IgnoreCase)]
    private static partial Regex CountOrTime();

    // "Anya Okafor", "Kubernetes": one to three capitalized words in a row, on one line.
    [GeneratedRegex(@"\b\p{Lu}[\p{Ll}'’]+(?:[ \t]\p{Lu}[\p{Ll}'’]+){0,2}\b")]
    private static partial Regex CapitalizedRun();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
