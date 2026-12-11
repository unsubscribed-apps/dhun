namespace VoxType.Core.Transcription;

/// <summary>
/// One push-to-talk dictation. Start it the moment the key goes down, feed it microphone audio, then finish or cancel it.
/// <see cref="TranscriptionSessions.Start"/> picks the implementation from the model id.
/// </summary>
public interface ITranscriptionSession : IAsyncDisposable
{
    /// <summary>Text so far, while the speaker talks. Raised off the UI thread; sessions without live text never raise it.</summary>
    event Action<string>? TranscriptChanged;

    /// <summary>Queue 16 kHz mono 16-bit PCM. Safe to call from the audio thread.</summary>
    void AddAudio(ReadOnlySpan<byte> pcm16);

    /// <summary>The speaker is done: wait for the final text. Throws <see cref="TranscriptionException"/> when there is none.</summary>
    Task<TranscriptionResult> FinishAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>Drop the dictation: nothing more is sent and no text is returned.</summary>
    void Cancel();
}
