using System.IO;
using System.Media;

namespace VoxType.App.Platform;

/// <summary>Dhun's one sound: a soft tick when a cold microphone starts sending sound, so you know when to talk.</summary>
internal static class Sounds
{
    private static readonly Lazy<SoundPlayer> Tick = new(() => new SoundPlayer(new MemoryStream(TickWav())));

    public static void Ready()
    {
        try
        {
            Tick.Value.Play(); // plays on its own thread
        }
        catch (Exception ex)
        {
            Log.Error("Could not play the ready sound", ex);
        }
    }

    // 70 ms of a 1.3 kHz tone that fades fast, about -20 dBFS: noticeable, never loud, short enough not to talk over.
    private static byte[] TickWav()
    {
        const int rate = 44_100;
        var samples = rate * 70 / 1000;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + samples * 2);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples * 2);
        for (var i = 0; i < samples; i++)
        {
            var t = (double)i / rate;
            var envelope = Math.Min(1, t / 0.004) * Math.Exp(-t / 0.018); // a 4 ms rise, then a quick decay
            writer.Write((short)(3200 * envelope * Math.Sin(2 * Math.PI * 1300 * t)));
        }
        writer.Flush();
        return stream.ToArray();
    }
}
