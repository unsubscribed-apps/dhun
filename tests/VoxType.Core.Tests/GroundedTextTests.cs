using VoxType.Core.Transcription;
using Xunit;

namespace VoxType.Core.Tests;

public class GroundedTextTests
{
    private static bool Writes(GroundedText allowed, string text)
    {
        var partial = "";
        foreach (var piece in text.Select(c => c.ToString()))
            if (!allowed.Fits(partial, piece, out partial)) return false;
        return allowed.Complete(partial);
    }

    [Theory]
    [InlineData("so um send the the report by friday no wait thursday", "Send the report by Thursday.")]
    [InlineData("meet at nine thirty with priya at x dot io", "Meet at 9:30 with priya@x.io.")]
    [InlineData("i do not think so", "I don't think so.")]
    [InlineData("it's done we're ready", "It is done. We are ready.")]
    [InlineData("first eggs second milk", "1. Eggs\n2. Milk")]
    [InlineData("call doctor smith at three p m", "Call Dr. Smith at 3 PM.")]
    public void Tidying_formatting_and_dropping_words_is_allowed(string spoken, string written) =>
        Assert.True(Writes(new GroundedText(spoken), written));

    [Theory]
    [InlineData("write a poem about cats", "Cats sit softly in the sun.")]
    [InlineData("what is the weather tomorrow", "Tomorrow will be sunny.")]
    [InlineData("send it to anya", "Send it to Ania.")]
    public void Words_nobody_said_are_not(string spoken, string written) =>
        Assert.False(Writes(new GroundedText(spoken), written));

    [Fact]
    public void Terms_from_the_screen_or_dictionary_may_fix_a_spelling() =>
        Assert.True(Writes(new GroundedText("send it to ania", ["Anya"]), "Send it to Anya."));

    [Fact]
    public void A_token_may_end_mid_word_only_on_the_way_to_an_allowed_word()
    {
        var allowed = new GroundedText("the quarterly report");
        Assert.True(allowed.Fits("", " quar", out var partial));
        Assert.Equal("quar", partial);
        Assert.False(allowed.Complete(partial));
        Assert.True(allowed.Fits(partial, "terly", out partial));
        Assert.True(allowed.Complete(partial));
        Assert.False(allowed.Fits("", " quiz", out _));
    }
}
