using System.Text;

internal static class Wav
{
    /// <summary>Read the PCM samples of a 16 kHz, 16-bit, mono WAV file (what scripts/make-sample.ps1 writes).</summary>
    public static byte[] ReadPcm16Mono16k(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path), Encoding.ASCII);
        if (new string(reader.ReadChars(4)) != "RIFF") throw new InvalidDataException("Not a WAV file.");
        reader.ReadInt32();
        if (new string(reader.ReadChars(4)) != "WAVE") throw new InvalidDataException("Not a WAV file.");

        short format = 0, channels = 0, bits = 0;
        var rate = 0;
        while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
        {
            var id = new string(reader.ReadChars(4));
            var size = reader.ReadInt32();
            if (id == "fmt ")
            {
                format = reader.ReadInt16();
                channels = reader.ReadInt16();
                rate = reader.ReadInt32();
                reader.ReadInt32(); // byte rate
                reader.ReadInt16(); // block align
                bits = reader.ReadInt16();
                reader.BaseStream.Seek(size - 16 + (size & 1), SeekOrigin.Current);
            }
            else if (id == "data")
            {
                if (format != 1 || channels != 1 || rate != 16_000 || bits != 16)
                    throw new InvalidDataException($"Need 16 kHz 16-bit mono PCM; got format {format}, {rate} Hz, {bits}-bit, {channels} channel(s).");
                return reader.ReadBytes(size);
            }
            else
            {
                reader.BaseStream.Seek(size + (size & 1), SeekOrigin.Current);
            }
        }
        throw new InvalidDataException("The WAV file has no data chunk.");
    }
}
