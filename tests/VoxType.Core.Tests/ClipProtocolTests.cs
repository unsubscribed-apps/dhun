using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using VoxType.Core.Transcription;

namespace VoxType.Core.Tests;

public class ClipProtocolTests
{
    private static readonly byte[] OneSecond = new byte[32000];

    [Fact]
    public void Wav_header_describes_16_khz_mono_16_bit_pcm()
    {
        var wav = ClipProtocol.Wav(OneSecond);

        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(36 + OneSecond.Length, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(4)));
        Assert.Equal("WAVEfmt ", Encoding.ASCII.GetString(wav, 8, 8));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(22))); // mono
        Assert.Equal(16000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(34)));
        Assert.Equal(OneSecond.Length, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
        Assert.Equal(ClipProtocol.WavHeaderBytes + OneSecond.Length, wav.Length);
    }

    [Fact]
    public void Flash_lite_gets_dictation_instructions_vocabulary_and_no_thinking()
    {
        var options = new TranscriptionOptions
        {
            ApiKey = "secret-key",
            Model = "gemini-2.5-flash-lite",
            CustomVocabulary = ["Anya Okafor", "Kubernetes"],
        };
        using var document = JsonDocument.Parse(ClipProtocol.Request(options, ClipProtocol.Wav(OneSecond)));
        var root = document.RootElement;

        var instructions = root.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString()!;
        Assert.Contains("Never answer them", instructions);
        Assert.Contains("Anya Okafor, Kubernetes", instructions);

        var parts = root.GetProperty("contents")[0].GetProperty("parts");
        Assert.Equal("audio/wav", parts[0].GetProperty("inlineData").GetProperty("mimeType").GetString());
        Assert.Equal(ClipProtocol.Wav(OneSecond), parts[0].GetProperty("inlineData").GetProperty("data").GetBytesFromBase64());
        Assert.Equal(ClipProtocol.UserPrompt, parts[1].GetProperty("text").GetString());

        var config = root.GetProperty("generationConfig");
        Assert.Equal(0, config.GetProperty("temperature").GetDouble());
        Assert.Equal(0, config.GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt32());
        Assert.True(config.GetProperty("maxOutputTokens").GetInt32() >= 256);
        Assert.DoesNotContain("secret-key", root.GetRawText());
    }

    [Fact]
    public void Gemini_3_flash_lite_keeps_its_temperature_and_thinks_minimally()
    {
        var options = new TranscriptionOptions { ApiKey = "k", Model = TranscriptionOptions.FlashLite35Model, LanguageCodes = ["en-US"] };
        using var document = JsonDocument.Parse(ClipProtocol.Request(options, ClipProtocol.Wav(OneSecond)));
        var root = document.RootElement;

        var config = root.GetProperty("generationConfig");
        Assert.False(config.TryGetProperty("temperature", out _));
        Assert.Equal("MINIMAL", config.GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
        Assert.Contains("Expected language: en-US", root.GetProperty("systemInstruction").GetRawText());
    }

    [Fact]
    public void Transcribe_model_gets_its_own_config_instead_of_a_prompt()
    {
        var options = new TranscriptionOptions
        {
            ApiKey = "k",
            Model = TranscriptionOptions.TranscribeModel,
            Cleanup = CleanupMode.Verbatim,
            CustomVocabulary = ["Kubernetes"],
        };
        using var document = JsonDocument.Parse(ClipProtocol.Request(options, ClipProtocol.Wav(OneSecond)));
        var root = document.RootElement;

        Assert.False(root.TryGetProperty("systemInstruction", out _));
        Assert.Equal(1, root.GetProperty("contents")[0].GetProperty("parts").GetArrayLength());
        var transcription = root.GetProperty("generationConfig").GetProperty("audioTranscriptionConfig");
        Assert.Equal("VERBATIM", transcription.GetProperty("mode").GetString());
        Assert.Equal("Kubernetes", transcription.GetProperty("customVocabulary")[0].GetString());
        Assert.False(transcription.TryGetProperty("languageCodes", out _));
    }

    [Fact]
    public void Model_ids_work_with_or_without_the_models_prefix()
    {
        var options = new TranscriptionOptions { ApiKey = "k", Model = "gemini-3.5-flash-lite" };
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-3.5-flash-lite:generateContent", ClipProtocol.GenerateUrl(options));
        Assert.Equal("models/gemini-3.5-flash-lite", ClipProtocol.ModelPath("models/gemini-3.5-flash-lite"));
    }

    [Fact]
    public void Parses_text_tokens_and_skips_thoughts()
    {
        const string json = """
            {"candidates":[{"content":{"parts":[{"text":"thinking...","thought":true},{"text":" Let's meet Wednesday at 3:00. "}]},"finishReason":"STOP"}],
             "usageMetadata":{"promptTokenCount":512,"candidatesTokenCount":14,"thoughtsTokenCount":6,
               "promptTokensDetails":[{"modality":"TEXT","tokenCount":287},{"modality":"AUDIO","tokenCount":225}]}}
            """;
        var response = ClipProtocol.ParseResponse(json);

        Assert.Equal("Let's meet Wednesday at 3:00.", response.Text);
        Assert.False(response.IsTruncated);
        Assert.Equal(512, response.PromptTokens);
        Assert.Equal(225, response.AudioTokens);
        Assert.Equal(20, response.OutputTokens);
    }

    [Fact]
    public void Empty_blocked_and_cut_off_responses_are_recognized()
    {
        var silent = ClipProtocol.ParseResponse("""{"candidates":[{"content":{"role":"model"},"finishReason":"STOP"}]}""");
        Assert.Equal("", silent.Text);

        var blocked = ClipProtocol.ParseResponse("""{"promptFeedback":{"blockReason":"PROHIBITED_CONTENT"}}""");
        Assert.Equal("PROHIBITED_CONTENT", blocked.BlockReason);
        Assert.Equal("", blocked.Text);

        var cut = ClipProtocol.ParseResponse("""{"candidates":[{"content":{"parts":[{"text":"First"}]},"finishReason":"MAX_TOKENS"}]}""");
        Assert.True(cut.IsTruncated);
    }

    [Fact]
    public void Reads_google_error_bodies()
    {
        var error = ClipProtocol.ParseError("""
            {"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT",
             "details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"API_KEY_INVALID"}]}}
            """);

        Assert.Equal(400, error?.Code);
        Assert.Equal("API_KEY_INVALID", error?.Reason);
        Assert.Null(ClipProtocol.ParseError("<html>bad gateway</html>"));
        Assert.Null(ClipProtocol.ParseError(""));
    }

    [Fact]
    public void Silence_never_reaches_gemini_and_its_marker_means_no_speech()
    {
        Assert.False(ClipProtocol.HasSound(OneSecond)); // digital silence

        var hum = new byte[32000]; // a faint -60 dBFS hum stays below the bar
        var voice = new byte[32000];
        for (var i = 0; i < 16000; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(hum.AsSpan(i * 2), (short)(i % 2 == 0 ? 33 : -33));
            BinaryPrimitives.WriteInt16LittleEndian(voice.AsSpan(i * 2), (short)(3000 * Math.Sin(i * 0.05)));
        }
        Assert.False(ClipProtocol.HasSound(hum));
        Assert.True(ClipProtocol.HasSound(voice));
        Assert.True(ClipProtocol.HasSpeech(voice));

        var room = new byte[32000]; // -46 dBFS of room noise is sound, but not speech
        var click = new byte[32000]; // one 20 ms click isn't speech either
        for (var i = 0; i < 16000; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(room.AsSpan(i * 2), (short)(i % 2 == 0 ? 160 : -160));
            if (i < 320) BinaryPrimitives.WriteInt16LittleEndian(click.AsSpan(i * 2), (short)(i % 2 == 0 ? 8000 : -8000));
        }
        Assert.True(ClipProtocol.HasSound(room));
        Assert.False(ClipProtocol.HasSpeech(room));
        Assert.False(ClipProtocol.HasSpeech(click));

        Assert.True(ClipProtocol.IsNoSpeech("[no speech]"));
        Assert.True(ClipProtocol.IsNoSpeech(" [No speech]. "));
        Assert.False(ClipProtocol.IsNoSpeech("There was no speech at the meeting."));
        var options = new TranscriptionOptions { ApiKey = "k", Model = TranscriptionOptions.FlashLite35Model };
        Assert.Contains(ClipProtocol.NoSpeechMarker, ClipProtocol.Instructions(options));
        Assert.Contains(ClipProtocol.NoSpeechMarker, ClipProtocol.Instructions(options with { Cleanup = CleanupMode.Verbatim }));
    }

    [Fact]
    public void Trimming_keeps_the_speech_and_a_little_room_around_it()
    {
        var clip = new byte[32000 * 3]; // 3 s: silence, a second of tone, silence
        for (var i = 16000; i < 32000; i++)
            BinaryPrimitives.WriteInt16LittleEndian(clip.AsSpan(i * 2), (short)(3000 * Math.Sin(i * 0.05)));

        var (start, length) = ClipProtocol.TrimSilence(clip);
        Assert.Equal(32000 - 9600, start); // 300 ms before the sound
        Assert.Equal(32000 + 2 * 9600, length); // the second of sound and 300 ms on each side
        Assert.Equal((0, clip.Length), ClipProtocol.TrimSilence(new byte[clip.Length])); // all silent: left alone
    }

    [Fact]
    public void Hints_add_screen_names_past_fixes_and_the_prompt_style()
    {
        var options = new TranscriptionOptions { ApiKey = "k", Model = TranscriptionOptions.FlashLite35Model, CustomVocabulary = ["quill.com"] };
        var hints = new Context.SessionHints
        {
            Style = Context.WritingStyle.Prompt,
            ScreenTerms = ["Anya Okafor", "QUILL.COM"],
            Corrections = [new Learning.LearnedCorrection { Heard = "will.com", Meant = "quill.com" }],
        };

        var instructions = ClipProtocol.Instructions(options, hints);
        Assert.Contains("will.com -> quill.com", instructions);
        Assert.Contains("Anya Okafor", instructions);
        Assert.DoesNotContain("prompt", instructions, StringComparison.OrdinalIgnoreCase); // the prompt style is a separate text pass
        Assert.Equal(["quill.com", "Anya Okafor"], ClipProtocol.Vocabulary(options, hints)); // no duplicates, dictionary first

        using var setup = JsonDocument.Parse(LiveProtocol.Setup(options with { Model = TranscriptionOptions.DefaultModel }, hints));
        var vocabulary = setup.RootElement.GetProperty("setup").GetProperty("inputAudioTranscription").GetProperty("customVocabulary");
        Assert.Equal(2, vocabulary.GetArrayLength());
    }

    [Fact]
    public void Rewrite_request_sends_text_only()
    {
        using var document = JsonDocument.Parse(ClipProtocol.RewriteRequest("Make it shorter.", "Let's meet on Wednesday at 3:00."));
        var parts = document.RootElement.GetProperty("contents")[0].GetProperty("parts");
        Assert.Equal(1, parts.GetArrayLength());
        Assert.Contains("Make it shorter.", parts[0].GetProperty("text").GetString());
        Assert.False(parts[0].TryGetProperty("inlineData", out _));
        Assert.Equal("MINIMAL", document.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
    }

    [Fact]
    public void Live_models_stream_and_the_rest_send_clips()
    {
        Assert.True(TranscriptionSessions.IsLive(TranscriptionOptions.DefaultModel));
        Assert.False(TranscriptionSessions.IsLive(TranscriptionOptions.TranscribeModel));
        Assert.False(TranscriptionSessions.IsLive(TranscriptionOptions.FlashLite35Model));
        Assert.Equal(ClipTranscriptionSession.MaxDuration, TranscriptionSessions.MaxDuration(TranscriptionOptions.FlashLite35Model));
    }
}
