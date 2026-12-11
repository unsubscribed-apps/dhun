using VoxType.Core.Context;

namespace VoxType.Core.Tests;

public class ContextTests
{
    [Theory]
    [InlineData("slack", "", AppKind.Chat)]
    [InlineData("ms-teams", "", AppKind.Chat)]
    [InlineData("OUTLOOK", "", AppKind.Email)]
    [InlineData("WINWORD", "", AppKind.Email)]
    [InlineData("Cursor", "", AppKind.AiChat)]
    [InlineData("WindowsTerminal", "", AppKind.Terminal)]
    [InlineData("notepad", "notes.txt - Notepad", AppKind.Other)]
    [InlineData("chrome", "Inbox (3) - me@gmail.com - Gmail - Google Chrome", AppKind.Email)]
    [InlineData("msedge", "general (Channel) - Acme - Slack - Microsoft​ Edge", AppKind.Chat)]
    [InlineData("chrome", "ChatGPT - Google Chrome", AppKind.AiChat)]
    [InlineData("firefox", "Debugging help - Claude — Mozilla Firefox", AppKind.AiChat)]
    [InlineData("chrome", "(2) WhatsApp - Google Chrome", AppKind.Chat)]
    [InlineData("chrome", "Notes about Claude - Google Docs - Google Chrome", AppKind.Email)]
    [InlineData("chrome", "Weather in Kathmandu - Google Search - Google Chrome", AppKind.Other)]
    public void Tells_apps_apart_by_process_and_tab_title(string process, string title, AppKind expected) =>
        Assert.Equal(expected, AppCatalog.Classify(process, title));

    [Fact]
    public void Casual_drops_the_closing_period_only()
    {
        Assert.Equal("Sounds good, see you at 3", StyleRules.Apply("Sounds good, see you at 3.", WritingStyle.Casual));
        Assert.Equal("Can you send it?", StyleRules.Apply("Can you send it?", WritingStyle.Casual));
        Assert.Equal("Wait for it...", StyleRules.Apply("Wait for it...", WritingStyle.Casual));
        Assert.Equal("1. Book the flight.\n2. Send the agenda.", StyleRules.Apply("1. Book the flight.\n2. Send the agenda.", WritingStyle.Casual));
        Assert.Equal("Formal stays.", StyleRules.Apply("Formal stays.", WritingStyle.Formal));
    }

    [Fact]
    public void Lowercase_keeps_names_acronyms_and_I()
    {
        Assert.Equal("sounds good. see you at 3", StyleRules.Apply("Sounds good. See you at 3.", WritingStyle.Lowercase));
        Assert.Equal("I think so. iPhone works", StyleRules.Apply("I think so. iPhone works.", WritingStyle.Lowercase));
        Assert.Equal("Priya is in. NASA called", StyleRules.Apply("Priya is in. NASA called.", WritingStyle.Lowercase, ["Priya Shah"]));
    }

    [Fact]
    public void Finds_names_and_terms_near_the_cursor()
    {
        const string thread = """
            Hi Rabin,
            Thanks for the update. Anya Okafor will review the Kubernetes rollout on Tuesday.
            Please send the invoice through quill.com and copy priya@acme.io. The v2 dashboard is ready.
            Best,
            Daniel
            """;
        var terms = ScreenTerms.Extract(thread, "Re: Q4 invoice - Outlook");

        Assert.Contains("Anya Okafor", terms);
        Assert.Contains("Kubernetes", terms);
        Assert.Contains("quill.com", terms);
        Assert.Contains("priya@acme.io", terms);
        Assert.DoesNotContain("Q4", terms); // nothing with a digit leaves the PC
        Assert.DoesNotContain("v2", terms);
        Assert.DoesNotContain("Thanks", terms);
        Assert.DoesNotContain("Tuesday", terms);
        Assert.DoesNotContain("Best", terms);
        Assert.DoesNotContain("Please", terms);
    }

    [Fact]
    public void Nothing_shaped_like_a_secret_becomes_a_hint()
    {
        // A password in a thread, an API key in a .env file, codes and numbers. The key is fake, and shorter than a real
        // one so secret scanners don't flag it.
        const string screen = """
            Your temp password: Welcome2026 (change it after login).
            GEMINI_API_KEY=AIzaSyDxKm-PqRtW-ZvBnLsVhQeJcTyFgUoIa
            Code G-123456. Card 4242 4242 4242 4242. Token XkPqWzTmRbVnLsQe
            Meeting with Kaitlyn Okafor at Kandl.
            """;
        var terms = ScreenTerms.Extract(screen, "notes.env - Notepad");

        Assert.Contains("Kaitlyn Okafor", terms);
        Assert.Contains("Kandl", terms);
        Assert.DoesNotContain(terms, term => term.Any(char.IsDigit));
        Assert.DoesNotContain(terms, term => term.Contains("AIza", StringComparison.Ordinal) || term.Contains("XkPq", StringComparison.Ordinal));
        Assert.True(ScreenTerms.LooksSecret("Summer2026"));
        Assert.False(ScreenTerms.LooksSecret("PowerPoint"));
        Assert.False(ScreenTerms.LooksSecret("kaitlyn@kandl.com"));
        Assert.True(ScreenTerms.IsPrivateWindow("msedge", "Bank login - [InPrivate] - Microsoft Edge"));
        Assert.True(ScreenTerms.IsPrivateWindow("KeePassXC", "Passwords.kdbx - KeePassXC"));
        Assert.False(ScreenTerms.IsPrivateWindow("chrome", "Inbox - Gmail - Google Chrome"));
    }

    [Fact]
    public void Screen_terms_stay_few_and_skip_numbers()
    {
        var many = string.Join(" and ", Enumerable.Range(0, 100).Select(i => $"Name{i} Person{i}"));
        Assert.True(ScreenTerms.Extract("meet " + many).Count <= ScreenTerms.DefaultMax);
        Assert.Empty(ScreenTerms.Extract("see you at 10am on the 2nd, 5k steps"));
        Assert.Empty(ScreenTerms.Extract(null));
    }
}
