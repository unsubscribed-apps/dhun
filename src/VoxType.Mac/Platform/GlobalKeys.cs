using SharpHook;
using SharpHook.Data;
using SharpHook.Providers;
using VoxType.Core.Diagnostics;
using VoxType.Core.Settings;

namespace VoxType.Mac.Platform;

/// <summary>A key event from the hook: which key, pressed or released, and whether Shift was down.</summary>
internal readonly record struct KeyEvent(KeyCode Key, bool IsDown, bool Shift);

/// <summary>
/// Every key press system-wide, through a CGEventTap (libuiohook via SharpHook), which needs the Accessibility permission.
/// The handler runs on the hook's thread and must return at once: it says whether to keep the key from apps, nothing more.
/// Avalonia's main loop is the main run loop the tap needs.
/// </summary>
internal sealed class GlobalKeys : IDisposable
{
    private SimpleGlobalHook? _hook;

    /// <summary>Return true to keep the key from apps.</summary>
    public Func<KeyEvent, bool>? Handler { get; set; }

    /// <summary>The hook stopped (Accessibility was turned off, or it couldn't start). Raised on the hook's thread.</summary>
    public event Action<string>? Stopped;

    public bool IsRunning => _hook?.IsRunning == true;

    public static KeyCode KeyFor(TriggerKey trigger) => trigger switch
    {
        TriggerKey.RightCommand => KeyCode.VcRightMeta,
        TriggerKey.Function => KeyCode.VcFunction,
        _ => KeyCode.VcRightAlt,
    };

    public static string DisplayName(TriggerKey trigger) => trigger switch
    {
        TriggerKey.RightCommand => "Right Command",
        TriggerKey.Function => "Fn",
        _ => "Right Option",
    };

    /// <summary>The Mac keys Settings offers; Windows-only choices read as Right Option.</summary>
    public static TriggerKey ForMac(TriggerKey trigger) => trigger is TriggerKey.RightCommand or TriggerKey.Function ? trigger : TriggerKey.RightAlt;

    /// <summary>Whether macOS lets Dhun see keys, asking the user (the system's own prompt) when <paramref name="prompt"/>.</summary>
    public static bool Allowed(bool prompt) => UioHookProvider.Instance.IsAxApiEnabled(prompt);

    public void Start()
    {
        if (IsRunning) return;
        _hook?.Dispose();
        var hook = new SimpleGlobalHook();
        hook.KeyPressed += (_, e) => OnKey(e, isDown: true);
        hook.KeyReleased += (_, e) => OnKey(e, isDown: false);
        _hook = hook;
        hook.RunAsync(GlobalHookType.Keyboard, useBackgroundThread: true).ContinueWith(run =>
        {
            var why = run.Exception?.InnerException is HookException { Result: var result } ? result.ToString() : run.Exception?.InnerException?.Message ?? "stopped";
            if (run.IsFaulted) Log.Error($"keyboard hook stopped: {why}");
            Stopped?.Invoke(why);
        }, TaskScheduler.Default);
        Log.Info("keyboard hook started");
    }

    public void Dispose()
    {
        _hook?.Dispose();
        _hook = null;
    }

    private void OnKey(KeyboardHookEventArgs e, bool isDown)
    {
        try
        {
            if (Handler?.Invoke(new KeyEvent(e.Data.KeyCode, isDown, e.RawEvent.Mask.HasShift())) == true) e.SuppressEvent = true;
        }
        catch (Exception ex)
        {
            Log.Error("Key handling failed", ex); // a throw here would end the hook
        }
    }
}
