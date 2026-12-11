using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace VoxType.Mac.UI;

/// <summary>
/// The Dhun mark, the same geometry as the Windows app's (MarkHead and MarkBeakShape in its Theme.xaml): a bird's head with
/// its beak open, mid-word, in a 32 x 32 box. Drawn here for the menu bar and the pill.
/// </summary>
internal static class Mark
{
    public static readonly Color Accent = Color.FromRgb(0xF2, 0xB7, 0x05);

    public static Geometry Head { get; } = new CombinedGeometry(
        GeometryCombineMode.Exclude,
        new EllipseGeometry(new Rect(13.6 - 10.2, 16.6 - 10.2, 20.4, 20.4)),
        new EllipseGeometry(new Rect(17.4 - 1.7, 13.2 - 1.7, 3.4, 3.4)));

    public static Geometry Beak { get; } = Geometry.Parse("M22.5,12.3 Q27.5,13.1 30.9,14.9 L23.3,15.7 Z M23.4,16.7 L29.7,17.7 Q26.9,19 23.1,19.1 Z");

    /// <summary>
    /// The menu bar icon at 2x (36 px for macOS's 18 pt bar). Idle it's black on clear, a template image macOS tints to
    /// match the bar; while Dhun listens it's the accent, since yellow means Dhun hears you.
    /// </summary>
    public static WindowIcon MenuBarIcon(bool listening)
    {
        const int size = 36;
        var body = listening ? Accent : Colors.Black;
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(144, 144));
        using (var context = bitmap.CreateDrawingContext())
        {
            // 18 x 18 points at 144 dpi. The bird spans x 3.4 to 30.9 and y 6.4 to 26.8: scaled to fill the width, centred.
            const double scale = 17.6 / 27.5;
            using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(0.2 - 3.4 * scale, (18 - 20.4 * scale) / 2 - 6.4 * scale)))
            {
                context.DrawGeometry(new SolidColorBrush(listening ? Accent : Colors.Black), null, Beak);
                context.DrawGeometry(new SolidColorBrush(body), null, Head);
            }
        }
        using var png = new MemoryStream();
        bitmap.Save(png);
        png.Position = 0;
        return new WindowIcon(png);
    }
}
