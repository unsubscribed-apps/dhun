using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace VoxType.Core.Transcription;

/// <param name="Text">Best available transcript.</param>
/// <param name="IsPartial">True when Gemini did not confirm the end of the turn (timeout, dropped connection, output cut off).</param>
/// <param name="AudioDuration">Audio sent to Gemini.</param>
/// <param name="FinalizeLatency">Time from <see cref="ITranscriptionSession.FinishAsync"/> until the text was ready.</param>
/// <param name="PromptTokens">Input tokens Gemini reported, when it reported them.</param>
public sealed record TranscriptionResult(
    string Text,
    bool IsPartial,
    TimeSpan AudioDuration,
    TimeSpan FinalizeLatency,
    int? PromptTokens)
{
    /// <summary>Output tokens Gemini reported, thinking included (both are billed at the output rate).</summary>
    public int? OutputTokens { get; init; }

    /// <summary>
    /// The words as heard, before cleanup, when the engine shows them (Live's last guess). SMART cleanup reads
    /// "change Friday to Monday" as a self-correction and keeps only "Monday", so spoken edits are looked for here too.
    /// </summary>
    public string? RawText { get; init; }
}

/// <summary>
/// One push-to-talk dictation over the Gemini Live WebSocket.
/// Start it the moment the key goes down: audio added before Gemini is ready is queued, so the first word is never lost.
/// </summary>
public sealed class LiveTranscriptionSession : ITranscriptionSession
{
    private const int BytesPerSecond = LiveProtocol.SampleRate * 2;

    private readonly TranscriptionOptions _options;
    private readonly ClientWebSocket _socket = new();
    private readonly Channel<string> _outbound =
        Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TranscriptAssembler _assembler = new();
    private readonly Lock _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Task _pump;

    private long _audioBytes;
    private long _lastMessageMs = -1;
    private long _lastFinalMs = -1;
    private long _doneMs = -1;
    private bool _ended;
    private bool _finalAfterEnd;
    private bool _closing;
    private string? _lastGuess; // the newest live guess: the words before SMART cleanup
    private bool _turnComplete;
    private int? _promptTokens;
    private TranscriptionException? _failure;

