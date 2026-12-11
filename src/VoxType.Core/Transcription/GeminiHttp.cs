using System.Net;
using System.Net.NetworkInformation;

namespace VoxType.Core.Transcription;

/// <summary>The REST side of Gemini: one shared client, the key in a header, Google's errors in plain words.</summary>
internal static class GeminiHttp
{
    private static HttpClient _client = Create();

    static GeminiHttp()
    {
        // After a Wi-Fi, VPN or sleep change, pooled connections point at a route that's gone; a request on one would hang
        // to its deadline. Start fresh instead.
        try
        {
            NetworkChange.NetworkAddressChanged += (_, _) => Reset();
        }
        catch (Exception)
        {
            // Not available on this platform: keep-alive pings still catch dead connections.
        }
    }

    // One client for the app: the TLS connection to Google stays open between dictations.
    public static HttpClient Client => Volatile.Read(ref _client);

    /// <summary>Drop every pooled connection. The old client is disposed once requests in flight on it have had time to end.</summary>
    public static void Reset()
    {
        var old = Interlocked.Exchange(ref _client, Create());
        _ = Task.Delay(TimeSpan.FromMinutes(2)).ContinueWith(_ => old.Dispose(), TaskScheduler.Default);
    }

    private static HttpClient Create() => new(new SocketsHttpHandler
    {
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(30),
        ConnectTimeout = TimeSpan.FromSeconds(8),
        // HTTP/2 pings find a connection that died quietly (a sleeping laptop, a NAT that forgot it) before a dictation uses it.
        KeepAlivePingDelay = TimeSpan.FromSeconds(30),
        KeepAlivePingTimeout = TimeSpan.FromSeconds(8),
        KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan, // each request carries its own deadline
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };

    public static HttpRequestMessage Request(HttpMethod method, string url, string apiKey)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("x-goog-api-key", apiKey); // a header keeps the key out of URLs and logs
        return request;
    }

    public static TranscriptionException Failure(HttpStatusCode status, string body, TranscriptionOptions options)
    {
        var error = ClipProtocol.ParseError(body);
        var detail = Sanitize(error?.Message ?? $"HTTP {(int)status}", options);
        var invalidKey = error?.Reason is "API_KEY_INVALID" or "API_KEY_SERVICE_BLOCKED"
            || detail.Contains("API key", StringComparison.OrdinalIgnoreCase);

        return status switch
        {
            _ when invalidKey => new($"Gemini rejected the API key: {detail}", TranscriptionErrorKind.InvalidKey),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new($"Gemini refused the request (HTTP {(int)status}): {detail}", TranscriptionErrorKind.InvalidKey),
            HttpStatusCode.NotFound => new($"Gemini can't find {ClipProtocol.ModelPath(options.Model)} for this key: {detail}", TranscriptionErrorKind.ModelUnavailable),
            HttpStatusCode.TooManyRequests => new($"Gemini quota reached (HTTP 429): {detail}", TranscriptionErrorKind.Quota),
            HttpStatusCode.ServiceUnavailable => new("Gemini is overloaded right now. Try again in a moment.", TranscriptionErrorKind.Protocol),
            _ => new($"Gemini failed (HTTP {(int)status}): {detail}", TranscriptionErrorKind.Protocol),
        };
    }

    public static TranscriptionException Wrap(Exception ex, TranscriptionOptions options, params CancellationToken[] callers) => ex switch
    {
        TranscriptionException known => known,
        OperationCanceledException when callers.Any(token => token.IsCancellationRequested) =>
            new("The dictation was cancelled.", TranscriptionErrorKind.Protocol, ex),
        OperationCanceledException or TimeoutException => new("Gemini did not respond in time.", TranscriptionErrorKind.Timeout, ex),
        HttpRequestException or IOException => new($"Could not reach Gemini: {Sanitize(ex.Message, options)}", TranscriptionErrorKind.Network, ex),
        _ => new($"Transcription failed: {Sanitize(ex.Message, options)}", TranscriptionErrorKind.Protocol, ex),
    };

    public static string Sanitize(string text, TranscriptionOptions options) =>
        string.IsNullOrEmpty(options.ApiKey) ? text : text.Replace(options.ApiKey, "***", StringComparison.Ordinal);
}
