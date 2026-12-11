using System.Buffers.Binary;

namespace VoxType.Core.Audio;

/// <summary>
/// Turns a microphone's own rate (44.1 or 48 kHz on a Mac) into the 16 kHz mono 16-bit PCM every engine takes.
/// Windowed-sinc interpolation, low-passed under the new Nyquist (7.2 kHz) so nothing above 8 kHz folds back into the
/// speech band. Streaming: feed it chunks of any size, from one thread; the same audio gives the same output however it is
/// chunked, and the output trails the input by under a millisecond.
/// </summary>
public sealed class Resampler
{
    public const int OutputRate = 16_000;

    private readonly double _cutoff; // in cycles per input sample
    private readonly int _halfWidth; // taps on each side, in input samples
    private float[] _buffer;
    private int _count; // samples held in _buffer
    private long _offset; // the input sample _buffer[0] holds (negative: the silence before the first)
    private long _produced; // output samples so far

    public Resampler(int inputRate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inputRate, 8_000);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(inputRate, 384_000);
        InputRate = inputRate;
        var ratio = Math.Min(1.0, (double)OutputRate / inputRate);
        _cutoff = 0.5 * ratio * 0.9;
        _halfWidth = (int)Math.Ceiling(8 / ratio); // 24 taps a side at 48 kHz
        // Silence before the first sample, so the first output sample sits on the first input sample.
        _buffer = new float[Math.Max(4096, _halfWidth * 4)];
        _count = _halfWidth;
        _offset = -_halfWidth;
    }

    public int InputRate { get; }

    /// <summary>The 16 kHz PCM for <paramref name="samples"/> (mono, -1 to 1), as far as the filter can see.</summary>
    public byte[] Process(ReadOnlySpan<float> samples)
    {
        if (InputRate == OutputRate) return ToPcm16(samples);

        Append(samples);
        var pcm = new List<byte>(samples.Length * 2 * OutputRate / InputRate + 4);
        Span<byte> two = stackalloc byte[2];
        while (true)
        {
            // Exact positions (output n sits at input n * rate / 16000), so rounding never drifts.
            var at = _produced * InputRate;
            var center = (int)(at / OutputRate - _offset);
            if (center + _halfWidth >= _count) break;
            BinaryPrimitives.WriteInt16LittleEndian(two, ToInt16(Sample(center, at % OutputRate / (double)OutputRate)));
            pcm.Add(two[0]);
            pcm.Add(two[1]);
            _produced++;
        }

        // Keep only what the next output samples still reach.
        var next = (int)(_produced * InputRate / OutputRate - _offset);
        var drop = next - _halfWidth;
        if (drop > 0)
        {
            Array.Copy(_buffer, drop, _buffer, 0, _count - drop);
            _count -= drop;
            _offset += drop;
        }
        return [.. pcm];
    }

    private double Sample(int center, double fraction)
    {
        double sum = 0, weights = 0;
        for (var i = center - _halfWidth + 1; i <= center + _halfWidth; i++)
        {
            var weight = Kernel(center + fraction - i);
            sum += _buffer[i] * weight;
            weights += weight;
        }
        return weights == 0 ? 0 : sum / weights;
    }

    // A low-pass sinc at the cutoff, under a Hann window as wide as the taps.
    private double Kernel(double t)
    {
        var u = t / _halfWidth;
        if (Math.Abs(u) >= 1) return 0;
        var x = 2 * _cutoff * t;
        var sinc = Math.Abs(x) < 1e-9 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
        return sinc * (0.5 + 0.5 * Math.Cos(Math.PI * u));
    }

    private void Append(ReadOnlySpan<float> samples)
    {
        if (_count + samples.Length > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _count + samples.Length));
        samples.CopyTo(_buffer.AsSpan(_count));
        _count += samples.Length;
    }

    private static byte[] ToPcm16(ReadOnlySpan<float> samples)
    {
        var pcm = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), ToInt16(samples[i]));
        return pcm;
    }

    private static short ToInt16(double sample) => (short)Math.Clamp(Math.Round(sample * short.MaxValue), short.MinValue, short.MaxValue);
}
