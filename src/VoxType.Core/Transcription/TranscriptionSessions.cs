namespace VoxType.Core.Transcription;

/// <summary>
/// Picks the session for a model: the Live WebSocket for "-live" models, the on-PC engine for "local/" models, one clip
/// upload for the rest.
/// </summary>
public static class TranscriptionSessions
{
    /// <summary>
    /// Starts a session on this PC (Private mode). Set by the app at startup, since the local models live outside Core;
    /// null where they aren't available.
    /// </summary>
    public static Func<TranscriptionOptions, ITranscriptionSession>? LocalFactory { get; set; }

    /// <summary>Whether the local engine can run now: its models are installed. Set with <see cref="LocalFactory"/>.</summary>
    public static Func<bool>? LocalReady { get; set; }

    public static ITranscriptionSession Start(TranscriptionOptions options)
    {
        if (IsLocal(options.Model))
            return LocalFactory is { } local && LocalReady?.Invoke() != false
                ? local(options)
                : throw new TranscriptionException("Private mode isn't installed. Download it in Settings > Dictation.", TranscriptionErrorKind.Local);
        return IsLive(options.Model) ? LiveTranscriptionSession.Start(options) : ClipTranscriptionSession.Start(options);
    }

    /// <summary>Check the key against the model the dictation will use. Sends no audio. Local models need no key.</summary>
    public static Task TestAsync(TranscriptionOptions options, CancellationToken cancellationToken = default) =>
        IsLocal(options.Model) ? Task.CompletedTask
        : IsLive(options.Model) ? LiveTranscriptionSession.TestAsync(options, cancellationToken)
        : ClipTranscriptionSession.TestAsync(options, cancellationToken);

    /// <summary>Live models stream words while you talk; the others return text only after you let go.</summary>
    public static bool IsLive(string model) => model.Trim().EndsWith("-live", StringComparison.OrdinalIgnoreCase);

    /// <summary>Models that run on this PC: nothing is sent anywhere, and no key is needed.</summary>
    public static bool IsLocal(string model) => model.Trim().StartsWith(LocalPrefix, StringComparison.OrdinalIgnoreCase);

    public const string LocalPrefix = "local/";

    /// <summary>
    /// Gemini ends a Live session at 10 minutes; a clip has to fit in one 20 MB request; the local engine keeps its audio in
    /// memory, so it stops at 10 minutes too.
    /// </summary>
    public static TimeSpan MaxDuration(string model) =>
        IsLive(model) ? TimeSpan.FromSeconds(570) : IsLocal(model) ? TimeSpan.FromMinutes(10) : ClipTranscriptionSession.MaxDuration;
}
