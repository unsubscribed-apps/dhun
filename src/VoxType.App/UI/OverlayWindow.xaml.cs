using System.Diagnostics;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using VoxType.App.Platform;
using VoxType.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace VoxType.App.UI;

internal enum OverlayTone
{
    Neutral,
    Success,
    Error,
}

/// <summary>
/// The floating pill, by the text cursor or at the bottom of the screen. It never takes focus and clicks pass through it,
/// so the app you are dictating into keeps its cursor.
/// </summary>
internal partial class OverlayWindow : Window
{
    private static readonly Brush Primary = Frozen(0xF5, 0xF5, 0xF7);
    private static readonly Brush Muted = Frozen(0x8E, 0x8E, 0x93);
    private static readonly Brush Voice = Frozen(0xF2, 0xB7, 0x05); // Dhun yellow: Dhun is hearing you
    private static readonly Brush Warning = Frozen(0xF2, 0xB7, 0x05);
    private static readonly Brush Danger = Frozen(0xFF, 0x6B, 0x60);
    private static readonly double[] BarShape = [0.55, 1.0, 0.75, 0.45];
    private const int TailLength = 150;

    private readonly DispatcherTimer _hideTimer = new();
    private readonly DispatcherTimer _elapsedTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ScaleTransform[] _bars;
    private Lead _lead;
    private string _transcript = "";
    private string _placeholder = "Listening";
    private bool _liveText = true;
    private TimeSpan _sessionStart;
    private Rect? _anchor; // the text cursor, in screen pixels
    private double _level; // smoothed loudness, 0 to 1
    private double _targetLevel;
    private bool _animating;
    private bool _hiding;

    public OverlayWindow()
    {
        InitializeComponent();
        _bars = BuildBars();
        _hideTimer.Tick += (_, _) => HideNow();
        _elapsedTimer.Tick += (_, _) => ShowElapsed();
        SizeChanged += (_, _) => Reposition();
    }

    private enum Lead
    {
        None,
        Voice,
        Working,
        Mark,
        Glyph,
    }

    /// <summary>Create the window ahead of time, so the first dictation doesn't wait for it.</summary>
    public void Prepare() => new WindowInteropHelper(this).EnsureHandle();

    /// <summary>Forget the previous dictation's text. Without live text, the pill shows a running time instead.</summary>
    public void BeginSession(bool liveText)
    {
        _transcript = "";
        _level = 0;
        _targetLevel = 0;
        _liveText = liveText;
        _sessionStart = _clock.Elapsed;
    }

    /// <summary>
    /// Open by the text cursor (screen pixels) instead of at the bottom of the screen. Null puts the pill back at the
    /// bottom, centered on the monitor you're working on.
    /// </summary>
    public void Anchor(Rect? caret)
    {
        _anchor = caret;
        if (IsVisible) Reposition();
    }

    public void ShowListening() => ShowLive("Listening", hint: "Esc");

    /// <summary>The key is down but a cold microphone isn't sending sound yet: words said now would be lost, so say wait.</summary>
    public void ShowWaitingForMic()
    {
        Present(Lead.Working, hint: "Esc");
        SetBody("Starting the mic…", Muted);
    }

    /// <summary>A spoken edit or a retry is on its way.</summary>
    public void ShowWorking(string label)
    {
        Present(Lead.Working);
        SetBody(label, Muted);
    }

    /// <summary>The last dictation was changed in place (or taken out, when <paramref name="text"/> is empty).</summary>
    public void ShowEdited(string text)
    {
        Present(Lead.Glyph, glyph: "", glyphBrush: Primary, autoHide: TimeSpan.FromSeconds(1.8));
        if (text.Length == 0) SetBody("Removed", dim: false);
        else SetBody(Tail(text), dim: false, note: "edited");
    }

    /// <summary>A fix the user made was added to the dictionary. Shown at the bottom, away from the text they're editing.</summary>
    public void ShowLearned(string term)
    {
        _anchor = null;
        Present(Lead.Mark, autoHide: TimeSpan.FromSeconds(3));
        SetBody($"Learned {term}", dim: false, note: "Added to your dictionary");
    }

    public void ShowHandsFree(string triggerName) => ShowLive("Hands-free", hint: $"Tap {triggerName} to finish");

    public void ShowTranscript(string text)
    {
        _transcript = text;
        if (IsVisible && !_hiding && _lead is Lead.Voice or Lead.Working) SetBody(Tail(text), dim: _lead == Lead.Working);
    }

    public void ShowTimeLeft(TimeSpan left) => HintText.Text = $"{Math.Ceiling(left.TotalSeconds):0}s left";

    public void ShowFinishing()
    {
        Present(Lead.Working);
        if (_transcript.Length > 0) SetBody(Tail(_transcript), dim: true);
        else SetBody("Transcribing", Muted);
    }

