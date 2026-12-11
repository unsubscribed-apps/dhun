using System.Buffers.Binary;

namespace VoxType.Core.Audio;

/// <summary>What the loudness of a recording says about speech in it, judged against the room's own noise.</summary>
/// <param name="Speech">Time spent clearly above the room noise, in runs long enough to be a voice rather than a click.</param>
/// <param name="FirstSpeech">Where the first such run starts.</param>
/// <param name="LastSpeechEnd">Where the last such run ends.</param>
/// <param name="LeadingSilence">Digital silence (exact zeros) at the start: a microphone that is still warming up.</param>
/// <param name="NoiseFloorDb">The room's noise, dBFS.</param>
/// <param name="SpeechLevelDb">How loud the speech is (90th percentile of its frames), dBFS; -inf when there is none.</param>
/// <param name="PeakDb">The loudest 20 ms frame, dBFS; -inf for digital silence.</param>
public sealed record SpeechStats(
    TimeSpan Length,
    TimeSpan Speech,
    TimeSpan? FirstSpeech,
    TimeSpan? LastSpeechEnd,
    TimeSpan LeadingSilence,
    double NoiseFloorDb,
    double SpeechLevelDb,
    double PeakDb)
{
    /// <summary>Time spent above the room noise by the lower bar (6 dB), in runs of 60 ms or more: soft speech counts.</summary>
    public TimeSpan Sound { get; init; }

    /// <summary>Nothing but zeros: a muted or disconnected microphone, or one that never finished starting.</summary>
    public bool IsDigitalSilence => PeakDb <= SpeechDetector.SilenceDb;

    public bool HasSpeech => Speech >= SpeechDetector.MinSpeech;

    /// <summary>Something rose above the room at all: a voice too quiet to count as speech, never steady noise.</summary>
    public bool HasSound => Sound >= SpeechDetector.MinSound;
}

/// <summary>
/// Finds speech by how far it rises above the room's noise, not by a fixed loudness. A fixed bar (-42 dBFS) threw away
/// real dictations from a quiet microphone (10 in 3 days, 2026-10-14 to 17) while a quiet room never reaches it either way.
/// Speech sits 15 to 30 dB above the noise of the room it is spoken in; room noise moves a few dB.
/// </summary>
public static class SpeechDetector
{
    public const int SampleRate = 16_000;
    public const int FrameSamples = SampleRate / 50; // 20 ms
    public const int FrameBytes = FrameSamples * 2;

    /// <summary>
    /// At or below this a frame is digital silence: zeros, a muted device, or the near-silence (-97 dBFS) a waking device
    /// sends before real sound (probe, 2026-10-17). Real rooms through real microphones measure -80 dBFS and up.
    /// </summary>
    public const double SilenceDb = -85;

    /// <summary>Speech has to rise this far above the room noise.</summary>
    public const double MarginDb = 9;

    /// <summary>Nothing quieter counts as speech, however silent the room.</summary>
    public const double QuietestSpeechDb = -65;

    /// <summary>Nothing quieter counts as sound at all, for trimming and for deciding a pause guess missed words.</summary>
    public const double QuietestSoundDb = -72;

    /// <summary>A dictation needs this much speech; "yes" alone is about 300 ms.</summary>
    public static readonly TimeSpan MinSpeech = TimeSpan.FromMilliseconds(160);

    /// <summary>How much sound above the room a very quiet voice has to make before its words are trusted.</summary>
    public static readonly TimeSpan MinSound = TimeSpan.FromMilliseconds(120);

    /// <summary>Shorter bursts are key clicks and desk taps, not a voice.</summary>
    public const int MinRunFrames = 3;

