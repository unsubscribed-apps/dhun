using System.Diagnostics;
using System.Net.Http.Headers;
using VoxType.Core.Audio;
using VoxType.Core.Context;

namespace VoxType.Core.Transcription;

/// <summary>
/// One dictation sent as a single clip: audio stays in memory while the key is held and goes to generateContent
/// when the speaker is done. Much cheaper than the Live session, but there are no words while you talk.
/// To cut the wait, a pause in speech sends the clip so far right away; if nothing is said after it, that answer is used.
/// </summary>
public sealed class ClipTranscriptionSession : ITranscriptionSession
{
    /// <summary>Google caps a request at 20 MB and base64 adds a third, so a clip stops at 6 minutes (15 MB of request).</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(6);

    private const int BytesPerSecond = LiveProtocol.SampleRate * 2;
    private const int MaxGuesses = 2; // each wasted guess costs the instructions again
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(450); // a pause this long may be the end
    private static readonly TimeSpan MinSpeechToGuess = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan GuessWait = TimeSpan.FromSeconds(3); // past this, the full clip is the faster answer

    /// <summary>Soft first and last syllables live in the quiet just outside the loud part.</summary>
    private static readonly TimeSpan TrimMargin = TimeSpan.FromMilliseconds(400);

    private readonly TranscriptionOptions _options;
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _gate = new();
    private readonly MemoryStream _audio = new();
    private readonly SpeechTracker _tracker = new();
    private bool _ended;
    private Guess? _guess;
    private int _guesses;

    private ClipTranscriptionSession(TranscriptionOptions options)
    {
        _options = options;
        _audio.Write(new byte[ClipProtocol.WavHeaderBytes]); // filled in at the end, so the clip is never copied
        _ = WarmUpAsync(); // connect while the speaker talks, so the upload starts on a warm connection
    }

    /// <summary>Never raised: this path has no live text.</summary>
    public event Action<string>? TranscriptChanged
    {
        add { }
        remove { }
    }

    public static ClipTranscriptionSession Start(TranscriptionOptions options) => new(options);

