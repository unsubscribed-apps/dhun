using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using VoxType.App.Platform;
using VoxType.Core;

namespace VoxType.App.UI;

/// <summary>The system tray icon: the Dhun mark in the taskbar's colors, yellow while listening.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _header;
    private Icon _idle;
    private Icon _active;
    private DictationState _state;

    public TrayIcon(DictationController controller, Action openSettings, Action quit)
    {
        (_idle, _active) = CreateIcons();
        _header = new ToolStripMenuItem { Enabled = false };
        var copyLast = new ToolStripMenuItem("Copy last dictation", null, (_, _) => controller.CopyLastTranscript());
        var retry = new ToolStripMenuItem("Try last dictation again with Live", null, async (_, _) => await controller.RetryToClipboardAsync());
        _menu = new ContextMenuStrip { Font = new Font(UiFont(), 9.75f), Padding = new Padding(4, 6, 4, 6), ShowImageMargin = false };
        _menu.Items.Add(_header);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(copyLast);
        _menu.Items.Add(retry);
        _menu.Items.Add(new ToolStripMenuItem("Settings", null, (_, _) => openSettings()));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem($"Quit {Product.Name}", null, (_, _) => quit()));
        foreach (ToolStripItem item in _menu.Items)
            if (item is ToolStripMenuItem) item.Padding = new Padding(8, 6, 24, 6);
        ApplyTheme();

        _menu.Opening += (_, _) =>
        {
            _header.Text = $"Hold {controller.TriggerName} to dictate";
            copyLast.Enabled = controller.LastTranscript is not null;
            copyLast.ShortcutKeyDisplayString = $"or Alt+{controller.TriggerName} to paste";
            retry.Text = $"Try last dictation again with {controller.RetryEngineName}";
            retry.Enabled = controller.CanRetry;
        };
        _menu.Opened += (_, _) => DarkFrame.RoundPopup(_menu.Handle, MenuRenderer.Palette(ThemeManager.IsDark).Border.ToMedia());

        _notifyIcon = new NotifyIcon { Icon = _idle, Text = Product.Name, ContextMenuStrip = _menu, Visible = true };
        _notifyIcon.DoubleClick += (_, _) => openSettings();
        controller.StateChanged += state =>
        {
            _state = state;
            _notifyIcon.Icon = state == DictationState.Idle ? _idle : _active;
        };
        ThemeManager.Changed += OnThemeChanged;
    }

    public void Dispose()
    {
        ThemeManager.Changed -= OnThemeChanged;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _idle.Dispose();
        _active.Dispose();
    }

    private static (Icon Idle, Icon Active) CreateIcons() =>
        (IconFactory.CreateTrayIcon(active: false, ThemeManager.TaskbarIsDark), IconFactory.CreateTrayIcon(active: true, ThemeManager.TaskbarIsDark));

    // The taskbar and the app theme can change independently; redraw both icon and menu.
    private void OnThemeChanged()
    {
        var (oldIdle, oldActive) = (_idle, _active);
        (_idle, _active) = CreateIcons();
        _notifyIcon.Icon = _state == DictationState.Idle ? _idle : _active;
        oldIdle.Dispose();
        oldActive.Dispose();
        ApplyTheme();
    }

    private void ApplyTheme() => _menu.Renderer = new MenuRenderer(MenuRenderer.Palette(ThemeManager.IsDark));

    private static string UiFont() =>
        FontFamily.Families.Any(family => family.Name == "Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";
}

internal sealed record MenuPalette(Color Background, Color Text, Color Muted, Color Hover, Color Line, Color Border);

/// <summary>Menu rows that match the settings window, in its light or dark palette.</summary>
internal sealed class MenuRenderer(MenuPalette palette) : ToolStripProfessionalRenderer(new MenuColors(palette))
{
    // RaisedBg, TextPrimary, TextTertiary, ItemHover, Separator and RaisedBorder from Themes/Dark.xaml and Light.xaml.
    private static readonly MenuPalette Dark = new(
        Color.FromArgb(0x2B, 0x2B, 0x2E), Color.FromArgb(0xF5, 0xF5, 0xF7), Color.FromArgb(0x8E, 0x8E, 0x93),
        Color.FromArgb(0x3A, 0x3A, 0x3E), Color.FromArgb(0x3A, 0x3A, 0x3E), Color.FromArgb(0x3D, 0x3D, 0x42));

    private static readonly MenuPalette Light = new(
        Color.FromArgb(0xFF, 0xFF, 0xFF), Color.FromArgb(0x1D, 0x1D, 0x1F), Color.FromArgb(0x8E, 0x8E, 0x93),
        Color.FromArgb(0xF0, 0xF0, 0xF3), Color.FromArgb(0xE6, 0xE6, 0xEA), Color.FromArgb(0xDC, 0xDC, 0xE1));

    public static MenuPalette Palette(bool dark) => dark ? Dark : Light;

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(palette.Hover);
        using var path = Rounded(new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2), 5);
        e.Graphics.FillPath(brush, path);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? palette.Text : palette.Muted;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using var pen = new Pen(palette.Line);
        var y = e.Item.Height / 2;
        e.Graphics.DrawLine(pen, 12, y, e.Item.Width - 12, y);
    }

    // DWM draws the rounded border (see DarkFrame.RoundPopup).
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
    }

    private static GraphicsPath Rounded(RectangleF bounds, float radius)
    {
        var diameter = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed class MenuColors(MenuPalette palette) : ProfessionalColorTable
{
    public override Color ToolStripDropDownBackground => palette.Background;

    public override Color ImageMarginGradientBegin => palette.Background;

    public override Color ImageMarginGradientMiddle => palette.Background;

    public override Color ImageMarginGradientEnd => palette.Background;

    public override Color MenuBorder => palette.Background;

    public override Color MenuItemBorder => Color.Transparent;

    public override Color MenuItemSelected => palette.Hover;
}

internal static class ColorExtensions
{
    public static System.Windows.Media.Color ToMedia(this Color color) => System.Windows.Media.Color.FromRgb(color.R, color.G, color.B);
}
