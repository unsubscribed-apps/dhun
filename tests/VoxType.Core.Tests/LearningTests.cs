using VoxType.Core.Editing;
using VoxType.Core.Learning;

namespace VoxType.Core.Tests;

public class LearningTests
{
    private const string Pasted = "Send the invoice through will.com before Friday. ";

    [Fact]
    public void Learns_a_misheard_word_the_speaker_fixed()
    {
        var before = "Hi Priya, " + Pasted;
        var after = "Hi Priya, Send the invoice through quill.com before Friday. ";

        var fix = Assert.Single(CorrectionFinder.Find(Pasted, before, after));
        Assert.Equal("will.com", fix.Heard);
        Assert.Equal("quill.com", fix.Meant);
    }

    [Fact]
    public void Ignores_new_words_rewrites_and_edits_outside_the_dictation()
    {
        var before = "Hi Priya, " + Pasted;
        // Typing more after the dictation is not a fix.
        Assert.Empty(CorrectionFinder.Find(Pasted, before, before + "Thanks!"));
        // A different day is a change of mind, not a mishearing.
        Assert.Empty(CorrectionFinder.Find(Pasted, before, before.Replace("Friday", "Monday")));
        // Editing the greeting isn't about the dictation.
        Assert.Empty(CorrectionFinder.Find(Pasted, before, before.Replace("Priya", "Pria")));
        // Rewriting most of it is an edit, not a spelling.
        Assert.Empty(CorrectionFinder.Find(Pasted, before, "Hi Priya, Please pay the bill via quill.com today. "));
        // Grammar fixes to everyday words teach nothing.
        Assert.Empty(CorrectionFinder.Find("Their going now. ", "Their going now. ", "They're going now. "));
    }

    [Fact]
    public void Learns_a_capital_on_a_name()
    {
        var fix = Assert.Single(CorrectionFinder.Find("Ask dhun about it. ", "Ask dhun about it. ", "Ask Dhun about it. "));
        Assert.Equal("Dhun", fix.Meant);
        Assert.True(CorrectionFinder.IsSpellingFix("cooper netties", "Kubernetes"));
        Assert.True(CorrectionFinder.IsSpellingFix("github", "GitHub"));
        Assert.False(CorrectionFinder.IsSpellingFix("Tuesday", "Friday"));
    }

    [Theory]
    [InlineData("the", "The")] // capitalizing a sentence start is grammar
    [InlineData("for", "four")] // a homophone of an everyday word
    [InlineData("user id", "userId")] // words joined into code
    [InlineData("hunter two", "hunter2")] // digits: numbers change on purpose, and secrets look like this
    [InlineData("config", "config.json()")] // code
    public void Junk_never_becomes_a_learned_fix(string heard, string meant) =>
        Assert.False(CorrectionFinder.IsSpellingFix(heard, meant));

    [Fact]
    public void Remembered_fixes_join_the_dictionary_once()
    {
        var settings = new Settings.AppSettings { Vocabulary = ["Anya"] };
        var fix = new LearnedCorrection { Heard = "will.com", Meant = "quill.com" };

        Assert.Equal(["quill.com"], CorrectionMemory.Remember(settings, [fix]));
        Assert.Empty(CorrectionMemory.Remember(settings, [new LearnedCorrection { Heard = "Will.com", Meant = "quill.com" }]));
        Assert.Equal(["Anya", "quill.com"], settings.Vocabulary);
        Assert.Equal(2, Assert.Single(settings.LearnedCorrections).Count);

        var hints = Context.SessionHints.For(settings, Context.AppKind.Chat, "Ping Daniel Okafor about it", "general - Slack");
        Assert.Equal(Context.WritingStyle.Casual, hints.Style);
        Assert.Contains("Daniel Okafor", hints.ScreenTerms);
        Assert.Equal("quill.com", Assert.Single(hints.Corrections).Meant);

        settings.ScreenHints = false;
        Assert.Empty(Context.SessionHints.For(settings, Context.AppKind.Chat, "Ping Daniel Okafor", null).ScreenTerms);
    }

