using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using VoxType.Mac.Platform;

namespace VoxType.Mac.UI;

internal enum Tone
{
    Neutral,
    Success,
    Error,
}

/// <summary>
/// The pill at the bottom of the screen: voice bars while Dhun listens, a word while it works, a line when something needs
/// saying. It never takes focus and clicks go through it, so the app being dictated into keeps the keyboard.
/// </summary>
public partial class PillWindow : Window
{
    private static readonly IBrush Paper = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF4));
    private static readonly IBrush Good = new SolidColorBrush(Color.FromRgb(0x9B, 0xE0, 0xA6));
    private static readonly IBrush Bad = new SolidColorBrush(Color.FromRgb(0xFF, 0x9C, 0x8F));
    private static readonly double[] Shape = [0.55, 0.85, 1.0, 0.8, 0.5]; // the bars' heights relative to the loudest

    private readonly DispatcherTimer _hide;
    private readonly DispatcherTimer _animate;
    private double _level;
    private double _shown;
    private double _phase;
    private bool _working;

    public PillWindow()
    {
        InitializeComponent();
        _hide = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _hide.Tick += (_, _) => HideNow();
        _animate = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => Animate());
        SizeChanged += (_, _) => Place();
    }

    internal void ShowListening(string? hint = null)
    {
        _working = false;
        _level = 0;
        Bars.IsVisible = true;
        Say(hint ?? "Listening", Paper, dim: true);
        _hide.Stop();
        Appear();
    }

    /// <summary>Words so far (Private mode shows them a phrase at a time): the end of the text, where the speaker is.</summary>
    internal void ShowTranscript(string text)
    {
        if (!IsVisible || _working) return;
        var trimmed = text.Trim();
        Say(trimmed.Length > 60 ? "…" + trimmed[^59..].TrimStart() : trimmed, Paper, dim: false);
    }

    /// <summary>The microphone's level, 0 to 1.</summary>
    internal void SetLevel(double level) => _level = Math.Clamp(level, 0, 1);

    internal void ShowWorking(string text)
    {
        _working = true;
        Bars.IsVisible = true;
        Say(text, Paper, dim: true);
        _hide.Stop();
        Appear();
    }

    internal void ShowMessage(string text, Tone tone, TimeSpan? duration = null)
    {
        _working = false;
        Bars.IsVisible = false;
        Say(text, tone switch { Tone.Success => Good, Tone.Error => Bad, _ => Paper }, dim: false);
        Appear();
        _hide.Interval = duration ?? TimeSpan.FromSeconds(Math.Clamp(2 + text.Length / 18.0, 2.5, 9));
        _hide.Stop();
        _hide.Start();
    }

    internal void HideNow()
    {
        _hide.Stop();
        _animate.Stop();
        Hide();
    }

    private void Say(string text, IBrush brush, bool dim)
    {
        Message.Text = text;
        Message.Foreground = brush;
        Message.Opacity = dim ? 0.72 : 1;
    }

    private void Appear()
    {
        if (!IsVisible) Show();
        MacOverlay();
        Place();
        if (Bars.IsVisible) _animate.Start();
        else _animate.Stop();
    }

    // Bottom centre of the main screen, above the Dock.
    private void Place()
    {
        if (Screens.Primary is not { } screen) return;
        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        var width = (int)(Bounds.Width * scale);
        var height = (int)(Bounds.Height * scale);
        Position = new PixelPoint(area.X + (area.Width - width) / 2, area.Bottom - height - (int)(56 * scale));
    }

    private void Animate()
    {
        _phase += 0.33;
        // Rise fast, fall slowly, so speech reads as speech and not flicker.
        var target = _working ? 0.25 + 0.2 * Math.Sin(_phase) : Math.Sqrt(_level);
        _shown = target > _shown ? target : _shown * 0.82 + target * 0.18;
        for (var i = 0; i < Bars.Children.Count; i++)
        {
            var wave = _working ? 0.6 + 0.4 * Math.Sin(_phase - i * 0.9) : 1;
            Bars.Children[i].Height = 4 + 14 * _shown * Shape[i] * wave;
        }
    }

    // On a Mac: above full-screen apps and on every Space, ignoring clicks, never in the window cycle.
    private void MacOverlay()
    {
        if (!OperatingSystem.IsMacOS() || TryGetPlatformHandle() is not { } handle || handle.Handle == IntPtr.Zero) return;
        try
        {
            using var pool = ObjC.Pool.Open();
            var window = handle.Handle;
            if (!ObjC.SendBool(window, ObjC.Sel("isKindOfClass:"), ObjC.Class("NSWindow"))) window = ObjC.Send(window, ObjC.Sel("window"));
            if (window == IntPtr.Zero) return;
            ObjC.SendVoid(window, ObjC.Sel("setIgnoresMouseEvents:"), true);
            ObjC.SendVoid(window, ObjC.Sel("setHidesOnDeactivate:"), false);
            // canJoinAllSpaces | stationary | ignoresCycle | fullScreenAuxiliary
            ObjC.SendVoid(window, ObjC.Sel("setCollectionBehavior:"), (nuint)(1 | 16 | 64 | 256));
            ObjC.SendVoid(window, ObjC.Sel("setLevel:"), (nint)25); // NSStatusWindowLevel
        }
        catch (Exception ex)
        {
            Core.Diagnostics.Log.Error("The pill couldn't be made an overlay", ex);
        }
    }
}
