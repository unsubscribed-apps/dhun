using VoxType.Core.Transcription;

namespace VoxType.Core.Tests;

public class TurnProgressTests
{
    // activityEnd went out at 1,000 ms in every case.
    private static TurnProgress Turn(long lastMessage = -1, long lastFinal = -1, long done = -1, bool interim = false, bool final = false) =>
        new(1000, lastMessage, lastFinal, done, interim, final);

    [Fact]
    public void Final_text_then_done_signal_settles_at_once()
    {
        // The normal case from the probe: final text and generationComplete in the same millisecond.
        Assert.True(Turn(lastMessage: 1400, lastFinal: 1400, done: 1400, final: true).IsSettled(1400));
    }

    [Fact]
    public void Done_signal_without_any_text_waits_briefly_for_a_late_final()
    {
        // Silence: only ACTIVITY_END arrives.
        var turn = Turn(lastMessage: 1300, done: 1300);
        Assert.False(turn.IsSettled(1300 + TurnProgress.StragglerMs - 1));
        Assert.True(turn.IsSettled(1300 + TurnProgress.StragglerMs));
    }

    [Fact]
    public void Done_signal_with_an_unconfirmed_guess_waits_for_the_final_then_gives_up()
    {
        var turn = Turn(lastMessage: 1400, done: 1400, interim: true);
        Assert.False(turn.IsSettled(1400 + TurnProgress.StragglerMs));
        Assert.False(turn.IsSettled(1400 + TurnProgress.PendingFinalMs - 1));
        Assert.True(turn.IsSettled(1400 + TurnProgress.PendingFinalMs));
    }

    [Fact]
    public void Without_a_done_signal_a_final_needs_a_moment_of_quiet()
    {
        var turn = Turn(lastMessage: 1400, lastFinal: 1400, final: true);
        Assert.False(turn.IsSettled(1400 + TurnProgress.QuietAfterFinalMs - 1));
        Assert.True(turn.IsSettled(1400 + TurnProgress.QuietAfterFinalMs));
    }

    [Fact]
    public void A_final_from_before_activity_end_does_not_count_as_the_closing_one()
    {
        var turn = Turn(lastMessage: 900, lastFinal: 900, final: true);
        Assert.False(turn.IsSettled(1000 + TurnProgress.QuietAfterFinalMs));
        Assert.True(turn.IsSettled(1000 + TurnProgress.SilenceMs));
    }

    [Fact]
    public void A_silent_server_is_given_up_on_after_the_silence_limit()
    {
        var turn = Turn(lastMessage: 1200, interim: true);
        Assert.False(turn.IsSettled(1200 + TurnProgress.SilenceMs - 1));
        Assert.True(turn.IsSettled(1200 + TurnProgress.SilenceMs));
    }
}
