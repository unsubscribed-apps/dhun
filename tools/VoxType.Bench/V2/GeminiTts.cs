using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VoxType.Bench.V2;

/// <summary>
/// Gemini text-to-speech, for natural-sounding dictation audio. Optional (prepare --gemini-tts) and tagged gemini-tts:
/// Gemini transcribing Gemini's own voices is biased in its favor, so those clips are reported apart.
/// </summary>
internal static class GeminiTts
{
    public const string Model = "models/gemini-3.8-flash-tts";

    public static async Task<byte[]> SpeakAsync(HttpClient http, string apiKey, string voice, string text, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new
        {
            contents = new[] { new { role = "user", parts = new[] { new { text = "Say this naturally, like someone dictating a message at a normal pace: " + text } } } },
            generationConfig = new
            {
                responseModalities = new[] { "AUDIO" },
                speechConfig = new { voiceConfig = new { prebuiltVoiceConfig = new { voiceName = voice } } },
            },
        });
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/{Model}:generateContent");
            request.Headers.Add("x-goog-api-key", apiKey); // a header keeps the key out of URLs; it is never logged
            request.Content = new StringContent(body, Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await http.SendAsync(request, ct);
            var json = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode) return Decode(json);
            if (attempt >= 5 || (int)response.StatusCode is not (429 or 500 or 502 or 503 or 504))
            {
                var error = VoxType.Core.Transcription.ClipProtocol.ParseError(json);
                var detail = (error?.Message ?? "").Replace(apiKey, "***", StringComparison.Ordinal);
                throw new HttpRequestException($"Gemini TTS: HTTP {(int)response.StatusCode} {error?.Status}: {detail}");
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt + 1)), ct);
        }
    }

    // The answer is raw 16-bit PCM ("audio/L16;codec=pcm;rate=24000"), resampled here to 16 kHz.
    private static byte[] Decode(string json)
    {
        using var document = JsonDocument.Parse(json);
        foreach (var part in document.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts").EnumerateArray())
        {
            if (!part.TryGetProperty("inlineData", out var data)) continue;
            var mime = data.GetProperty("mimeType").GetString() ?? "";
            var rate = 24_000;
            foreach (var piece in mime.Split(';'))
                if (piece.Trim().StartsWith("rate=", StringComparison.Ordinal)) rate = int.Parse(piece.Trim()[5..]);
            var pcm = Convert.FromBase64String(data.GetProperty("data").GetString() ?? "");
            if (rate == BenchAudio.Rate) return pcm;
            using var source = new RawSourceWaveStream(new MemoryStream(pcm), new WaveFormat(rate, 16, 1));
            var resampled = new WdlResamplingSampleProvider(source.ToSampleProvider(), BenchAudio.Rate);
            var samples = new List<float>();
            var buffer = new float[BenchAudio.Rate];
            int read;
            while ((read = resampled.Read(buffer.AsSpan())) > 0) samples.AddRange(buffer.AsSpan(0, read));
            return BenchAudio.ToPcm16(samples.ToArray());
        }
        throw new InvalidDataException("Gemini TTS returned no audio.");
    }
}
