using System.Buffers.Binary;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using VoxType.Core.Audio;
using VoxType.Core.Transcription;

namespace VoxType.Bench.V2;

/// <summary>Audio plumbing for the bench: decoding downloads to 16 kHz mono, WAV files, levels, noise and mixing.</summary>
internal static class BenchAudio
{
    public const int Rate = 16_000;

    /// <summary>Any WAV, FLAC or MP3 to 16 kHz mono floats (Windows Media Foundation decodes the compressed ones).</summary>
    public static float[] Decode(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Dhun Bench decodes audio with Windows Media Foundation.");
        using WaveStream reader = path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(path)
            : new MediaFoundationReader(path);
        ISampleProvider samples = reader.ToSampleProvider();
        if (samples.WaveFormat.Channels > 1) samples = new MonoMix(samples);
        if (samples.WaveFormat.SampleRate != Rate) samples = new WdlResamplingSampleProvider(samples, Rate);

        var output = new List<float>(Rate * 30);
        var buffer = new float[Rate];
        int read;
        while ((read = samples.Read(buffer.AsSpan())) > 0)
            output.AddRange(buffer.AsSpan(0, read));
        return [.. output];
    }

    /// <summary>The samples of a 16 kHz mono 16-bit WAV; anything else is decoded and converted.</summary>
    public static byte[] ReadPcm16(string path)
    {
        using (var reader = new WaveFileReader(path))
        {
            var format = reader.WaveFormat;
            if (format.Encoding == WaveFormatEncoding.Pcm && format.SampleRate == Rate && format.Channels == 1 && format.BitsPerSample == 16)
            {
                var pcm = new byte[reader.Length];
                reader.ReadExactly(pcm);
                return pcm;
            }
        }
        return ToPcm16(Decode(path));
    }