    private LiveTranscriptionSession(TranscriptionOptions options)
    {
        _options = options;
        _socket.Options.CollectHttpResponseDetails = true;
        _socket.Options.SetRequestHeader("x-goog-api-key", options.ApiKey); // a header keeps the key out of URLs
        _ready.Task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        _outbound.Writer.TryWrite(LiveProtocol.ActivityStart); // must go out before any audio
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Completes when Gemini accepts the setup; faults with a <see cref="TranscriptionException"/>.</summary>
    public Task Ready => _ready.Task;

    /// <summary>Text so far (confirmed segments plus the live guess). Raised off the UI thread.</summary>
    public event Action<string>? TranscriptChanged;

    /// <summary>Every raw server message, for diagnostics. Raised off the UI thread.</summary>
    public event Action<string>? RawMessage;

    public TimeSpan AudioDuration
    {
        get
        {
            lock (_gate) return TimeSpan.FromSeconds((double)_audioBytes / BytesPerSecond);
        }
    }

    public static LiveTranscriptionSession Start(TranscriptionOptions options) => new(options);

    /// <summary>Open a session and wait for Gemini to accept the setup. Sends no audio.</summary>
    public static async Task TestAsync(TranscriptionOptions options, CancellationToken cancellationToken = default)
    {
        await using var session = Start(options);
        try
        {
            await session.Ready.WaitAsync(options.ConnectTimeout * 2, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new TranscriptionException("Gemini did not respond in time.", TranscriptionErrorKind.Timeout, ex);
        }
    }

    /// <summary>Queue 16 kHz mono 16-bit PCM. Safe to call from the audio thread.</summary>
    public void AddAudio(ReadOnlySpan<byte> pcm16)
    {
        if (pcm16.IsEmpty) return;
        var message = LiveProtocol.Audio(pcm16);
        lock (_gate)
        {
            if (_ended) return;
            _audioBytes += pcm16.Length;
            _outbound.Writer.TryWrite(message);
        }
    }

    /// <summary>
    /// Tell Gemini the speaker is done and wait for the final text.
    /// Returns whatever text exists, even after a dropped connection; throws only when there is none.
    /// </summary>
    public async Task<TranscriptionResult> FinishAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var started = _clock.Elapsed;
        var deadline = started + (timeout ?? TimeSpan.FromSeconds(12));
        lock (_gate)
        {
            if (!_ended)
            {
                _ended = true;
                _outbound.Writer.TryWrite(LiveProtocol.ActivityEnd);
                _outbound.Writer.TryComplete();
            }
        }

        await WaitUntilAsync(() => _pump.IsCompleted, deadline, cancellationToken); // queued audio and activityEnd are out
        var sentMs = _clock.ElapsedMilliseconds;
        await WaitUntilAsync(() => IsSettled(sentMs), deadline, cancellationToken);
        var latency = _clock.Elapsed - started;

        string text;
        bool confirmed;
        TranscriptionException? failure;
        int? tokens;
        lock (_gate)
        {
            confirmed = _turnComplete || (_assembler.HasFinal && !_assembler.HasInterim && _failure is null);
            text = _assembler.DisplayText;
            failure = _failure;
            tokens = _promptTokens;
        }
        await CloseAsync();

        if (text.Length > 0) return new TranscriptionResult(text, !confirmed, AudioDuration, latency, tokens) { RawText = Volatile.Read(ref _lastGuess) };
        if (failure is not null) throw failure;
        if (!_ready.Task.IsCompletedSuccessfully)
            throw new TranscriptionException("Gemini did not respond in time.", TranscriptionErrorKind.Timeout);
        throw new TranscriptionException("No speech was detected.", TranscriptionErrorKind.NoSpeech);
    }

    /// <summary>Drop the dictation: nothing more is sent and no text is returned.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            _ended = true;
            _closing = true;
            _outbound.Writer.TryComplete();
        }
        _cts.Cancel();
        _socket.Abort();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested) Cancel();
        await _pump.ConfigureAwait(false); // never throws: PumpAsync catches everything
        _socket.Dispose();
        _cts.Dispose();
    }

    private async Task PumpAsync()
    {
        var ct = _cts.Token;
        try
        {
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                startup.CancelAfter(_options.ConnectTimeout);
                await _socket.ConnectAsync(new Uri(_options.Endpoint), startup.Token);
                // The connection takes longer than reading the screen, so the hints are almost always ready by now.
                var hints = await _options.HintsAsync(TimeSpan.FromMilliseconds(150));
                await SendAsync(LiveProtocol.Setup(_options, hints), startup.Token);
                _ = ReceiveAsync(ct);
                await _ready.Task.WaitAsync(startup.Token);
            }

            await foreach (var message in _outbound.Reader.ReadAllAsync(ct))
                await SendAsync(message, ct);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private async Task ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (true)
            {
                var result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    OnServerClosed(result.CloseStatus, result.CloseStatusDescription);
                    return;
                }

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;

                // Gemini sends JSON in both text and binary frames.
                var json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                OnMessage(json);
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void OnMessage(string json)
    {
        RawMessage?.Invoke(json);

        ServerEvent ev;
        try
        {
            ev = LiveProtocol.Parse(json);
        }
        catch (JsonException)
        {
            return;
        }

        if (ev.Error is { } error)
        {
            Fail(new TranscriptionException(Sanitize(error), Classify(error)));
            return;
        }

        string? display = null;
        lock (_gate)
        {
            _lastMessageMs = _clock.ElapsedMilliseconds;
            // Live guesses cover the whole turn so far, so one arriving after the closing final would repeat it.
            if (ev.InterimText is { } interim && !_finalAfterEnd)
            {
                _assembler.SetInterim(interim);
                _lastGuess = interim;
                display = _assembler.DisplayText;
            }
            if (ev.FinalText is { } final)
            {
                _assembler.AddFinal(final);
                _lastFinalMs = _lastMessageMs;
                if (_ended) _finalAfterEnd = true;
                display = _assembler.DisplayText;
            }
            if (_ended)
            {
                if (ev.TurnComplete) _turnComplete = true;
                if ((ev.GenerationComplete || ev.ActivityEnded) && _doneMs < 0) _doneMs = _lastMessageMs;
            }
            if (ev.PromptTokens is { } tokens) _promptTokens = tokens;
        }

        if (ev.SetupComplete) _ready.TrySetResult();
        if (display is not null) TranscriptChanged?.Invoke(display);
    }

    private void OnServerClosed(WebSocketCloseStatus? status, string? description)
    {
        lock (_gate)
        {
            if (_closing) return;
            if (_ended && status == WebSocketCloseStatus.NormalClosure)
            {
                _turnComplete = true; // the server finished the turn and hung up
                return;
            }
        }
        var detail = string.IsNullOrWhiteSpace(description) ? $"Gemini closed the connection ({status})." : description;
        Fail(new TranscriptionException(Sanitize(detail), Classify(detail)));
    }

    private bool IsSettled(long sentMs)
    {
        lock (_gate)
        {
            if (_failure is not null || _turnComplete) return true;
            return new TurnProgress(sentMs, _lastMessageMs, _lastFinalMs, _doneMs, _assembler.HasInterim, _assembler.HasFinal)
                .IsSettled(_clock.ElapsedMilliseconds);
        }
    }

    private async Task WaitUntilAsync(Func<bool> condition, TimeSpan deadline, CancellationToken ct)
    {
        while (!condition() && _clock.Elapsed < deadline)
            await Task.Delay(20, ct);
    }

    private async Task CloseAsync()
    {
        lock (_gate) _closing = true;
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
            }
        }
        catch (Exception)
        {
            // Best effort: the session is over either way.
        }
        _cts.Cancel();
    }

    private Task SendAsync(string json, CancellationToken ct) =>
        _socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)), WebSocketMessageType.Text, endOfMessage: true, ct);

    private void Fail(Exception ex)
    {
        if (_cts.IsCancellationRequested) return; // we are shutting the session down on purpose
        var failure = Wrap(ex);
        lock (_gate) _failure ??= failure;
        _ready.TrySetException(failure);
        _outbound.Writer.TryComplete();
    }

    private TranscriptionException Wrap(Exception ex) => ex switch
    {
        TranscriptionException known => known,
        OperationCanceledException or TimeoutException =>
            new("Gemini did not respond in time.", TranscriptionErrorKind.Timeout, ex),
        WebSocketException when _socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            new($"Gemini refused the connection (HTTP {(int)_socket.HttpStatusCode}). Check the API key.", TranscriptionErrorKind.InvalidKey, ex),
        // A 400 can mean a bad key or a model Google no longer serves; as a protocol error the other engine gets a try.
        WebSocketException when _socket.HttpStatusCode is HttpStatusCode.BadRequest =>
            new("Gemini refused the connection (HTTP 400).", TranscriptionErrorKind.Protocol, ex),
        WebSocketException when _socket.HttpStatusCode is HttpStatusCode.TooManyRequests =>
            new("Gemini quota reached (HTTP 429).", TranscriptionErrorKind.Quota, ex),
        WebSocketException when _socket.HttpStatusCode is HttpStatusCode.NotFound =>
            new("Gemini endpoint or model not found (HTTP 404).", TranscriptionErrorKind.ModelUnavailable, ex),
        WebSocketException or HttpRequestException or IOException =>
            new($"Could not reach Gemini: {Sanitize(ex.Message)}", TranscriptionErrorKind.Network, ex),
        _ => new($"Transcription failed: {Sanitize(ex.Message)}", TranscriptionErrorKind.Protocol, ex),
    };

    private static TranscriptionErrorKind Classify(string detail)
    {
        if (Has("API key") || Has("API_KEY") || Has("unauthenticated") || Has("permission")) return TranscriptionErrorKind.InvalidKey;
        if (Has("quota") || Has("exhausted") || Has("rate limit")) return TranscriptionErrorKind.Quota;
        if (Has("model") || Has("not found") || Has("not supported")) return TranscriptionErrorKind.ModelUnavailable;
        return TranscriptionErrorKind.Protocol;

        bool Has(string part) => detail.Contains(part, StringComparison.OrdinalIgnoreCase);
    }

    private string Sanitize(string text) =>
        string.IsNullOrEmpty(_options.ApiKey) ? text : text.Replace(_options.ApiKey, "***", StringComparison.Ordinal);
}
