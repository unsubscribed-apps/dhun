namespace VoxType.Core.Input;

public enum GestureAction
{
    None,
    Start,
    Stop,
    Cancel,
    EnterHandsFree,

    /// <summary>A lone tap timed out unnoticed and a new press began: drop the tap's dictation, then start a new one.</summary>
    Restart,
}

public enum GesturePhase
{
    Idle,
    Holding,
    AwaitingSecondTap,
    HandsFree,
}

/// <summary>
/// Turns trigger-key events into dictation actions:
/// hold to talk; double-tap for hands-free, then one tap to stop; Esc, or another key during a hold, cancels.
/// Pure logic: the caller passes timestamps and calls <see cref="Timeout"/> once <see cref="Deadline"/> passes. Whenever an
/// event leaves a deadline set, the caller must (re)arm its timer, even when the event's action is <see cref="GestureAction.None"/>.
/// </summary>
public sealed class HotkeyGesture
{
    private TimeSpan _pressedAt;
    private bool _handsFreeArmed;

    /// <summary>A press shorter than this is a tap, not a hold.</summary>
    public TimeSpan TapMax { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>How long after a tap a second tap still counts as a double-tap.</summary>
    public TimeSpan DoubleTapWindow { get; init; } = TimeSpan.FromMilliseconds(350);

    /// <summary>
    /// Key-downs closer together than this while the key is held are auto-repeat. Windows waits at most a second before
    /// repeating, so a later key-down means the release was lost (Win+L or a UAC prompt took the keyboard mid-press).
    /// </summary>
    public TimeSpan RepeatGap { get; init; } = TimeSpan.FromMilliseconds(1200);

    public GesturePhase Phase { get; private set; } = GesturePhase.Idle;

    /// <summary>When set, call <see cref="Timeout"/> at or after this time.</summary>
    public TimeSpan? Deadline { get; private set; }

    /// <summary>The trigger key is physically down, as far as the key events say.</summary>
    public bool IsTriggerDown { get; private set; }

    /// <summary>The last trigger-key event (a press, an auto-repeat or a release).</summary>
    public TimeSpan LastTriggerEvent { get; private set; }

    /// <summary>True when a key-down at <paramref name="now"/> means the key's release was never seen.</summary>
    public bool ReleaseWasLost(TimeSpan now) => IsTriggerDown && now - LastTriggerEvent > RepeatGap;

    public GestureAction TriggerDown(TimeSpan now)
    {
        if (IsTriggerDown)
        {
            LastTriggerEvent = now;
            return GestureAction.None; // keyboard auto-repeat
        }
        IsTriggerDown = true;
        LastTriggerEvent = now;

        switch (Phase)
        {
            case GesturePhase.Idle:
                Phase = GesturePhase.Holding;
                _pressedAt = now;
                return GestureAction.Start;

            case GesturePhase.AwaitingSecondTap when Deadline is { } deadline && now >= deadline:
                // The tap timed out before its timer ran. This press starts a dictation of its own.
                Phase = GesturePhase.Holding;
                Deadline = null;
                _pressedAt = now;
                return GestureAction.Restart;

            case GesturePhase.AwaitingSecondTap:
                Phase = GesturePhase.HandsFree;
                Deadline = null;
                _handsFreeArmed = false;
                return GestureAction.EnterHandsFree;

            case GesturePhase.HandsFree when _handsFreeArmed:
                Reset();
                return GestureAction.Stop;

            default:
                return GestureAction.None;
        }
    }

    public GestureAction TriggerUp(TimeSpan now)
    {
        if (!IsTriggerDown) return GestureAction.None;
        IsTriggerDown = false;
        LastTriggerEvent = now;

        switch (Phase)
        {
            case GesturePhase.Holding when now - _pressedAt < TapMax:
                // Too short to be speech. Wait briefly in case a second tap makes it a double-tap.
                Phase = GesturePhase.AwaitingSecondTap;
                Deadline = now + DoubleTapWindow;
                return GestureAction.None;

            case GesturePhase.Holding:
                Reset();
                return GestureAction.Stop;

            case GesturePhase.HandsFree:
                _handsFreeArmed = true; // the release of the second tap; the next press stops
                return GestureAction.None;

            default:
                return GestureAction.None;
        }
    }

    /// <summary>Another key went down. During a hold that means a shortcut like Ctrl+C, so cancel.</summary>
    public GestureAction OtherKeyDown()
    {
        if (Phase is not (GesturePhase.Holding or GesturePhase.AwaitingSecondTap)) return GestureAction.None;
        Reset();
        return GestureAction.Cancel;
    }

    public GestureAction Escape()
    {
        if (Phase == GesturePhase.Idle) return GestureAction.None;
        Reset();
        return GestureAction.Cancel;
    }

    public GestureAction Timeout(TimeSpan now)
    {
        if (Phase != GesturePhase.AwaitingSecondTap || Deadline is not { } deadline || now < deadline) return GestureAction.None;
        Reset();
        return GestureAction.Cancel;
    }

    /// <summary>Back to idle, e.g. when a recording hits the length cap. The physical key state is kept.</summary>
    public void Reset()
    {
        Phase = GesturePhase.Idle;
        Deadline = null;
        _handsFreeArmed = false;
    }

    /// <summary>Forget the key too: the session was locked, so its release will never arrive.</summary>
    public void ResetAll()
    {
        Reset();
        IsTriggerDown = false;
    }
}
