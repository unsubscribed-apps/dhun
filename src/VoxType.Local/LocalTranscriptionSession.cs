using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using VoxType.Core.Audio;
using VoxType.Core.Context;
using VoxType.Core.Transcription;

namespace VoxType.Local;

/// <summary>
/// One dictation in Private mode, nothing sent anywhere. While the speaker talks, <see cref="PhraseCutter"/> ends a phrase
/// at each pause and Parakeet hears it, so its words show in the pill and only the last phrase is left when the key comes
/// up. The words are then written by S1-mini under <see cref="GroundedText"/> a few sentences at a time (some already while
/// the speaker goes on), each piece checked by <see cref="WriterCheck"/>: a piece that lost heard words is pasted as heard,
/// fillers and stutters taken out. The user's learned fixes are applied last.
/// </summary>
public sealed partial class LocalTranscriptionSession : ITranscriptionSession
{
    private const int BytesPerSecond = 32_000;
    private const int WriteEarlyWords = 30; // enough finished words to write a piece while the speaker goes on
    private const int MaxPieceWords = 120; // what one writer call takes comfortably

    /// <summary>
    /// About how long the last piece may take to write once the key is up (1.5 s plus 30 ms a word, at most twice this),
    /// before it's pasted as heard instead. An idle laptop needs about 25 ms a word.
    /// </summary>
    public static TimeSpan ReleaseBudget { get; set; } = TimeSpan.FromSeconds(2.5);

    private readonly TranscriptionOptions _options;
    private readonly LocalEngine _engine;
    private readonly PhraseCutter _cutter = new();
    private readonly ArrayBufferWriter<byte> _audio = new(BytesPerSecond * 30);
    private readonly Channel<(int From, int To)> _phrases = Channel.CreateUnbounded<(int, int)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly List<string> _heard = []; // one entry per phrase, in order
    private readonly List<string> _written = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _gate = new();
    private readonly Task _worker;
    private int _cut; // audio bytes already handed out as phrases
    private int _writtenPhrases; // phrases already written
    private bool _ended;
    private Exception? _failure;

    private LocalTranscriptionSession(TranscriptionOptions options, LocalEngine engine)
    {
        _options = options;
        _engine = engine;
        _ = engine.WarmUpAsync(CancellationToken.None).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        _worker = Task.Run(WorkAsync);
    }

    public static LocalTranscriptionSession Start(TranscriptionOptions options, LocalEngine engine) => new(options, engine);

    /// <summary>The heard words so far, a phrase at a time. Raised off the UI thread.</summary>
    public event Action<string>? TranscriptChanged;

    /// <summary>How many written pieces failed the check and were pasted as heard (for the log and the bench).</summary>
    public int PiecesAsHeard { get; private set; }

    /// <summary>Timings and word counts as the dictation goes, for the log. Never the words themselves.</summary>
    public event Action<string>? Trace;

    private readonly Stopwatch _since = Stopwatch.StartNew();
    private readonly Queue<string> _recent = new();

    /// <summary>The last few trace lines, for an error report.</summary>
    public string RecentTrace
    {
        get
        {
            lock (_recent) return string.Join(" | ", _recent);
        }
    }

    private void Note(string what)
    {
        var line = $"{_since.Elapsed.TotalSeconds:F2}s {what}";
        lock (_recent)
        {
            _recent.Enqueue(line);
            if (_recent.Count > 6) _recent.Dequeue();
        }
        Trace?.Invoke(line);
    }

    public void AddAudio(ReadOnlySpan<byte> pcm16)
    {
        lock (_gate)
        {
            if (_ended) return;
            _audio.Write(pcm16);
            var added = _cutter.Add(pcm16);
            for (var i = _cutter.Cuts.Count - added; i < _cutter.Cuts.Count; i++) Hand((int)Math.Min(_cutter.Cuts[i], _audio.WrittenCount));
        }
    }