    public static void WriteWav(string path, ReadOnlySpan<byte> pcm16)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, ClipProtocol.Wav(pcm16));
    }

    public static void WriteWav(string path, float[] samples) => WriteWav(path, ToPcm16(samples));

    public static double Seconds(ReadOnlySpan<byte> pcm16) => pcm16.Length / 2.0 / Rate;

    public static byte[] ToPcm16(ReadOnlySpan<float> samples)
    {
        var pcm = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)Math.Round(Math.Clamp(samples[i], -1f, 1f) * 32767));
        return pcm;
    }

    public static float[] ToFloat(ReadOnlySpan<byte> pcm16)
    {
        var samples = new float[pcm16.Length / 2];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm16[(i * 2)..]) / 32768f;
        return samples;
    }

    public static double RmsDb(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        foreach (var s in samples) sum += s * s;
        return samples.Length == 0 || sum <= 0 ? double.NegativeInfinity : 10 * Math.Log10(sum / samples.Length);
    }

    /// <summary>
    /// How loud the speech is, not the clip: the power of the 20 ms frames within 25 dB of the loud end of the clip
    /// (95th percentile frame), so pauses and digital silence between words don't count. SNRs are set against this.
    /// </summary>
    public static double ActiveLevelDb(ReadOnlySpan<float> samples)
    {
        var levels = SpeechDetector.FrameLevels(ToPcm16(samples));
        var live = levels.Where(level => level > SpeechDetector.SilenceDb).Order().ToList();
        if (live.Count == 0) return double.NegativeInfinity;
        var loud = live[(int)(live.Count * 0.95)];
        var active = live.Where(level => level >= loud - 25).ToList();
        var power = active.Average(level => Math.Pow(10, level / 10));
        return 10 * Math.Log10(power);
    }

    /// <summary>Speech plus noise at <paramref name="snrDb"/> (active speech level against the noise's RMS), kept below clipping.</summary>
    public static float[] MixAtSnr(float[] speech, float[] noise, double snrDb)
    {
        var gain = Math.Pow(10, (ActiveLevelDb(speech) - snrDb - RmsDb(noise)) / 20);
        var mixed = new float[speech.Length];
        var peak = 0f;
        for (var i = 0; i < mixed.Length; i++)
        {
            mixed[i] = speech[i] + (float)(gain * noise[i % noise.Length]);
            peak = Math.Max(peak, Math.Abs(mixed[i]));
        }
        if (peak > 0.98f)
            for (var i = 0; i < mixed.Length; i++) mixed[i] *= 0.98f / peak;
        return mixed;
    }

    /// <summary>Several talkers at once at equal loudness, each looped from its own random point: a busy room or a call in the background.</summary>
    public static float[] Babble(IReadOnlyList<float[]> talkers, int length, Random random)
    {
        var babble = new float[length];
        foreach (var talker in talkers)
        {
            if (talker.Length == 0) continue;
            var gain = (float)Math.Pow(10, (-26 - ActiveLevelDb(talker)) / 20);
            var offset = random.Next(talker.Length);
            for (var i = 0; i < length; i++) babble[i] += gain * talker[(offset + i) % talker.Length];
        }
        return babble;
    }

    /// <summary>Pink noise (equal energy per octave, like most rooms and fans) at <paramref name="levelDb"/> RMS. Paul Kellet's filter.</summary>
    public static float[] Pink(int length, Random random, double levelDb)
    {
        var noise = new float[length];
        double b0 = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0, b6 = 0;
        for (var i = 0; i < length; i++)
        {
            var white = random.NextDouble() * 2 - 1;
            b0 = 0.99886 * b0 + white * 0.0555179;
            b1 = 0.99332 * b1 + white * 0.0750759;
            b2 = 0.96900 * b2 + white * 0.1538520;
            b3 = 0.86650 * b3 + white * 0.3104856;
            b4 = 0.55000 * b4 + white * 0.5329522;
            b5 = -0.7616 * b5 - white * 0.0168980;
            noise[i] = (float)(b0 + b1 + b2 + b3 + b4 + b5 + b6 + white * 0.5362);
            b6 = white * 0.115926;
        }
        return Scale(noise, levelDb);
    }

    /// <summary>Brown (red) noise: a low rumble, like a fan or traffic through a window.</summary>
    public static float[] Brown(int length, Random random, double levelDb)
    {
        var noise = new float[length];
        double y = 0, previous = 0, highPassed = 0;
        for (var i = 0; i < length; i++)
        {
            y = 0.995 * y + (random.NextDouble() * 2 - 1) * 0.1;
            highPassed = 0.999 * (highPassed + y - previous); // remove the drift
            previous = y;
            noise[i] = (float)highPassed;
        }
        return Scale(noise, levelDb);
    }

    /// <summary>Mains hum: 50 Hz and its harmonics.</summary>
    public static float[] Hum(int length, double levelDb, double frequency = 50)
    {
        var noise = new float[length];
        for (var i = 0; i < length; i++)
        {
            var t = (double)i / Rate;
            noise[i] = (float)(Math.Sin(2 * Math.PI * frequency * t) + 0.5 * Math.Sin(2 * Math.PI * 2 * frequency * t) + 0.25 * Math.Sin(2 * Math.PI * 3 * frequency * t));
        }
        return Scale(noise, levelDb);
    }

    /// <summary>
    /// Typing: a key press and a softer release per stroke, each a few milliseconds of decaying broadband noise,
    /// <paramref name="perSecond"/> strokes a second on average, peaks around <paramref name="peakDb"/>.
    /// </summary>
    public static float[] Clicks(int length, Random random, double perSecond, double peakDb)
    {
        var clicks = new float[length];
        var peak = Math.Pow(10, peakDb / 20);
        var t = random.NextDouble() * 0.3 * Rate;
        while (t < length)
        {
            var amplitude = peak * (0.5 + 0.5 * random.NextDouble());
            AddClick(clicks, (int)t, amplitude, random);
            AddClick(clicks, (int)(t + (0.06 + 0.06 * random.NextDouble()) * Rate), amplitude * 0.4, random); // the key coming back up
            var gap = -Math.Log(1 - random.NextDouble()) / perSecond; // irregular, like real typing
            t += Math.Max(0.07, gap) * Rate;
        }
        return clicks;
    }

    private static void AddClick(float[] target, int at, double amplitude, Random random)
    {
        var duration = (int)(0.008 * Rate);
        for (var i = 0; i < duration && at + i < target.Length; i++)
        {
            var decay = Math.Exp(-i / (0.0015 * Rate));
            target[at + i] += (float)(amplitude * decay * (random.NextDouble() * 2 - 1));
        }
    }

    public static float[] Add(params float[][] signals)
    {
        var length = signals.Max(signal => signal.Length);
        var sum = new float[length];
        foreach (var signal in signals)
            for (var i = 0; i < signal.Length; i++) sum[i] += signal[i];
        return sum;
    }

    /// <summary>Digital silence before and after, so every clip starts and ends the way a press of the key does.</summary>
    public static byte[] Pad(byte[] pcm16, TimeSpan lead, TimeSpan tail)
    {
        var leadBytes = (int)(lead.TotalSeconds * Rate) * 2;
        var tailBytes = (int)(tail.TotalSeconds * Rate) * 2;
        var padded = new byte[leadBytes + pcm16.Length + tailBytes];
        pcm16.CopyTo(padded, leadBytes);
        return padded;
    }

    /// <summary>Silence at the start and end of a clip: frames at or below digital silence.</summary>
    public static (TimeSpan Lead, TimeSpan Tail) Margins(ReadOnlySpan<byte> pcm16)
    {
        var levels = SpeechDetector.FrameLevels(pcm16);
        var first = Array.FindIndex(levels, level => level > -60);
        var last = Array.FindLastIndex(levels, level => level > -60);
        if (first < 0) return (TimeSpan.FromMilliseconds(levels.Length * 20), TimeSpan.Zero);
        return (TimeSpan.FromMilliseconds(first * 20), TimeSpan.FromMilliseconds((levels.Length - 1 - last) * 20));
    }

    private static float[] Scale(float[] noise, double levelDb)
    {
        var gain = (float)Math.Pow(10, (levelDb - RmsDb(noise)) / 20);
        for (var i = 0; i < noise.Length; i++) noise[i] *= gain;
        return noise;
    }

    /// <summary>All channels averaged into one.</summary>
    private sealed class MonoMix(ISampleProvider source) : ISampleProvider
    {
        private readonly int _channels = source.WaveFormat.Channels;
        private float[] _buffer = [];

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);

        public int Read(Span<float> buffer)
        {
            var needed = buffer.Length * _channels;
            if (_buffer.Length < needed) _buffer = new float[needed];
            var read = source.Read(_buffer.AsSpan(0, needed));
            var frames = read / _channels;
            for (var i = 0; i < frames; i++)
            {
                float sum = 0;
                for (var c = 0; c < _channels; c++) sum += _buffer[i * _channels + c];
                buffer[i] = sum / _channels;
            }
            return frames;
        }
    }
}
