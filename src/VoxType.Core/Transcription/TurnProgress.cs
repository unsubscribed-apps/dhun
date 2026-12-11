namespace VoxType.Core.Transcription;

/// <summary>
/// What Gemini has sent since activityEnd went out, and whether the final text is in. Pure, so the timing rules are unit-tested.
/// From probe runs (docs/gemini-live.md): the final text, generationComplete and ACTIVITY_END arrive together about 0.4 s
/// after activityEnd; with no speech only ACTIVITY_END comes. Google does not guarantee the order of transcription messages.
/// </summary>
/// <param name="SentMs">When activityEnd went out.</param>
/// <param name="LastMessageMs">Last server message, or -1.</param>
/// <param name="LastFinalMs">Last confirmed text, or -1.</param>
/// <param name="DoneMs">First end signal (generationComplete or ACTIVITY_END) after activityEnd, or -1.</param>
/// <param name="HasInterim">A live guess is still waiting for its confirmed version.</param>
/// <param name="HasFinal">Some confirmed text has arrived.</param>
internal readonly record struct TurnProgress(long SentMs, long LastMessageMs, long LastFinalMs, long DoneMs, bool HasInterim, bool HasFinal)
{
    /// <summary>Gemini is done but sent no text: allow a late final this long before calling it silence.</summary>
    public const long StragglerMs = 250;

    /// <summary>Gemini is done but a live guess is unconfirmed: wait this long for the confirmed text, then use the guess.</summary>
    public const long PendingFinalMs = 800;

    /// <summary>No end signal: confirmed text followed by this much quiet counts as done.</summary>
    public const long QuietAfterFinalMs = 500;

    /// <summary>No end signal and nothing new for this long: stop waiting and use what there is.</summary>
    public const long SilenceMs = 2500;

    public bool IsSettled(long nowMs)
    {
        if (DoneMs >= 0)
        {
            var sinceDone = nowMs - DoneMs;
            if (!HasInterim && (HasFinal || sinceDone >= StragglerMs)) return true;
            if (sinceDone >= PendingFinalMs) return true;
        }

        var quietMs = nowMs - Math.Max(LastMessageMs, SentMs);
        if (LastFinalMs >= SentMs && !HasInterim && quietMs >= QuietAfterFinalMs) return true;
        return quietMs >= SilenceMs;
    }
}