    public async Task<TranscriptionResult> FinishAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan audio;
        lock (_gate)
        {
            if (!_ended)
            {
                _ended = true;
                Hand(_audio.WrittenCount);
                _phrases.Writer.TryComplete();
            }
            audio = TimeSpan.FromSeconds((double)_audio.WrittenCount / BytesPerSecond);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(30 + audio.TotalSeconds / 2));
        try
        {
            await _worker.WaitAsync(limit.Token);
            if (_failure is not null) throw Wrap(_failure);
            await WritePiecesAsync(final: true, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_cts.IsCancellationRequested)
        {
            Note("ran out of time");
            throw new TranscriptionException($"Private mode took too long on this dictation. Last steps: {RecentTrace}", TranscriptionErrorKind.Timeout);
        }

        string heard, written;
        lock (_gate)
        {
            heard = string.Join(" ", _heard.Where(text => text.Length > 0));
            written = string.Join(" ", _written.Where(text => text.Length > 0));
        }
        if (heard.Length == 0) throw new TranscriptionException("No speech was detected.", TranscriptionErrorKind.NoSpeech);
        written = ApplyLearnedFixes(written, await HintsAsync());
        return new TranscriptionResult(written, IsPartial: false, audio, clock.Elapsed, PromptTokens: null) { RawText = heard };
    }

    public void Cancel()
    {
        lock (_gate)
        {
            _ended = true;
            _phrases.Writer.TryComplete();
        }
        _cts.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        Cancel();
        try
        {
            await _worker;
        }
        catch (Exception)
        {
            // already reported through FinishAsync, or nobody asked
        }
        _cts.Dispose();
    }

    // Under _gate: the audio from the last cut to `to` becomes the next phrase.
    private void Hand(int to)
    {
        if (to <= _cut) return;
        _phrases.Writer.TryWrite((_cut, to));
        _cut = to;
    }

