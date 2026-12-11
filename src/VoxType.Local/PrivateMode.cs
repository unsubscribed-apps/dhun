using System.Diagnostics;
using VoxType.Core.Diagnostics;

namespace VoxType.Local;

/// <summary>
/// Private mode's models on this computer: the one-time download (it outlives the Settings window and resumes where it
/// stopped), and loading them ahead of the first dictation, since Parakeet takes several seconds to load the first time.
/// Used on the UI thread, which progress and <see cref="Changed"/> come back to.
/// </summary>
public static class PrivateMode
{
    private static CancellationTokenSource? _download;
    private static Task? _warming;

    public static bool Downloading => _download is not null;

    public static (long Done, long Total) Progress { get; private set; }

    /// <summary>Why the last download stopped, for Settings; null after a clean one.</summary>
    public static string? Problem { get; private set; }

    /// <summary>The download moved on, finished or stopped. Raised on the UI thread.</summary>
    public static event Action? Changed;

    public static async void StartDownload()
    {
        if (_download is not null) return;
        _download = new CancellationTokenSource();
        Problem = null;
        Progress = (LocalModels.TotalBytes - LocalModels.Missing, LocalModels.TotalBytes);
        var progress = new Progress<(long Done, long Total)>(report =>
        {
            Progress = report;
            Changed?.Invoke();
        });
        Changed?.Invoke();
        try
        {
            Log.Info($"Private mode: downloading {LocalModels.Missing / 1_000_000} MB");
            await LocalModels.InstallAsync(progress, _download.Token);
            Log.Info("Private mode: downloaded");
            WarmUp();
        }
        catch (OperationCanceledException)
        {
            Log.Info("Private mode: download stopped");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Log.Error("Private mode download failed", ex);
            Problem = ex is InvalidDataException
                ? ex.Message
                : "The download stopped. Check your connection and try again: it picks up where it left off.";
        }
        finally
        {
            _download.Dispose();
            _download = null;
            Changed?.Invoke();
        }
    }

    public static void CancelDownload() => _download?.Cancel();

    /// <summary>Delete the models and free the memory and disk they use.</summary>
    public static void Remove()
    {
        LocalEngine.Shared.Unload();
        LocalModels.Remove();
        Log.Info("Private mode: models removed");
        Changed?.Invoke();
    }

    /// <summary>Load the models in the background if they're installed and not loaded yet.</summary>
    public static void WarmUp()
    {
        if (!LocalModels.Installed || LocalEngine.Shared.Loaded || _warming is { IsCompleted: false }) return;
        _warming = Task.Run(async () =>
        {
            var clock = Stopwatch.StartNew();
            try
            {
                await LocalEngine.Shared.WarmUpAsync();
                Log.Info($"Private mode: models loaded in {clock.Elapsed.TotalSeconds:F1} s ({LocalEngine.Shared.Threads} threads)");
            }
            catch (Exception ex)
            {
                Log.Error("Private mode: models didn't load", ex);
            }
        });
    }
}