    /// <summary>Check the key and the model with a free metadata request. Sends no audio.</summary>
    public static async Task TestAsync(TranscriptionOptions options, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.ConnectTimeout);
        try
        {
            using var request = GeminiHttp.Request(HttpMethod.Get, ClipProtocol.ModelUrl(options), options.ApiKey);
            using var response = await GeminiHttp.Client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
                throw GeminiHttp.Failure(response.StatusCode, await response.Content.ReadAsStringAsync(timeout.Token), options);
        }
        catch (Exception ex) when (ex is not TranscriptionException)
        {
            throw GeminiHttp.Wrap(ex, options, cancellationToken);
        }
    }

    /// <summary>Keep 16 kHz mono 16-bit PCM for the clip. Safe to call from the audio thread.</summary>
    public void AddAudio(ReadOnlySpan<byte> pcm16)
    {
        if (pcm16.IsEmpty) return;
        lock (_gate)
        {
            if (_ended) return;
            _audio.Write(pcm16);
            var heard = (int)_audio.Length - ClipProtocol.WavHeaderBytes;
            _tracker.Add(pcm16);
            // Anything above the room noise after a guess, even a soft word, means the guess is missing words.
            var sound = SpeechDetector.LevelDb(pcm16) >= SpeechDetector.SoundThreshold(_tracker.NoiseFloorDb);
            if (sound)
            {
                if (_guess is { } stale)
                {
                    stale.Cancel.Cancel();
                    _guess = null;
                }
            }
            else if (_guess is null && _guesses < MaxGuesses && _tracker.Speech >= MinSpeechToGuess && _tracker.SinceSpeech >= Pause)
            {
                _guesses++;
                _guess = StartGuess(_audio.GetBuffer().AsSpan(ClipProtocol.WavHeaderBytes, heard).ToArray());
            }
        }
    }

    /// <summary>Upload the clip and wait for its text. Throws <see cref="TranscriptionException"/> when there is none.</summary>
    public async Task<TranscriptionResult> FinishAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        byte[] buffer;
        int dataBytes;
        Guess? guess;
        lock (_gate)
        {
            _ended = true;
            buffer = _audio.GetBuffer();
            dataBytes = (int)_audio.Length - ClipProtocol.WavHeaderBytes;
            guess = _guess;
        }
        var pcm = buffer.AsSpan(ClipProtocol.WavHeaderBytes, dataBytes);
        if (dataBytes < BytesPerSecond / 10 || !SpeechDetector.HasAnySound(pcm))
            throw new TranscriptionException("No speech was detected.", TranscriptionErrorKind.NoSpeech); // nothing to send, nothing billed
        var audio = TimeSpan.FromSeconds((double)dataBytes / BytesPerSecond);

        // A guess holds every word only if nothing at all was heard after the audio it was sent with.
        if (guess is not null && SpeechDetector.AnySoundAfter(pcm, guess.Bytes))
        {
            guess.Cancel.Cancel();
            guess = null;
        }

        ClipResponse? response = null;
        if (guess is not null)
        {
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken);
                response = await guess.Response.WaitAsync(GuessWait, wait.Token);
            }
            catch (Exception)
            {
                guess.Cancel.Cancel();
                response = null; // a failed or slow guess costs nothing more than the request below
            }
        }

        if (response is null)
        {
            // Its own deadline, so time spent on a guess never eats into it.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken);
            deadline.CancelAfter(timeout ?? Deadline(audio));
            var hints = await _options.HintsAsync(TimeSpan.FromMilliseconds(300));
            response = await SendAsync(TrimmedRequest(buffer, dataBytes, hints), deadline.Token, cancellationToken);
        }

        if (response.BlockReason is { } block)
            throw new TranscriptionException($"Gemini declined this recording ({block}).", TranscriptionErrorKind.Protocol);
        if (response.Text.Length == 0 || ClipProtocol.IsNoSpeech(response.Text))
            throw new TranscriptionException("No speech was detected.", TranscriptionErrorKind.NoSpeech);

        return new TranscriptionResult(response.Text, response.IsTruncated, audio, clock.Elapsed, response.PromptTokens)
        {
            OutputTokens = response.OutputTokens,
        };
    }

    /// <summary>Drop the dictation: nothing is uploaded and no text is returned.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            _ended = true;
            _guess?.Cancel.Cancel();
        }
        if (!_cts.IsCancellationRequested) _cts.Cancel();
    }

    public ValueTask DisposeAsync()
    {
        Cancel();
        lock (_gate) _audio.Dispose();
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }

    // Long clips take longer to upload and to read back; a minute of speech is a few seconds of work.
    private static TimeSpan Deadline(TimeSpan audio) => TimeSpan.FromSeconds(Math.Min(90, 15 + audio.TotalSeconds / 4));

    /// <param name="Bytes">How much of the PCM the guess was sent with.</param>
    private sealed record Guess(Task<ClipResponse> Response, CancellationTokenSource Cancel, int Bytes);

    // The buffer holds header room, then the audio. Silence is cut and the header written just before what remains.
    private ReadOnlyMemory<byte> TrimmedRequest(byte[] buffer, int dataBytes, SessionHints hints)
    {
        var (start, length) = SpeechDetector.Trim(buffer.AsSpan(ClipProtocol.WavHeaderBytes, dataBytes), TrimMargin);
        var wav = buffer.AsSpan(start, ClipProtocol.WavHeaderBytes + length);
        ClipProtocol.WriteWavHeader(wav, length);
        return ClipProtocol.Request(_options, wav, hints);
    }

    // Called under the lock, on the audio thread: the work runs elsewhere.
    private Guess StartGuess(byte[] pcm)
    {
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var response = Task.Run(async () =>
        {
            var (start, length) = SpeechDetector.Trim(pcm, TrimMargin);
            var wav = new byte[ClipProtocol.WavHeaderBytes + length];
            ClipProtocol.WriteWavHeader(wav, length);
            pcm.AsSpan(start, length).CopyTo(wav.AsSpan(ClipProtocol.WavHeaderBytes));
            var hints = await _options.HintsAsync(TimeSpan.Zero);
            return await SendAsync(ClipProtocol.Request(_options, wav, hints), cancel.Token, cancel.Token);
        }, cancel.Token);
        _ = response.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return new Guess(response, cancel, pcm.Length);
    }

    private async Task<ClipResponse> SendAsync(ReadOnlyMemory<byte> body, CancellationToken deadline, CancellationToken caller)
    {
        try
        {
            using var request = GeminiHttp.Request(HttpMethod.Post, ClipProtocol.GenerateUrl(_options), _options.ApiKey);
            request.Content = new ReadOnlyMemoryContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            using var reply = await GeminiHttp.Client.SendAsync(request, deadline);
            var json = await reply.Content.ReadAsStringAsync(deadline);
            if (!reply.IsSuccessStatusCode) throw GeminiHttp.Failure(reply.StatusCode, json, _options);
            return ClipProtocol.ParseResponse(json);
        }
        catch (Exception ex) when (ex is not TranscriptionException)
        {
            throw GeminiHttp.Wrap(ex, _options, caller, _cts.Token);
        }
    }

    private async Task WarmUpAsync()
    {
        try
        {
            using var request = GeminiHttp.Request(HttpMethod.Get, ClipProtocol.ModelUrl(_options), _options.ApiKey);
            using var response = await GeminiHttp.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _cts.Token);
        }
        catch (Exception)
        {
            // Only a warm-up: the real request reports any problem.
        }
    }
}