    public void ShowOutcome(InsertOutcome outcome, string text, bool partial)
    {
        if (outcome.Kind == InsertOutcomeKind.Pasted)
        {
            Present(Lead.Glyph, glyph: "", glyphBrush: Primary, autoHide: TimeSpan.FromSeconds(partial ? 4 : 1.4));
            SetBody(Tail(text), dim: false, note: partial ? "may be incomplete" : null);
        }
        else
        {
            Present(Lead.Glyph, glyph: "", glyphBrush: Warning, autoHide: TimeSpan.FromSeconds(6));
            SetBody(outcome.Message, dim: false);
        }
        Announce();
    }

    // Narrator and other screen readers read the pill's messages and outcomes, never the live words while you talk.
    private void Announce()
    {
        var peer = UIElementAutomationPeer.FromElement(Body) ?? UIElementAutomationPeer.CreatePeerForElement(Body);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    public void ShowMessage(string message, OverlayTone tone)
    {
        if (tone == OverlayTone.Neutral) Present(Lead.Mark, autoHide: TimeSpan.FromSeconds(2.5));
        else Present(Lead.Glyph, glyph: tone == OverlayTone.Error ? "" : "", glyphBrush: tone == OverlayTone.Error ? Danger : Primary,
            autoHide: TimeSpan.FromSeconds(tone == OverlayTone.Error ? 6 : 2.5));
        SetBody(message, dim: false);
        Announce();
    }

    /// <summary>After a manual start: the app lives in the tray, so say it's running.</summary>
    public void ShowReady(string triggerName)
    {
        _anchor = null;
        Present(Lead.Mark, autoHide: TimeSpan.FromSeconds(3.5));
        SetBody($"{Product.Name} is ready", dim: false, note: $"Hold {triggerName} to dictate");
    }

    /// <summary>After a lone tap: explain the gesture instead of doing nothing.</summary>
    public void ShowHint(string triggerName)
    {
        _anchor = null;
        Present(Lead.Mark, autoHide: TimeSpan.FromSeconds(3.5));
        SetBody($"Hold {triggerName} while you talk", dim: false, note: "Double-tap for hands-free");
    }

    public void SetLevel(float level) => _targetLevel = Math.Sqrt(Math.Clamp(level, 0f, 1f));

    public void HideNow()
    {
        _hideTimer.Stop();
        _elapsedTimer.Stop();
        if (!IsVisible || _hiding) return;
        _hiding = true;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140));
        fade.Completed += (_, _) =>
        {
            if (!_hiding) return; // shown again while fading out
            _hiding = false;
            Hide();
            StopAnimating();
        };
        Root.BeginAnimation(OpacityProperty, fade);
        RootShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(4, TimeSpan.FromMilliseconds(140)));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        var style = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE).ToInt64();
        style |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TRANSPARENT;
        NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, new IntPtr(style));
    }

    private void ShowLive(string placeholder, string hint)
    {
        _placeholder = placeholder;
        Present(Lead.Voice, hint: hint);
        if (_transcript.Length > 0) SetBody(Tail(_transcript), dim: false);
        else if (_liveText) SetBody(placeholder, Muted);
        else
        {
            ShowElapsed();
            _elapsedTimer.Start();
        }
    }

    // For engines without live text: "Listening 0:07", so a long dictation still shows it is being heard.
    private void ShowElapsed()
    {
        if (_lead != Lead.Voice || _hiding)
        {
            _elapsedTimer.Stop();
            return;
        }
        var elapsed = _clock.Elapsed - _sessionStart;
        Body.Inlines.Clear();
        Body.Inlines.Add(new Run(_placeholder) { Foreground = Muted });
        Body.Inlines.Add(new Run($"  {(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}") { Foreground = Primary });
        Body.Opacity = 1;
    }

    private void Present(Lead lead, string? glyph = null, Brush? glyphBrush = null, string? hint = null, TimeSpan? autoHide = null)
    {
        var newGlyph = lead == Lead.Glyph && (_lead != Lead.Glyph || Glyph.Text != glyph);
        _lead = lead;
        if (lead != Lead.Voice) _elapsedTimer.Stop();
        foreach (var bar in Wave.Children.OfType<Border>()) bar.Background = lead == Lead.Voice ? Voice : Primary;
        Wave.Visibility = lead is Lead.Voice or Lead.Working ? Visibility.Visible : Visibility.Collapsed;
        Mark.Visibility = lead == Lead.Mark ? Visibility.Visible : Visibility.Collapsed;
        Glyph.Visibility = lead == Lead.Glyph ? Visibility.Visible : Visibility.Collapsed;
        Glyph.Text = glyph ?? "";
        Glyph.Foreground = glyphBrush ?? Primary;
        Hint.Visibility = hint is null ? Visibility.Collapsed : Visibility.Visible;
        HintText.Text = hint ?? "";

        if (lead is Lead.Voice or Lead.Working) StartAnimating();
        else StopAnimating();

        _hideTimer.Stop();
        if (autoHide is { } delay)
        {
            _hideTimer.Interval = delay;
            _hideTimer.Start();
        }

        if (!IsVisible || _hiding) Enter();
        if (newGlyph) PopGlyph();
        Reposition();
    }

    private void SetBody(string text, bool dim, string? note = null)
    {
        Body.Inlines.Clear();
        Body.Inlines.Add(new Run(text) { Foreground = Primary });
        if (note is not null) Body.Inlines.Add(new Run("  " + note) { Foreground = Muted });
        Body.Opacity = dim ? 0.62 : 1;
    }

    private void SetBody(string text, Brush brush)
    {
        Body.Inlines.Clear();
        Body.Inlines.Add(new Run(text) { Foreground = brush });
        Body.Opacity = 1;
    }

    // Rises out of the taskbar with a small spring, the way a sheet settles.
    private void Enter()
    {
        _hiding = false;
        if (!IsVisible) Show();
        var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.3 };
        Root.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(140)));
        RootShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        RootScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = spring });
        RootScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = spring });
    }

    private void PopGlyph()
    {
        var pop = new DoubleAnimation(0.6, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        GlyphScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        GlyphScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
    }

    private ScaleTransform[] BuildBars() => BarShape.Select(_ =>
    {
        var scale = new ScaleTransform(1, 0.3);
        Wave.Children.Add(new Border
        {
            Width = 2.5,
            Height = 16,
            Margin = new Thickness(1.25, 0, 1.25, 0),
            CornerRadius = new CornerRadius(1.25),
            Background = Primary,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = scale,
        });
        return scale;
    }).ToArray();

    private void StartAnimating()
    {
        if (_animating) return;
        CompositionTarget.Rendering += Animate;
        _animating = true;
    }

    private void StopAnimating()
    {
        if (!_animating) return;
        CompositionTarget.Rendering -= Animate;
        _animating = false;
    }

    // Every frame while the bars are on screen.
    private void Animate(object? sender, EventArgs e)
    {
        var t = _clock.Elapsed.TotalSeconds;
        _level += (_targetLevel - _level) * (_targetLevel > _level ? 0.5 : 0.12); // fast attack, slow release
        for (var i = 0; i < _bars.Length; i++)
        {
            var height = _lead == Lead.Voice
                ? 0.3 + 0.05 * Math.Sin(t * 2.2 + i) + 0.7 * BarShape[i] * Math.Min(1, _level * 1.8) * (0.75 + 0.25 * Math.Sin(t * 11 + i * 2.1))
                : 0.32 + 0.3 * (0.5 + 0.5 * Math.Sin(t * 6 - i * 0.9)); // a slow sweep while Gemini finishes
            _bars[i].ScaleY = Math.Clamp(height, 0.28, 1);
        }
        Wave.Opacity = _lead == Lead.Working ? 0.6 : 1;
    }

    // In screen pixels, so it lands right on monitors with different scaling. The window's margin holds the shadow,
    // so the pill itself starts `margin` pixels inside it.
    private void Reposition()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !NativeMethods.GetWindowRect(handle, out var bounds)) return;
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var margin = (int)Math.Round(Root.Margin.Left * scale);
        var gap = (int)Math.Round(8 * scale);
        int width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top;

        int x, y;
        Forms.Screen screen;
        if (_anchor is { } caret)
        {
            screen = Forms.Screen.FromPoint(new Drawing.Point((int)caret.X, (int)caret.Y));
            var area = screen.WorkingArea;
            x = (int)caret.X - (int)Math.Round(12 * scale) - margin; // the pill's edge just left of the cursor
            y = (int)caret.Bottom + gap - margin;
            if (y + height - margin > area.Bottom) y = (int)caret.Top - gap - height + margin; // no room below: above the line
            x = Math.Clamp(x, area.Left - margin, Math.Max(area.Left - margin, area.Right - width + margin));
        }
        else
        {
            var foreground = NativeMethods.GetForegroundWindow();
            screen = foreground != IntPtr.Zero ? Forms.Screen.FromHandle(foreground) : Forms.Screen.PrimaryScreen!;
            var area = screen.WorkingArea;
            x = area.Left + (area.Width - width) / 2;
            y = area.Bottom - height + margin - (int)Math.Round(20 * scale);
        }
        NativeMethods.SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    private static string Tail(string text) =>
        text.Length <= TailLength ? text : "…" + text[^TailLength..].TrimStart();

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
