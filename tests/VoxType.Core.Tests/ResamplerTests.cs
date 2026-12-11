using System.Buffers.Binary;
using VoxType.Core.Audio;

namespace VoxType.Core.Tests;

public class ResamplerTests
{
    private static float[] Tone(int rate, double hz, double seconds, double amplitude = 0.5) =>
        Enumerable.Range(0, (int)(rate * seconds)).Select(i => (float)(amplitude * Math.Sin(2 * Math.PI * hz * i / rate))).ToArray();

    private static double[] Samples(byte[] pcm) =>
        Enumerable.Range(0, pcm.Length / 2).Select(i => BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2)) / 32767.0).ToArray();

    // Away from the edges, where the filter still sees silence.
    private static double Rms(double[] samples) => Math.Sqrt(samples[400..^400].Average(s => s * s));

    [Theory]
    [InlineData(48_000)]
    [InlineData(44_100)]
    [InlineData(32_000)]
    public void A_voice_band_tone_keeps_its_level_and_length(int rate)
    {
        var output = Samples(new Resampler(rate).Process(Tone(rate, 1_000, 1)));

        Assert.InRange(output.Length, 15_990, 16_000);
        Assert.InRange(Rms(output), 0.5 / Math.Sqrt(2) * 0.98, 0.5 / Math.Sqrt(2) * 1.02);
    }

    [Fact]
    public void The_tone_lands_at_the_same_pitch()
    {
        var output = Samples(new Resampler(48_000).Process(Tone(48_000, 1_000, 1)));

        // A 1 kHz tone at 16 kHz crosses zero upwards 1,000 times a second.
        var rises = Enumerable.Range(1, output.Length - 1).Count(i => output[i - 1] < 0 && output[i] >= 0);
        Assert.InRange(rises, 998, 1_001);
    }

    [Fact]
    public void Sound_above_8_kHz_does_not_fold_back_into_speech()
    {
        // At 16 kHz a 12 kHz tone would alias to 4 kHz, right in the speech band, without the low-pass.
        var output = Samples(new Resampler(48_000).Process(Tone(48_000, 12_000, 1)));

        Assert.True(Rms(output) < 0.5 / Math.Sqrt(2) * 0.01, $"rms {Rms(output):F4}");
    }

    [Fact]
    public void Chunks_of_any_size_give_the_same_audio_as_one_call()
    {
        var input = Tone(44_100, 440, 0.5);
        var whole = new Resampler(44_100).Process(input);

        var chunked = new Resampler(44_100);
        var parts = new List<byte>();
        var random = new Random(7);
        for (var offset = 0; offset < input.Length;)
        {
            var size = Math.Min(random.Next(1, 1_500), input.Length - offset);
            parts.AddRange(chunked.Process(input.AsSpan(offset, size)));
            offset += size;
        }

        Assert.Equal(whole, parts.ToArray());
    }

    [Fact]
    public void Sixteen_kilohertz_passes_through_unchanged()
    {
        var input = Tone(16_000, 300, 0.1);
        var output = Samples(new Resampler(16_000).Process(input));

        Assert.Equal(input.Length, output.Length);
        Assert.All(Enumerable.Range(0, input.Length), i => Assert.Equal(input[i], output[i], 0.0001));
    }

    [Fact]
    public void Loud_input_clips_instead_of_wrapping_around()
    {
        var output = Samples(new Resampler(16_000).Process([1.5f, -1.5f]));

        Assert.Equal([1.0, -32768 / 32767.0], output);
    }
}
