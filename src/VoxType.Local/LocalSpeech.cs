using VoxType.Core.Transcription;

namespace VoxType.Local;

/// <summary>Plugs Private mode into <see cref="TranscriptionSessions"/>, which lives in Core and can't see the models.</summary>
public static class LocalSpeech
{
    public static void Register(LocalEngine? engine = null)
    {
        var use = engine ?? LocalEngine.Shared;
        TranscriptionSessions.LocalFactory = options => LocalTranscriptionSession.Start(options, use);
        TranscriptionSessions.LocalReady = () => engine is not null || LocalModels.Installed;
    }
}
