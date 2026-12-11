using System.Diagnostics;

namespace VoxType.Bench.V2;

/// <summary>
/// Counts the generateContent requests each clip makes, through .NET's HTTP diagnostics, without touching Dhun's code.
/// Economy's pause guesses are requests too: one sent and then thrown away is billed but invisible in the final result.
/// The count follows the clip's async flow (AsyncLocal), so clips running side by side don't mix.
/// </summary>
internal sealed class RequestTap : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    private static readonly AsyncLocal<Scope?> Current = new();
    private static int _installed;

    public sealed class Scope : IDisposable
    {
        private readonly Scope? _previous;
        private readonly List<long> _bodies = [];

        internal Scope(Scope? previous) => _previous = previous;

        /// <summary>Request body sizes, in order. A clip's request is mostly its base64 audio.</summary>
        public IReadOnlyList<long> Bodies
        {
            get
            {
                lock (_bodies) return [.. _bodies];
            }
        }

        internal void Add(long bytes)
        {
            lock (_bodies) _bodies.Add(bytes);
        }

        public void Dispose() => Current.Value = _previous;
    }

    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) == 0) DiagnosticListener.AllListeners.Subscribe(new RequestTap());
    }

    /// <summary>Count the requests made from here on, in this async flow (tasks started from it included).</summary>
    public static Scope Begin() => Current.Value = new Scope(Current.Value);

    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name == "HttpHandlerDiagnosticListener") listener.Subscribe(this);
    }

    public void OnNext(KeyValuePair<string, object?> e)
    {
        if (e.Key != "System.Net.Http.HttpRequestOut.Start" || Current.Value is not { } scope) return;
        if (e.Value?.GetType().GetProperty("Request")?.GetValue(e.Value) is not HttpRequestMessage request) return;
        if (request.Method != HttpMethod.Post || request.RequestUri?.AbsolutePath.EndsWith(":generateContent", StringComparison.Ordinal) != true) return;
        scope.Add(request.Content?.Headers.ContentLength ?? 0);
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }
}