    private async Task WorkAsync()
    {
        try
        {
            await foreach (var (from, to) in _phrases.Reader.ReadAllAsync(_cts.Token))
            {
                byte[] pcm;
                lock (_gate) pcm = _audio.WrittenSpan[from..to].ToArray();
                // A phrase of room noise (the key held after the last word) isn't sent to the recognizer: nothing to hear,
                // and a model can invent words from it.
                var clock = Stopwatch.StartNew();
                Note($"hearing a {(to - from) / (double)BytesPerSecond:F1}s phrase");
                var text = SpeechDetector.Analyze(pcm).HasSpeech ? await _engine.HearAsync(Floats(pcm), _cts.Token) : "";
                Note($"heard a {(to - from) / (double)BytesPerSecond:F1}s phrase in {clock.ElapsedMilliseconds} ms: {Words(text)} words");
                string sofar;
                bool talking;
                lock (_gate)
                {
                    _heard.Add(text);
                    sofar = string.Join(" ", _heard.Where(t => t.Length > 0));
                    talking = !_ended;
                }
                if (text.Length > 0) TranscriptChanged?.Invoke(sofar);
                if (talking) await WritePiecesAsync(final: false, _cts.Token); // once the key is up, hearing the last phrase comes first
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _failure = ex;
        }
    }

    // Writes the phrases heard but not yet written: while the speaker talks, once there are enough words to be worth it;
    // at the end, whatever is left. Pieces end at phrase boundaries, at most about MaxPieceWords long.
    private async Task WritePiecesAsync(bool final, CancellationToken cancellationToken)
    {
        while (true)
        {
            List<string> phrases;
            lock (_gate) phrases = _heard.Skip(_writtenPhrases).ToList();
            if (phrases.Count == 0) return;
            var take = 0;
            var words = 0;
            while (take < phrases.Count && (take == 0 || words + Words(phrases[take]) <= MaxPieceWords))
            {
                words += Words(phrases[take]);
                take++;
            }
            if (!final && words < WriteEarlyWords) return;

            var heard = string.Join(" ", phrases.Take(take).Where(t => t.Length > 0));
            var written = heard.Length == 0 ? "" : await WriteAsync(heard, cancellationToken, released: final);
            lock (_gate)
            {
                _written.Add(written);
                _writtenPhrases += take;
            }
        }
    }

    private async Task<string> WriteAsync(string heard, CancellationToken cancellationToken, bool released)
    {
        var clock = Stopwatch.StartNew();
        // A writer call takes about 25 ms a word on an idle laptop CPU (Dhun Bench v2). A busy PC can make it many times
        // slower (13 to 20 s for one piece in a bench run while the PC was in use), so writing has a budget: generous while
        // the speaker talks, ReleaseBudget once the key is up. Past it, the piece is pasted as heard.
        Note($"writing {Words(heard)} words");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(released
            ? TimeSpan.FromMilliseconds(Math.Min(ReleaseBudget.TotalMilliseconds * 2, ReleaseBudget.TotalMilliseconds * 0.6 + 30 * Words(heard)))
            : TimeSpan.FromSeconds(3) + TimeSpan.FromMilliseconds(80 * Words(heard)));
        string written;
        try
        {
            written = await _engine.WriteAsync(heard, await TermsAsync(), budget.Token);
            if (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(budget.Token); // the writer stops quietly when cancelled: what it has is cut short
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Note($"writing {Words(heard)} words ran past {clock.ElapsedMilliseconds} ms: pasted as heard");
            PiecesAsHeard++;
            return WriterCheck.Tidy(heard);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Writing is polish: whatever goes wrong in it, the heard words are still the dictation.
            Note($"writing failed ({ex.GetType().Name}): pasted as heard");
            PiecesAsHeard++;
            return WriterCheck.Tidy(heard);
        }
        var keeps = WriterCheck.Keeps(heard, written);
        Note($"wrote {Words(heard)} words as {Words(written)} in {clock.ElapsedMilliseconds} ms{(keeps ? "" : ", lost words: pasted as heard")}");
        if (keeps) return written;
        PiecesAsHeard++;
        return WriterCheck.Tidy(heard);
    }

    // Names the writer may spell the way the screen and the dictionary do. Read when needed, never waited on for long.
    private async Task<IReadOnlyList<string>> TermsAsync()
    {
        var hints = await HintsAsync();
        return [.. _options.CustomVocabulary, .. hints.ScreenTerms, .. hints.Corrections.Select(c => c.Meant)];
    }

    private async Task<SessionHints> HintsAsync()
    {
        if (_options.Hints is not { } hints) return SessionHints.None;
        try
        {
            return await hints.WaitAsync(TimeSpan.FromMilliseconds(300));
        }
        catch (Exception)
        {
            return SessionHints.None;
        }
    }

    // The user's own spelling fixes (learned after earlier pastes), whole words only.
    private static string ApplyLearnedFixes(string text, SessionHints hints)
    {
        foreach (var fix in hints.Corrections.Where(c => c.Heard.Length > 0 && c.Meant.Length > 0))
            text = Regex.Replace(text, $@"(?<![\w@.]){Regex.Escape(fix.Heard)}(?![\w@])", fix.Meant.Replace("$", "$$"), RegexOptions.IgnoreCase);
        return text;
    }

    private static float[] Floats(byte[] pcm16)
    {
        var samples = new float[pcm16.Length / 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm16.AsSpan(i * 2)) / 32768f;
        return samples;
    }

    private static int Words(string text) => WordPattern().Count(text);

    private static TranscriptionException Wrap(Exception ex) =>
        ex as TranscriptionException ?? new TranscriptionException($"Private mode failed: {ex.Message}", TranscriptionErrorKind.Local, ex);

    [GeneratedRegex(@"[\p{L}\p{N}']+")]
    private static partial Regex WordPattern();
}
