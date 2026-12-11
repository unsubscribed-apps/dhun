using System.Buffers.Binary;
using VoxType.Core.Audio;

namespace VoxType.Core.Tests;

public class PhraseCutterTests
{
    private const int Rate = 16_000;

    // Room noise at -70 dBFS plus syllable-like pulses (4 a second) at -40 dBFS wherever talking(t) is true.
    private static byte[] Talk(double seconds, Func<double, bool> talking)
    {
        var random = new Random(3);
        var noise = Math.Pow(10, -70 / 20.0) * Math.Sqrt(3);
        var voice = Math.Pow(10, -40 / 20.0) * 2;
        var pcm = new byte[(int)(seconds * Rate) * 2];
        for (var i = 0; i < pcm.Length / 2; i++)
        {
            var t = (double)i / Rate;
            var sample = (random.NextDouble() * 2 - 1) * noise
                + (talking(t) ? voice * Math.Sin(2 * Math.PI * 180 * t) * Math.Max(0, Math.Sin(2 * Math.PI * 4 * t)) : 0);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)Math.Clamp(sample * 32767, short.MinValue, short.MaxValue));
        }
        return pcm;
    }

    // Fed the way the microphone delivers it: 40 ms at a time.
    private static List<double> CutSeconds(byte[] pcm)
    {
        var cutter = new PhraseCutter();
        for (var offset = 0; offset < pcm.Length; offset += 1280) cutter.Add(pcm.AsSpan(offset, Math.Min(1280, pcm.Length - offset)));
        return cutter.Cuts.Select(bytes => bytes / 2.0 / Rate).ToList();
    }

    [Fact]
    public void A_pause_between_sentences_ends_a_phrase_just_after_the_speech()
    {
        // Two sentences, a second's pause after each: the key is still held after the second.
        var cuts = CutSeconds(Talk(10, t => t < 4 || t is >= 5 and < 9));
        Assert.Equal(2, cuts.Count);
        Assert.InRange(cuts[0], 4.0, 4.6);
        Assert.InRange(cuts[1], 9.0, 9.6);
    }

    [Fact]
    public void Gaps_between_syllables_and_breaths_do_not()
    {
        Assert.Empty(CutSeconds(Talk(8, t => t < 3.5 || t >= 3.7))); // a 200 ms breath
        Assert.Empty(CutSeconds(Talk(2.5, t => t < 1.5))); // a pause, but under 3 s of audio in all
    }

    [Fact]
    public void Silence_before_anyone_speaks_is_not_a_phrase() => Assert.Empty(CutSeconds(Talk(5, _ => false)));

    [Fact]
    public void A_phrase_with_no_pause_is_cut_by_its_maximum_length()
    {
        var cuts = CutSeconds(Talk(40, _ => true));
        Assert.NotEmpty(cuts);
        Assert.InRange(cuts[0], PhraseCutter.MaxPhrase.TotalSeconds - 4.1, PhraseCutter.MaxPhrase.TotalSeconds);
    }

    [Fact]
    public void Each_pause_cuts_once()
    {
        // Three sentences with a second's pause after each, then the key held a while longer.
        var cuts = CutSeconds(Talk(16, t => t < 4 || t is >= 5 and < 9 || t is >= 10 and < 14));
        Assert.Equal(3, cuts.Count);
        Assert.True(cuts.Zip(cuts.Skip(1)).All(pair => pair.Second > pair.First));
    }
}
