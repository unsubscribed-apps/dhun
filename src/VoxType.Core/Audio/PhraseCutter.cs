namespace VoxType.Core.Audio;

/// <summary>
/// Cuts a live recording into phrases at the speaker's pauses, so the local engine can transcribe each one while the
/// speaker goes on talking and only the last is left when the key comes up. Parakeet costs about 0.1 s per second of
/// audio on a laptop CPU (Dhun Bench v2): a 60 s dictation done at the end would wait 6 s.
/// A cut falls in a pause of <see cref="Pause"/> after at least <see cref="MinPhrase"/> of audio, leaving
/// <see cref="Tail"/> of the pause on the phrase; a phrase that runs to <see cref="MaxPhrase"/> without one is cut at the
/// quietest moment of its last few seconds. Speech is judged as <see cref="SpeechTracker"/> judges it, against the room's
/// own noise. Not thread-safe: feed it from one thread.
/// </summary>
public sealed class PhraseCutter
{
    public static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(600);
    public static readonly TimeSpan MinPhrase = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan MaxPhrase = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan Tail = TimeSpan.FromMilliseconds(300);
    private const int SearchFrames = 4 * 50; // the last 4 s, for a phrase with no pause

    private readonly SpeechTracker _tracker = new();
    private readonly byte[] _partial = new byte[SpeechDetector.FrameBytes];
    private readonly double[] _levels = new double[SearchFrames];
    private int _partialLength;
    private long _frames;
    private long _phraseStart; // frame where the current phrase began
    private long _speechAtStart; // the tracker's speech frames when it began

    /// <summary>Byte offsets where finished phrases end, in order, added as the audio arrives.</summary>
    public List<long> Cuts { get; } = [];

    /// <summary>Feed audio as it comes; returns how many cuts this call added to <see cref="Cuts"/>.</summary>
    public int Add(ReadOnlySpan<byte> pcm16)
    {
        var before = Cuts.Count;
        if (_partialLength > 0)
        {
            var take = Math.Min(pcm16.Length, SpeechDetector.FrameBytes - _partialLength);
            pcm16[..take].CopyTo(_partial.AsSpan(_partialLength));
            _partialLength += take;
            pcm16 = pcm16[take..];
            if (_partialLength < SpeechDetector.FrameBytes) return 0;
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
        return Cuts.Count - before;
    }

    private void AddFrame(ReadOnlySpan<byte> frame)
    {
        _tracker.Add(frame);
        _levels[_frames % SearchFrames] = SpeechDetector.LevelDb(frame);
        _frames++;

        var length = _frames - _phraseStart;
        var spoke = Frames(_tracker.Speech) > _speechAtStart;
        if (!spoke) return;
        var silent = Frames(_tracker.SinceSpeech);
        if (length >= Frames(MinPhrase) && silent >= Frames(Pause))
        {
            Cut(_frames - silent + Frames(Tail));
            return;
        }
        if (length >= Frames(MaxPhrase)) Cut(Quietest());
    }

    private void Cut(long frame)
    {
        frame = Math.Clamp(frame, _phraseStart + 1, _frames);
        Cuts.Add(frame * SpeechDetector.FrameBytes);
        _phraseStart = frame;
        _speechAtStart = Frames(_tracker.Speech);
    }

    // The quietest 100 ms in the last few seconds, for a phrase that never paused.
    private long Quietest()
    {
        var span = (int)Math.Min(SearchFrames, _frames - _phraseStart);
        long best = _frames;
        var quietest = double.MaxValue;
        for (var end = _frames - span + 5; end <= _frames; end++)
        {
            double sum = 0;
            for (var f = end - 5; f < end; f++) sum += _levels[f % SearchFrames];
            if (sum < quietest)
            {
                quietest = sum;
                best = end - 2;
            }
        }
        return best;
    }

    private static long Frames(TimeSpan time) => (long)(time.TotalMilliseconds / 20);
}
