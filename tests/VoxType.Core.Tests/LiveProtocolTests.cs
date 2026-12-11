using System.Text.Json;
using VoxType.Core.Transcription;

namespace VoxType.Core.Tests;

public class LiveProtocolTests
{
    [Fact]
    public void Setup_asks_for_push_to_talk_transcription()
    {
        var json = LiveProtocol.Setup(new TranscriptionOptions { ApiKey = "secret-key", CustomVocabulary = ["Kubernetes", "Anya Okafor"] });

        using var document = JsonDocument.Parse(json);
        var setup = document.RootElement.GetProperty("setup");
        Assert.Equal("models/gemini-3.5-transcribe-live", setup.GetProperty("model").GetString());
        Assert.Equal("TEXT", setup.GetProperty("generationConfig").GetProperty("responseModalities")[0].GetString());

        var transcription = setup.GetProperty("inputAudioTranscription");
        Assert.Equal("SMART", transcription.GetProperty("mode").GetString());
        Assert.Equal(0, transcription.GetProperty("languageCodes").GetArrayLength());
        Assert.Equal("Anya Okafor", transcription.GetProperty("customVocabulary")[1].GetString());

        var activity = setup.GetProperty("realtimeInputConfig").GetProperty("automaticActivityDetection");
        Assert.True(activity.GetProperty("disabled").GetBoolean());
        Assert.DoesNotContain("secret-key", json);
    }

    [Fact]
    public void Setup_omits_vocabulary_when_empty_and_supports_verbatim()
    {
        var json = LiveProtocol.Setup(new TranscriptionOptions { ApiKey = "k", Cleanup = CleanupMode.Verbatim, LanguageCodes = ["en-US"] });

        using var document = JsonDocument.Parse(json);
        var transcription = document.RootElement.GetProperty("setup").GetProperty("inputAudioTranscription");
        Assert.Equal("VERBATIM", transcription.GetProperty("mode").GetString());
        Assert.Equal("en-US", transcription.GetProperty("languageCodes")[0].GetString());
        Assert.False(transcription.TryGetProperty("customVocabulary", out _));
    }

    [Fact]
    public void Audio_message_carries_base64_pcm()
    {
        using var document = JsonDocument.Parse(LiveProtocol.Audio(new byte[] { 1, 2, 3 }));
        var audio = document.RootElement.GetProperty("realtimeInput").GetProperty("audio");
        Assert.Equal("AQID", audio.GetProperty("data").GetString());
        Assert.Equal("audio/pcm;rate=16000", audio.GetProperty("mimeType").GetString());
    }

    [Fact]
    public void Activity_markers_are_valid_json()
    {
        using var start = JsonDocument.Parse(LiveProtocol.ActivityStart);
        using var end = JsonDocument.Parse(LiveProtocol.ActivityEnd);
        Assert.True(start.RootElement.GetProperty("realtimeInput").TryGetProperty("activityStart", out _));
        Assert.True(end.RootElement.GetProperty("realtimeInput").TryGetProperty("activityEnd", out _));
    }

    [Fact]
    public void Parses_setup_complete() =>
        Assert.True(LiveProtocol.Parse("""{"setupComplete":{}}""").SetupComplete);

    [Fact]
    public void Parses_interim_and_final_transcription()
    {
        var interim = LiveProtocol.Parse("""{"serverContent":{"interimInputTranscription":{"text":"let's meet on"}}}""");
        Assert.Equal("let's meet on", interim.InterimText);
        Assert.Null(interim.FinalText);

        var final = LiveProtocol.Parse("""{"serverContent":{"inputTranscription":{"text":"Let's meet Wednesday.","languageCode":"en-US"}}}""");
        Assert.Equal("Let's meet Wednesday.", final.FinalText);
        Assert.Equal("en-US", final.LanguageCode);
    }

    [Fact]
    public void Parses_turn_complete_go_away_usage_and_errors()
    {
        Assert.True(LiveProtocol.Parse("""{"serverContent":{"turnComplete":true}}""").TurnComplete);
        Assert.Equal(TimeSpan.FromSeconds(12.5), LiveProtocol.Parse("""{"goAway":{"timeLeft":"12.5s"}}""").GoAwayIn);
        Assert.Equal(75, LiveProtocol.Parse("""{"usageMetadata":{"promptTokenCount":75}}""").PromptTokens);
        Assert.Equal("Quota exceeded", LiveProtocol.Parse("""{"error":{"code":429,"message":"Quota exceeded"}}""").Error);
    }

    [Fact]
    public void Parses_end_of_turn_signals_seen_in_probe_runs()
    {
        Assert.True(LiveProtocol.Parse("""{"serverContent":{"generationComplete":true}}""").GenerationComplete);

        var end = LiveProtocol.Parse("""{"serverContent":{},"voiceActivity":{"type":"ACTIVITY_END","audioOffset":"9.130s"}}""");
        Assert.True(end.ActivityEnded);
        Assert.False(end.GenerationComplete);

        var start = LiveProtocol.Parse("""{"serverContent":{},"voiceActivity":{"type":"ACTIVITY_START","audioOffset":"0s"}}""");
        Assert.False(start.ActivityEnded);
    }

    [Theory]
    [InlineData("50s", 50.0)]
    [InlineData("0.25s", 0.25)]
    public void Parses_protobuf_durations(string value, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), LiveProtocol.ParseDuration(value));

    [Theory]
    [InlineData(null)]
    [InlineData("s")]
    [InlineData("12")]
    [InlineData("abc s")]
    public void Rejects_malformed_durations(string? value) => Assert.Null(LiveProtocol.ParseDuration(value));
}
