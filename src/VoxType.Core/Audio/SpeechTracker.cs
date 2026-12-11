namespace VoxType.Core.Audio;

/// <summary>
/// Follows a live recording, 20 ms at a time: the room's noise (a floor that drops at once and creeps up slowly, so a voice
/// never becomes the floor) and the speech that rises above it. Hands-free mode uses it to stop after a long silence.
/// Not thread-safe: feed it from one thread.
/// </summary>
public sealed class SpeechTracker
{
    private const double FloorRisePerFrame = 0.03; // 1.5 dB a second

    private readonly byte[] _partial = new byte[SpeechDetector.FrameBytes];
    private int _partialLength;
    private double _floor = double.NaN;
    private int _run;
    private long _frames;
    private long _speechFrames;
    private long _lastSpeechFrame = -1;

    public TimeSpan Heard => Frames(_frames);

    public TimeSpan Speech => Frames(_speechFrames);

    public bool HasSpeech => Speech >= SpeechDetector.MinSpeech;

    /// <summary>Time since the last speech, or since the start when nobody has spoken yet.</summary>
    public TimeSpan SinceSpeech => Frames(_lastSpeechFrame < 0 ? _frames : _frames - _lastSpeechFrame);

    public double NoiseFloorDb => double.IsNaN(_floor) ? double.NegativeInfinity : _floor;

    public void Add(ReadOnlySpan<byte> pcm16)
    {
        if (_partialLength > 0)
        {
            var take = Math.Min(pcm16.Length, SpeechDetector.FrameBytes - _partialLength);
            pcm16[..take].CopyTo(_partial.AsSpan(_partialLength));
            _partialLength += take;
            pcm16 = pcm16[take..];
            if (_partialLength < SpeechDetector.FrameBytes) return;
            AddFrame(_partial);
            _partialLength = 0;
        }
        while (pcm16.Length >= SpeechDetector.FrameBytes)
        {
            AddFrame(pcm16[..SpeechDetector.FrameBytes]);
            pcm16 = pcm16[SpeechDetector.FrameBytes..];
        }
        pcm16.CopyTo(_partial);
        _partialLength = pcm16.Length;
    }

    private void AddFrame(ReadOnlySpan<byte> frame)
    {
        _frames++;
        var level = SpeechDetector.LevelDb(frame);
        if (level <= SpeechDetector.SilenceDb)
        {
            _run = 0; // a waking or muted device
            return;
        }

        _floor = double.IsNaN(_floor) || level < _floor ? level : Math.Min(level, _floor + FloorRisePerFrame);
        if (level < SpeechDetector.Threshold(_floor))
        {
            _run = 0;
            return;
        }

        _run++;
        if (_run < SpeechDetector.MinRunFrames) return;
        _speechFrames += _run == SpeechDetector.MinRunFrames ? _run : 1; // a run counts from its first frame once it is long enough
        _lastSpeechFrame = _frames;
    }

    private static TimeSpan Frames(long frames) => TimeSpan.FromMilliseconds(frames * 20);
}
