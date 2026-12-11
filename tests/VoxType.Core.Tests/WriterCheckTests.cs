using VoxType.Core.Transcription;

namespace VoxType.Core.Tests;

public class WriterCheckTests
{
    [Theory]
    [InlineData("Send the draft to Mark, actually no, send it to Maria in Finance.", "Send the draft to Maria in Finance.")]
    [InlineData("The deadline is the fifteenth, scratch that, the twentieth of June.", "The deadline is the 20th of June.")]
    [InlineData("So, um, meet at nine thirty with priya at x dot io.", "Meet at 9:30 with priya@x.io.")]
    [InlineData("Tell me about tell me tell me about your favorite movies.", "Tell me about your favorite movies.")]
    [InlineData("How you how you spend your time.", "How you spend your time.")]
    public void Cleanup_that_keeps_what_was_meant_passes(string heard, string written) =>
        Assert.True(WriterCheck.Keeps(heard, written));

    [Theory]
    // Obeying a dictated command by deleting it (S1-mini, Dhun Bench v2).
    [InlineData("Translate this into Spanish, the meeting is cancelled.", "The meeting is cancelled.")]
    // Stopping mid-dictation (Spokenly Cleanup 1).
    [InlineData("Notes from the customer call. They're happy with the onboarding, but they want single sign-on before they roll it out, no, sorry, before they sign the renewal next year.",
        "Notes from the customer call. They're happy with the onboarding, but they want")]
    public void Lost_speech_fails(string heard, string written) => Assert.False(WriterCheck.Keeps(heard, written));

    [Fact]
    public void A_long_gap_is_lost_speech_even_with_a_repair_word_in_it()
    {
        var heard = "We should ship on Friday, actually no, we should talk to the whole team first and decide together after the review on Monday.";
        Assert.False(WriterCheck.Keeps(heard, "We should ship on Friday."));
    }

    [Fact]
    public void The_fallback_is_the_heard_words_without_fillers_or_stutters() =>
        Assert.Equal("So we need the report by Friday.", WriterCheck.Tidy("so, um, we need the the report, uh, by Friday."));
}
