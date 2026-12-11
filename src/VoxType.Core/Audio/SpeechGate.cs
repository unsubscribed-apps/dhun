using VoxType.Core.Usage;

namespace VoxType.Core.Audio;

public enum SpeechVerdict
{
    /// <summary>Speech was heard: paste the text.</summary>
    Speech,

    /// <summary>Only zeros reached Dhun: a muted or disconnected microphone, or a key released before the mic started.</summary>
    MicSilent,

    /// <summary>Room noise and no words.</summary>
    NoSpeech,

    /// <summary>A word or two from a recording with no clear speech: what models invent from a quiet room. Kept, not pasted.</summary>
    Doubtful,
}

/// <summary>
/// Whether a transcript should be pasted, given what the audio sounded like. Models invent text from silence and steady
/// noise: Live wrote "Quill." from a quiet room (2026-10-14), and Economy wrote "Please review the quarterly financial
/// report by Friday afternoon." from -50 dBFS room noise (Dhun Bench v2, 2026-10-18). A quiet microphone is not a quiet
/// room, though: its voice still rises above the room's own noise, so four or more words with some sound above the
/// room are the speaker's, and words from nothing but steady noise are not.
/// </summary>
public static partial class SpeechGate
{
    public const int TrustedWords = 4;

    public static SpeechVerdict Judge(SpeechStats audio, string transcript)
    {
        if (audio.IsDigitalSilence) return SpeechVerdict.MicSilent;
        if (IsPromptEcho(transcript)) return SpeechVerdict.NoSpeech; // from key clicks, Economy wrote back its own request
        if (audio.HasSpeech) return SpeechVerdict.Speech;
        var words = UsageLog.CountWords(transcript);
        if (words >= TrustedWords && audio.HasSound) return SpeechVerdict.Speech;
        return words == 0 ? SpeechVerdict.NoSpeech : SpeechVerdict.Doubtful;
    }

    /// <summary>The clip model's own instruction coming back as the transcript.</summary>
    public static bool IsPromptEcho(string transcript) =>
        NonLetters().Replace(transcript, "").Equals(NonLetters().Replace(Transcription.ClipProtocol.UserPrompt, ""), StringComparison.OrdinalIgnoreCase);

    [System.Text.RegularExpressions.GeneratedRegex(@"[^\p{L}]")]
    private static partial System.Text.RegularExpressions.Regex NonLetters();
}
