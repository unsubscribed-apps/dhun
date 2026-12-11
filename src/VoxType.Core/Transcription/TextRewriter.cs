using System.Net.Http.Headers;

namespace VoxType.Core.Transcription;

/// <summary>
/// Text-only edits with Gemini Flash-Lite: "make it shorter", or turning rambling speech into a clear prompt.
/// No audio is sent, so a call costs a fraction of a cent.
/// </summary>
public static class TextRewriter
{
    /// <summary>What the prompt style asks for when the words go into ChatGPT, Claude, Cursor and the like.</summary>
    public const string PromptInstruction =
        "Rewrite this as a clear prompt for an AI assistant. Keep every request, detail, name, number and constraint. " +
        "Drop filler, repetition and false starts, group related points, and use a short list when there are several separate asks. " +
        "Keep the speaker's voice. Don't answer it and don't add anything.";

    public static async Task<string> RewriteAsync(
        TranscriptionOptions options, string instruction, string text, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var rewrite = options with { Model = TranscriptionOptions.FlashLite35Model };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            using var request = GeminiHttp.Request(HttpMethod.Post, ClipProtocol.GenerateUrl(rewrite), rewrite.ApiKey);
            request.Content = new ReadOnlyMemoryContent(ClipProtocol.RewriteRequest(instruction, text));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            using var reply = await GeminiHttp.Client.SendAsync(request, deadline.Token);
            var json = await reply.Content.ReadAsStringAsync(deadline.Token);
            if (!reply.IsSuccessStatusCode) throw GeminiHttp.Failure(reply.StatusCode, json, rewrite);

            return Accept(ClipProtocol.ParseResponse(json));
        }
        catch (Exception ex) when (ex is not TranscriptionException)
        {
            throw GeminiHttp.Wrap(ex, rewrite, cancellationToken);
        }
    }

    /// <summary>
    /// The edited text, only when the model finished it. An empty answer (a safety stop leaves no text) would erase the
    /// dictation it was meant to edit, and one cut off at the length limit would replace it with half of itself.
    /// </summary>
    internal static string Accept(ClipResponse result)
    {
        if (result.BlockReason is { } block)
            throw new TranscriptionException($"Gemini declined the edit ({block}).", TranscriptionErrorKind.Protocol);
        if (result.IsTruncated)
            throw new TranscriptionException($"Gemini stopped before finishing the edit ({result.FinishReason}).", TranscriptionErrorKind.Protocol);
        if (result.Text.Length == 0)
            throw new TranscriptionException("Gemini returned an empty edit.", TranscriptionErrorKind.Protocol);
        return result.Text;
    }
}
