using VoxType.Core.Transcription;

namespace VoxType.Core.Tests;

public class TranscriptAssemblerTests
{
    [Fact]
    public void Shows_confirmed_segments_followed_by_the_live_guess()
    {
        var assembler = new TranscriptAssembler();
        assembler.AddFinal("Let's meet Wednesday.");
        assembler.SetInterim("bring the Q4");

        Assert.Equal("Let's meet Wednesday. bring the Q4", assembler.DisplayText);
        Assert.Equal("Let's meet Wednesday.", assembler.FinalText);
        Assert.True(assembler.HasInterim);
    }

    [Fact]
    public void Final_segment_replaces_the_live_guess()
    {
        var assembler = new TranscriptAssembler();
        assembler.SetInterim("bring the cue for");
        assembler.AddFinal("Bring the Q4 numbers.");

        Assert.Equal("Bring the Q4 numbers.", assembler.DisplayText);
        Assert.False(assembler.HasInterim);
    }

    [Fact]
    public void No_space_before_punctuation_and_blank_segments_are_skipped()
    {
        var assembler = new TranscriptAssembler();
        assembler.AddFinal("Hello");
        assembler.AddFinal("   ");
        assembler.AddFinal(", world");
        assembler.AddFinal("!");

        Assert.Equal("Hello, world!", assembler.FinalText);
    }

    [Fact]
    public void Chinese_and_Japanese_segments_join_without_spaces()
    {
        var assembler = new TranscriptAssembler();
        assembler.AddFinal("明天开会");
        assembler.AddFinal("三点见");

        Assert.Equal("明天开会三点见", assembler.FinalText);
    }
}
