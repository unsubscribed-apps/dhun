namespace VoxType.Core.Context;

/// <summary>What kind of app the text goes into. It decides the writing style.</summary>
public enum AppKind
{
    Other,

    /// <summary>Slack, Teams, Discord, WhatsApp and the like.</summary>
    Chat,

    /// <summary>Email and documents: Outlook, Gmail, Word, Google Docs, Notion.</summary>
    Email,

    /// <summary>ChatGPT, Claude, Gemini, Cursor: text that becomes a prompt.</summary>
    AiChat,

    Terminal,
}

/// <summary>How dictated text is written for an app.</summary>
public enum WritingStyle
{
    /// <summary>Full sentences with capitals and periods, as Gemini writes them.</summary>
    Formal,

    /// <summary>No period at the end of a one-line message.</summary>
    Casual,

    /// <summary>Casual, and sentences start in lowercase.</summary>
    Lowercase,

    /// <summary>Rambling speech becomes a clear, organized prompt for an AI assistant.</summary>
    Prompt,
}

/// <summary>
/// Tells apps apart by process name (on a Mac, the app's executable name), and web apps by the browser's window title.
/// </summary>
public static class AppCatalog
{
    private static readonly HashSet<string> Terminals = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "OpenConsole", "conhost", "cmd", "powershell", "pwsh", "wt",
        "alacritty", "wezterm-gui", "mintty", "ConEmu", "ConEmu64", "Tabby", "Hyper", "kitty", "Warp",
        "Terminal", "iTerm2", "ghostty", "wezterm",
    };

    private static readonly HashSet<string> ChatApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "slack", "ms-teams", "teams", "discord", "whatsapp", "WhatsApp.Root", "telegram", "signal", "skype",
        "mattermost", "element", "messenger", "zoom", "beeper",
        "MSTeams", "Microsoft Teams", "zoom.us", "Messages",
    };

    private static readonly HashSet<string> EmailApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "outlook", "olk", "hxoutlook", "thunderbird", "mailspring", "winword", "notion", "onenote", "superhuman",
        "Microsoft Outlook", "Mail", "Microsoft Word", "Microsoft OneNote", "Spark Desktop",
    };

    private static readonly HashSet<string> AiApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "chatgpt", "claude", "cursor", "windsurf", "perplexity", "copilot",
    };

    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "arc", "opera", "vivaldi", "zen", "librewolf", "chromium", "thorium", "floorp", "waterfox",
    };

    // The site's name is usually the last part of a tab title: "Inbox (3) - me@gmail.com - Gmail".
    private static readonly (string Name, AppKind Kind)[] Sites =
    [
        ("ChatGPT", AppKind.AiChat), ("Claude", AppKind.AiChat), ("Gemini", AppKind.AiChat), ("Google Gemini", AppKind.AiChat),
        ("Perplexity", AppKind.AiChat), ("Copilot", AppKind.AiChat), ("Microsoft Copilot", AppKind.AiChat), ("Grok", AppKind.AiChat),
        ("DeepSeek", AppKind.AiChat), ("Le Chat", AppKind.AiChat), ("Poe", AppKind.AiChat), ("Meta AI", AppKind.AiChat),
        ("Slack", AppKind.Chat), ("WhatsApp", AppKind.Chat), ("Discord", AppKind.Chat), ("Messenger", AppKind.Chat),
        ("Telegram", AppKind.Chat), ("Telegram Web", AppKind.Chat), ("Microsoft Teams", AppKind.Chat), ("Google Chat", AppKind.Chat),
        ("Gmail", AppKind.Email), ("Outlook", AppKind.Email), ("Outlook.com", AppKind.Email), ("Mail", AppKind.Email),
        ("Yahoo Mail", AppKind.Email), ("Proton Mail", AppKind.Email), ("Fastmail", AppKind.Email), ("Superhuman", AppKind.Email),
        ("Google Docs", AppKind.Email), ("Microsoft Word", AppKind.Email), ("Word", AppKind.Email), ("Notion", AppKind.Email),
    ];

    private static readonly string[] Separators = [" - ", " — ", " – ", " | "];

    public static AppKind Classify(string? processName, string? windowTitle)
    {
        var process = processName?.Trim() ?? "";
        if (Terminals.Contains(process)) return AppKind.Terminal;
        if (ChatApps.Contains(process)) return AppKind.Chat;
        if (EmailApps.Contains(process)) return AppKind.Email;
        if (AiApps.Contains(process)) return AppKind.AiChat;
        return Browsers.Contains(process) ? FromTitle(windowTitle) : AppKind.Other;
    }

    /// <summary>The kind of web app in a browser tab, read from the end of its title.</summary>
    public static AppKind FromTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return AppKind.Other;
        var parts = title.Replace('​', ' ').Split(Separators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (var i = parts.Length - 1; i >= 0; i--)
        {
            var part = StripCount(parts[i]);
            foreach (var (name, kind) in Sites)
            {
                if (part.Equals(name, StringComparison.OrdinalIgnoreCase)) return kind;
            }
        }
        return AppKind.Other;
    }

    // "(3) WhatsApp" -> "WhatsApp"
    private static string StripCount(string part)
    {
        if (!part.StartsWith('(')) return part;
        var close = part.IndexOf(')');
        return close > 0 && close < part.Length - 1 ? part[(close + 1)..].Trim() : part;
    }
}
