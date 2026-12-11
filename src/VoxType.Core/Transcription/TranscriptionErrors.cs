namespace VoxType.Core.Transcription;

public enum TranscriptionErrorKind
{
    Network,
    InvalidKey,
    Quota,
    ModelUnavailable,
    Timeout,
    NoSpeech,
    Protocol,

    /// <summary>Private mode's models are missing, damaged or failed on this PC. The message says which.</summary>
    Local,
}

public sealed class TranscriptionException(string message, TranscriptionErrorKind kind, Exception? inner = null)
    : Exception(message, inner)
{
    public TranscriptionErrorKind Kind { get; } = kind;

    /// <summary>Short, plain message for the overlay. <see cref="Exception.Message"/> keeps the server's detail.</summary>
    public string UserMessage => Kind switch
    {
        TranscriptionErrorKind.InvalidKey => "Gemini rejected the API key. Check it in Settings.",
        TranscriptionErrorKind.Quota => "Gemini quota reached. Wait a moment or check billing in Google AI Studio.",
        TranscriptionErrorKind.ModelUnavailable => "Gemini couldn't find this engine's model. Google may have retired it: try the other engine, or update Dhun.",
        TranscriptionErrorKind.Network => "Can't reach Gemini. Check your internet connection.",
        TranscriptionErrorKind.Timeout => "Gemini didn't respond in time. Try again.",
        TranscriptionErrorKind.NoSpeech => "No speech detected. Check your microphone.",
        _ => Message,
    };
}