    /// <summary>The level of one 20 ms frame (or any span) in dBFS.</summary>
    public static double LevelDb(ReadOnlySpan<byte> pcm16)
    {
        var samples = pcm16.Length / 2;
        if (samples == 0) return double.NegativeInfinity;
        double sum = 0;
        for (var i = 0; i < samples; i++)
        {
            double sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16[(i * 2)..]) / 32768.0;
            sum += sample * sample;
        }
        return sum <= 0 ? double.NegativeInfinity : 10 * Math.Log10(sum / samples);
    }

    /// <summary>Frame levels, dBFS, for 16 kHz mono 16-bit PCM.</summary>
    public static double[] FrameLevels(ReadOnlySpan<byte> pcm16)
    {
        var frames = new double[(pcm16.Length + FrameBytes - 2) / FrameBytes];
        for (var i = 0; i < frames.Length; i++)
        {
            var start = i * FrameBytes;
            var length = Math.Min(FrameBytes, pcm16.Length - start) & ~1;
            frames[i] = LevelDb(pcm16.Slice(start, length));
        }
        return frames;
    }

    /// <summary>The room's noise: a low percentile of the frames that aren't digital silence.</summary>
    public static double NoiseFloor(IReadOnlyList<double> levels)
    {
        var live = levels.Where(level => level > SilenceDb).OrderBy(level => level).ToList();
        if (live.Count < 10) return -75; // too little to judge: assume a quiet room
        return live[(int)(live.Count * 0.15)];
    }

    /// <summary>The speech threshold for a room whose noise is <paramref name="noiseFloorDb"/>.</summary>
    public static double Threshold(double noiseFloorDb, double marginDb = MarginDb, double quietestDb = QuietestSpeechDb) =>
        Math.Max(noiseFloorDb + marginDb, quietestDb);

    /// <summary>A lower bar than speech: soft syllables and words after a pause must never be cut.</summary>
    public static double SoundThreshold(double noiseFloorDb) => Threshold(noiseFloorDb, marginDb: 6, quietestDb: QuietestSoundDb);

    public static SpeechStats Analyze(ReadOnlySpan<byte> pcm16)
    {
        var levels = FrameLevels(pcm16);
        var length = TimeSpan.FromSeconds(pcm16.Length / 2.0 / SampleRate);
        var floor = NoiseFloor(levels);
        var threshold = Threshold(floor);

        var leading = 0;
        while (leading < levels.Length && levels[leading] <= SilenceDb) leading++;

        int speechFrames = 0, first = -1, lastEnd = -1, run = 0;
        var speechLevels = new List<double>();
        for (var i = 0; i <= levels.Length; i++)
        {
            if (i < levels.Length && levels[i] >= threshold)
            {
                run++;
                continue;
            }
            if (run >= MinRunFrames)
            {
                speechFrames += run;
                if (first < 0) first = i - run;
                lastEnd = i;
                for (var j = i - run; j < i; j++) speechLevels.Add(levels[j]);
            }
            run = 0;
        }

        speechLevels.Sort();
        var peak = levels.Length == 0 ? double.NegativeInfinity : levels.Max();
        return new SpeechStats(
            length,
            Frames(speechFrames),
            first < 0 ? null : Frames(first),
            lastEnd < 0 ? null : Frames(lastEnd),
            Frames(leading),
            floor,
            speechLevels.Count == 0 ? double.NegativeInfinity : speechLevels[(int)(speechLevels.Count * 0.9)],
            peak)
        {
            Sound = Frames(RunFrames(levels, SoundThreshold(floor))),
        };
    }

    // Frames at or above the threshold, counted only in runs long enough to be a voice.
    private static int RunFrames(double[] levels, double threshold)
    {
        int total = 0, run = 0;
        foreach (var level in levels)
        {
            if (level > SilenceDb && level >= threshold)
            {
                run++;
                continue;
            }
            if (run >= MinRunFrames) total += run;
            run = 0;
        }
        return run >= MinRunFrames ? total + run : total;
    }

    /// <summary>True when anything rises above the room noise at all: worth sending to a model, which may still hear no words.</summary>
    public static bool HasAnySound(ReadOnlySpan<byte> pcm16)
    {
        var levels = FrameLevels(pcm16);
        var threshold = SoundThreshold(NoiseFloor(levels));
        foreach (var level in levels)
            if (level > SilenceDb && level >= threshold) return true;
        return false;
    }

    /// <summary>
    /// True when anything after <paramref name="fromByte"/> rises above the room noise by even a little: words spoken after
    /// a pause. Deliberately quick to say yes, because a pause guess that misses them drops the end of the dictation.
    /// </summary>
    public static bool AnySoundAfter(ReadOnlySpan<byte> pcm16, int fromByte)
    {
        var levels = FrameLevels(pcm16);
        var threshold = SoundThreshold(NoiseFloor(levels));
        for (var i = Math.Max(0, fromByte / FrameBytes); i < levels.Length; i++)
            if (levels[i] >= threshold) return true;
        return false;
    }

    /// <summary>
    /// The part of a clip worth sending: from just before the first sound above the room noise to just after the last, with
    /// <paramref name="margin"/> to spare so soft first and last syllables survive. The whole clip when nothing stands out.
    /// </summary>
    public static (int Start, int Length) Trim(ReadOnlySpan<byte> pcm16, TimeSpan margin)
    {
        var levels = FrameLevels(pcm16);
        var threshold = SoundThreshold(NoiseFloor(levels));
        int first = -1, last = -1;
        for (var i = 0; i < levels.Length; i++)
        {
            if (levels[i] < threshold) continue;
            if (first < 0) first = i;
            last = i;
        }
        if (first < 0) return (0, pcm16.Length & ~1);
        var marginBytes = (int)(margin.TotalSeconds * SampleRate) * 2;
        var from = Math.Max(0, first * FrameBytes - marginBytes) & ~1;
        var to = Math.Min(pcm16.Length, (last + 1) * FrameBytes + marginBytes) & ~1;
        return (from, to - from);
    }

    private static TimeSpan Frames(int frames) => TimeSpan.FromMilliseconds(frames * 20);
}