    [Theory]
    [InlineData("Scratch that.", EditKind.Undo)]
    [InlineData("undo that", EditKind.Undo)]
    [InlineData("Try that again.", EditKind.Retry)]
    [InlineData("Make it shorter.", EditKind.Rewrite)]
    [InlineData("Make that a bit more formal", EditKind.Rewrite)]
    [InlineData("Translate that into Spanish.", EditKind.Rewrite)]
    [InlineData("Turn it into a bulleted list.", EditKind.Rewrite)]
    [InlineData("Fix the grammar.", EditKind.Rewrite)]
    [InlineData("Change Tuesday to Wednesday.", EditKind.Replace)]
    public void Recognizes_spoken_edits(string said, EditKind kind) =>
        Assert.Equal(kind, VoiceEdit.Parse(said, "Let's meet on Tuesday at 3.")?.Kind);

    [Theory]
    [InlineData("Make it happen.")]
    [InlineData("Change the plan to something simpler.")] // "the plan" isn't in the last dictation: it's a sentence to type
    [InlineData("Let's try again tomorrow.")]
    [InlineData("I'll fix it later.")]
    [InlineData("")]
    // Said to an AI assistant, or a longer sentence that only starts like a command (review, 2026-10-14).
    [InlineData("Summarize this article for me.")]
    [InlineData("Fix this.")]
    [InlineData("Try again.")]
    [InlineData("Make it shorter and add a joke about cats.")]
    [InlineData("Rewrite this in a formal tone for my manager please.")]
    [InlineData("Change it to Friday.")] // "it" is everywhere: never a search term
    public void Ordinary_dictation_is_not_an_edit(string said) =>
        Assert.Null(VoiceEdit.Parse(said, "Let's meet on Tuesday at 3. It works for me."));

    [Theory]
    [InlineData("Make it shorter.")]
    [InlineData("Try that again.")]
    [InlineData("Translate that into Spanish.")]
    public void Ai_chats_and_terminals_get_rewrite_and_retry_phrases_as_text(string said)
    {
        Assert.Null(VoiceEdit.Parse(said, "Write a haiku about rain.", Context.AppKind.AiChat));
        Assert.Null(VoiceEdit.Parse(said, "git status", Context.AppKind.Terminal));
        Assert.NotNull(VoiceEdit.Parse(said, "Write a haiku about rain.", Context.AppKind.Email));
    }

    [Fact]
    public void Only_scratch_that_and_try_that_again_are_unmistakable()
    {
        Assert.True(VoiceEdit.Parse("Scratch that.", "Hello there.")!.Unmistakable);
        Assert.True(VoiceEdit.Parse("Try that again.", "Hello there.")!.Unmistakable);
        Assert.False(VoiceEdit.Parse("Delete that.", "Hello there.")!.Unmistakable); // could be a sentence for someone else
        Assert.False(VoiceEdit.Parse("Make it shorter.", "Hello there.")!.Unmistakable);
    }

    [Fact]
    public void Replaces_only_a_single_match_and_keeps_a_sentence_capital()
    {
        Assert.Null(VoiceEdit.Parse("Change Tuesday to Wednesday.", "Tuesday works. See you Tuesday.")); // which one?
        Assert.Null(VoiceEdit.ApplyReplace("Tuesday works. See you Tuesday.", "Tuesday", "Wednesday"));

        var edit = VoiceEdit.Parse("Change Tuesday to Wednesday.", "Tuesday works for me.")!;
        Assert.Equal("Wednesday works for me.", VoiceEdit.ApplyReplace("Tuesday works for me.", edit.Find!, edit.Replacement!));
        Assert.Equal("Quill.com is up", VoiceEdit.ApplyReplace("Will.com is up", "will.com", "quill.com"));
        Assert.Null(VoiceEdit.ApplyReplace("Nothing here", "Tuesday", "Friday"));
    }
}
