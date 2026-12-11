using VoxType.Core.Input;

namespace VoxType.Core.Tests;

public class HotkeyGestureTests
{
    private static TimeSpan Ms(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    [Fact]
    public void Hold_then_release_starts_and_stops()
    {
        var gesture = new HotkeyGesture();
        Assert.Equal(GestureAction.Start, gesture.TriggerDown(Ms(0)));
        Assert.Equal(GestureAction.Stop, gesture.TriggerUp(Ms(800)));
        Assert.Equal(GesturePhase.Idle, gesture.Phase);
    }

    [Fact]
    public void Keyboard_auto_repeat_is_ignored()
    {
        var gesture = new HotkeyGesture();
        gesture.TriggerDown(Ms(0));
        Assert.Equal(GestureAction.None, gesture.TriggerDown(Ms(500)));
        Assert.Equal(GestureAction.None, gesture.TriggerDown(Ms(530)));
        Assert.Equal(GestureAction.Stop, gesture.TriggerUp(Ms(900)));
    }

    [Fact]
    public void Single_short_tap_cancels_once_the_double_tap_window_passes()
    {
        var gesture = new HotkeyGesture();
        gesture.TriggerDown(Ms(0));
        Assert.Equal(GestureAction.None, gesture.TriggerUp(Ms(100)));
        Assert.Equal(Ms(450), gesture.Deadline);
        Assert.Equal(GestureAction.None, gesture.Timeout(Ms(300)));
        Assert.Equal(GestureAction.Cancel, gesture.Timeout(Ms(450)));
        Assert.Equal(GesturePhase.Idle, gesture.Phase);
        Assert.Null(gesture.Deadline);
    }

    [Fact]
    public void Double_tap_enters_hands_free_and_the_next_tap_stops()
    {
        var gesture = new HotkeyGesture();
        Assert.Equal(GestureAction.Start, gesture.TriggerDown(Ms(0)));
        Assert.Equal(GestureAction.None, gesture.TriggerUp(Ms(90)));
        Assert.Equal(GestureAction.EnterHandsFree, gesture.TriggerDown(Ms(250)));
        Assert.Equal(GestureAction.None, gesture.TriggerUp(Ms(330)));
        Assert.Equal(GesturePhase.HandsFree, gesture.Phase);
        Assert.Null(gesture.Deadline);

        Assert.Equal(GestureAction.None, gesture.OtherKeyDown()); // typing does not end hands-free
        Assert.Equal(GestureAction.Stop, gesture.TriggerDown(Ms(5000)));
        Assert.Equal(GestureAction.None, gesture.TriggerUp(Ms(5080)));
        Assert.Equal(GesturePhase.Idle, gesture.Phase);
    }

    [Fact]
    public void Another_key_during_a_hold_cancels_like_a_ctrl_shortcut()
    {
        var gesture = new HotkeyGesture();
        gesture.TriggerDown(Ms(0));
        Assert.Equal(GestureAction.Cancel, gesture.OtherKeyDown());
        Assert.Equal(GestureAction.None, gesture.TriggerUp(Ms(200)));
        Assert.Equal(GesturePhase.Idle, gesture.Phase);
    }

    [Fact]
    public void Escape_cancels_hands_free()
    {
        var gesture = new HotkeyGesture();
        gesture.TriggerDown(Ms(0));
        gesture.TriggerUp(Ms(80));
        gesture.TriggerDown(Ms(200));
        gesture.TriggerUp(Ms(260));
        Assert.Equal(GestureAction.Cancel, gesture.Escape());
        Assert.Equal(GesturePhase.Idle, gesture.Phase);
        Assert.Equal(GestureAction.None, gesture.Escape());
    }

    [Fact]
    public void Reset_while_the_key_is_held_ignores_the_release_and_allows_a_new_start()
    {
        var gesture = new HotkeyGesture();
        gesture.TriggerDown(Ms(0));
        gesture.Reset(); // e.g. the recording hit the length cap
        Assert.Equal(GestureAction.None, gesture.TriggerUp(Ms(2000)));
        Assert.Equal(GestureAction.Start, gesture.TriggerDown(Ms(3000)));
    }

    [Fact]
    public void A_press_after_a_tap_timed_out_unnoticed_starts_a_fresh_dictation()
    {
        // The tap's timer never ran (review, 2026-10-14): the mic stayed open and the next press, minutes later,
        // used to enter hands-free and paste everything since.
        var gesture = new HotkeyGesture();
        gesture.TriggerDown(Ms(0));
        gesture.TriggerUp(Ms(100));
        Assert.Equal(GestureAction.Restart, gesture.TriggerDown(Ms(60_000)));
        Assert.Equal(GesturePhase.Holding, gesture.Phase);
        Assert.Equal(GestureAction.Stop, gesture.TriggerUp(Ms(61_000)));
    }

    [Fact]
    public void A_key_down_long_after_the_last_means_the_release_was_lost()
    {
        var gesture = new HotkeyGesture();
        gesture.TriggerDown(Ms(0));
        gesture.TriggerDown(Ms(500)); // auto-repeat
        Assert.False(gesture.ReleaseWasLost(Ms(1000)));
        Assert.True(gesture.ReleaseWasLost(Ms(5000))); // Win+L or a UAC prompt took the key-up

        gesture.ResetAll(); // the session locked
        Assert.False(gesture.IsTriggerDown);
        Assert.Equal(GestureAction.Start, gesture.TriggerDown(Ms(6000)));
    }
}
