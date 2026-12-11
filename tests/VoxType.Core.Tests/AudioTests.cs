using System.Buffers.Binary;
using VoxType.Core.Audio;

namespace VoxType.Core.Tests;

public class AudioTests
{
    private const int Rate = 16_000;

    // Room noise at about the given level, plus whatever the shape adds at time t (seconds).
    private static byte[] Clip(double seconds, double noiseDb, Func<double, double>? voice = null, int seed = 7)
    {
        var random = new Random(seed);
        var noise = Math.Pow(10, noiseDb / 20) * Math.Sqrt(3); // uniform noise of this RMS
        var pcm = new byte[(int)(seconds * Rate) * 2];
        for (var i = 0; i < pcm.Length / 2; i++)
        {
            var t = (double)i / Rate;
            var sample = (random.NextDouble() * 2 - 1) * noise + (voice?.Invoke(t) ?? 0);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)Math.Clamp(sample * 32767, short.MinValue, short.MaxValue));
        }
        return pcm;
    }

    // A voiced sound at about levelDb RMS, pulsing like syllables (4 a second) between from and to.
    private static Func<double, double> Voice(double levelDb, double from = 0, double to = double.MaxValue) => t =>
        t < from || t >= to ? 0 : Math.Pow(10, levelDb / 20) * 2 * Math.Sin(2 * Math.PI * 180 * t) * Math.Max(0, Math.Sin(2 * Math.PI * 4 * t));

    [Fact]
    public void A_quiet_microphone_is_not_a_quiet_room()
    {
        // Speech around -50 dBFS in a -72 dBFS room: the old fixed bar (-42 dBFS) threw dictations like this away.
        var quietSpeaker = SpeechDetector.Analyze(Clip(3, -72, Voice(-50, 0.5, 2.5)));
        Assert.True(quietSpeaker.HasSpeech);
        Assert.InRange(quietSpeaker.NoiseFloorDb, -76, -66);

        Assert.False(SpeechDetector.Analyze(Clip(3, -72)).HasSpeech); // the room alone
        Assert.False(SpeechDetector.Analyze(Clip(3, -45)).HasSpeech); // a loud fan is loud, but steady
    }

    [Fact]
    public void Key_clicks_are_not_speech()
    {
        var clicks = Clip(3, -70, t => t % 0.15 < 0.015 ? 0.3 * Math.Sin(2 * Math.PI * 2000 * t) : 0);
        Assert.False(SpeechDetector.Analyze(clicks).HasSpeech);
    }

    [Fact]
    public void A_waking_microphone_shows_as_leading_silence()
    {
        var clip = Clip(2, -70, Voice(-40, 0.8, 1.8));
        clip.AsSpan(0, Rate * 2 * 45 / 100).Fill(0); // the first 450 ms: the device warming up

        var stats = SpeechDetector.Analyze(clip);
        Assert.InRange(stats.LeadingSilence.TotalMilliseconds, 440, 460);
        Assert.True(stats.HasSpeech);
        Assert.False(stats.IsDigitalSilence);
        Assert.True(SpeechDetector.Analyze(new byte[Rate * 2]).IsDigitalSilence);
    }

    [Fact]
    public void The_gate_pastes_speech_and_real_words_but_not_a_quiet_room_invention()
    {
        var room = SpeechDetector.Analyze(Clip(2, -70));
        var fan = SpeechDetector.Analyze(Clip(2, -50));
        var speech = SpeechDetector.Analyze(Clip(2, -70, Voice(-45)));
        var whisper = SpeechDetector.Analyze(Clip(2, -80, Voice(-70))); // under the speech bar, above the room
        var silence = SpeechDetector.Analyze(new byte[Rate * 2]);

        Assert.Equal(SpeechVerdict.Speech, SpeechGate.Judge(speech, "Hi."));
        Assert.Equal(SpeechVerdict.Doubtful, SpeechGate.Judge(room, "Quill.")); // what Live wrote from a quiet room
        Assert.False(whisper.HasSpeech);
        Assert.True(whisper.HasSound);
        Assert.Equal(SpeechVerdict.Speech, SpeechGate.Judge(whisper, "Can you send the invoice today?")); // a very quiet mic
        // What Economy wrote from -50 dBFS room noise (Dhun Bench v2): many words, and nothing above the room's noise.
        Assert.Equal(SpeechVerdict.Doubtful, SpeechGate.Judge(fan, "Please review the quarterly financial report by Friday afternoon."));
        Assert.Equal(SpeechVerdict.NoSpeech, SpeechGate.Judge(room, ""));
        Assert.Equal(SpeechVerdict.NoSpeech, SpeechGate.Judge(speech, "Transcribe this recording.")); // the model's own request, echoed
        Assert.Equal(SpeechVerdict.MicSilent, SpeechGate.Judge(silence, "Thank you."));
    }

    [Fact]
    public void Trimming_keeps_a_soft_ending()
    {
        // Loud words, then a soft last word 20 dB quieter, then silence: the soft word must survive the trim.
        var clip = Clip(4, -75, t => Voice(-38, 0.5, 2.0)(t) + Voice(-58, 2.0, 2.4)(t));
        var (start, length) = SpeechDetector.Trim(clip, TimeSpan.FromMilliseconds(400));
        var endSeconds = (start + length) / 2.0 / Rate;
        Assert.True(endSeconds >= 2.4, $"trim ended at {endSeconds:F2}s");
        Assert.True(start / 2.0 / Rate <= 0.5);
    }

    [Fact]
    public void A_soft_word_after_a_pause_means_the_pause_guess_is_missing_words()
    {
        var clip = Clip(4, -75, t => Voice(-38, 0.3, 1.5)(t) + Voice(-60, 2.6, 3.0)(t));
        var guessBytes = (int)(2.0 * Rate) * 2; // a guess sent at 2.0 s, during the pause
        Assert.True(SpeechDetector.AnySoundAfter(clip, guessBytes));

        var done = Clip(4, -75, Voice(-38, 0.3, 1.5));
        Assert.False(SpeechDetector.AnySoundAfter(done, guessBytes));
    }

    [Fact]
    public void The_tracker_follows_speech_and_the_silence_after_it()
    {
        var tracker = new SpeechTracker();
        var clip = Clip(5, -70, Voice(-45, 0.5, 2.0));
        for (var offset = 0; offset < clip.Length; offset += 1280) // 40 ms chunks, as the microphone delivers them
            tracker.Add(clip.AsSpan(offset, Math.Min(1280, clip.Length - offset)));

        Assert.True(tracker.HasSpeech);
        Assert.InRange(tracker.SinceSpeech.TotalSeconds, 2.8, 3.2);
        Assert.InRange(tracker.Heard.TotalSeconds, 4.95, 5.0);
        Assert.InRange(tracker.NoiseFloorDb, -80, -65);
    }
}
