using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VoxType.App.Platform;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace VoxType.App.UI;

/// <summary>
/// Draws the Dhun mark (MarkHead and MarkBeakShape in Theme.xaml) for the tray, the taskbar and the .exe,
/// so every icon matches the logo inside the app.
/// </summary>
internal static class IconFactory
{
    public static readonly Color Accent = Color.FromRgb(0xF2, 0xB7, 0x05);
    private static readonly Color Paper = Color.FromRgb(0xEC, 0xEC, 0xEE);
    private static readonly Color Ink = Color.FromRgb(0x1A, 0x1A, 0x1C);
    private static readonly Color Tile = Color.FromRgb(0x1C, 0x1C, 0x1F);
    private static readonly int[] IcoSizes = [16, 20, 24, 32, 40, 48, 64, 256];

    private static readonly Lazy<BitmapFrame> WindowIconCache = new(() =>
        BitmapFrame.Create(new MemoryStream(BuildIco()), BitmapCreateOptions.None, BitmapCacheOption.OnLoad));

    /// <summary>All sizes, so the taskbar and Alt+Tab icons stay sharp.</summary>
    public static BitmapFrame WindowIcon => WindowIconCache.Value;

    /// <summary>The bare mark in the taskbar's colors; filled with the accent while Dhun listens.</summary>
    public static Drawing.Icon CreateTrayIcon(bool active, bool darkTaskbar)
    {
        var body = active ? Accent : darkTaskbar ? Paper : Ink;
        using var png = new MemoryStream(Png(Render(Forms.SystemInformation.SmallIconSize.Width, body, Accent, tile: false)));
        using var bitmap = new Drawing.Bitmap(png);
        var handle = bitmap.GetHicon();
        try
        {
            return (Drawing.Icon)Drawing.Icon.FromHandle(handle).Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(handle);
        }
    }

    /// <summary>
    /// Regenerates Assets/Dhun.ico (run Dhun.exe --export-icon path). With a preview path it also writes
    /// a strip of the tray marks and app tiles at their real sizes, for checking them by eye.
    /// </summary>
    public static void ExportAppIcon(string icoPath, string? previewPath)
    {
        File.WriteAllBytes(icoPath, BuildIco());
        if (previewPath is null) return;

        int[] sizes = [16, 20, 24, 32, 48];
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)), null, new Rect(0, 0, 400, 240));
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE)), null, new Rect(0, 160, 400, 80));
            var x = 10.0;
            foreach (var size in sizes)
            {
                context.DrawImage(Render(size, Paper, Accent, tile: false), new Rect(x, 10, size, size));
                context.DrawImage(Render(size, Accent, Accent, tile: false), new Rect(x, 70, size, size));
                context.DrawImage(Render(size, Ink, Accent, tile: false), new Rect(x, 170, size, size));
                context.DrawImage(Render(size, Paper, Accent, tile: true), new Rect(x + 200, 10, size, size));
                x += size + 12;
            }
            context.DrawImage(Render(96, Paper, Accent, tile: true), new Rect(290, 60, 96, 96));
        }
        var strip = new RenderTargetBitmap(400, 240, 96, 96, PixelFormats.Pbgra32);
        strip.Render(visual);
        File.WriteAllBytes(previewPath, Png(strip));
    }

    /// <summary>
    /// Regenerates the Mac app's icon (run Dhun.exe --export-mac-icon path): an .icns of PNGs from 16 to 1024 px. macOS
    /// icons sit on a 1024 grid with the tile 824 wide, so the tile is inset where Windows fills the square.
    /// </summary>
    public static void ExportMacIcon(string icnsPath)
    {
        (string Type, int Size)[] slots =
        [
            ("icp4", 16), ("icp5", 32), ("icp6", 64), ("ic07", 128), ("ic08", 256), ("ic09", 512), ("ic10", 1024),
            ("ic11", 32), ("ic12", 64), ("ic13", 256), ("ic14", 512),
        ];
        var images = slots.Select(slot => (slot.Type, Png: Png(MacTile(slot.Size)))).ToList();
        using var icns = new MemoryStream();
        icns.Write("icns"u8);
        WriteBigEndian(icns, 8 + images.Sum(image => 8 + image.Png.Length));
        foreach (var (type, png) in images)
        {
            icns.Write(System.Text.Encoding.ASCII.GetBytes(type));
            WriteBigEndian(icns, 8 + png.Length);
            icns.Write(png);
        }
        File.WriteAllBytes(icnsPath, icns.ToArray());
    }

    private static BitmapSource MacTile(int size)
    {
        var inner = Math.Max(1, (int)Math.Round(size * 824 / 1024.0));
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
            context.DrawImage(Render(inner, Paper, Accent, tile: true), new Rect((size - inner) / 2.0, (size - inner) / 2.0, inner, inner));
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        return bitmap;
    }

    private static void WriteBigEndian(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    public static BitmapSource Render(int size, Color body, Color beak, bool tile)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new ScaleTransform(size / 32.0, size / 32.0));
            if (tile)
            {
                var edge = new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), 0.5);
                context.DrawRoundedRectangle(new SolidColorBrush(Tile), edge, new Rect(0.25, 0.25, 31.5, 31.5), 7.2, 7.2);
            }
            // On a tile the mark sits inset; bare (tray) it fills the square, as tray icons do.
            var scale = tile ? 0.64 : 1.15;
            context.PushTransform(new ScaleTransform(scale, scale, 16.4, 16.6));
            context.DrawGeometry(new SolidColorBrush(beak), null, Shape("MarkBeakShape"));
            context.DrawGeometry(new SolidColorBrush(body), null, Shape("MarkHead"));
            context.Pop();
            context.Pop();
        }
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static Geometry Shape(string key) => (Geometry)Application.Current.FindResource(key);

    // An .ico with PNG frames.
    private static byte[] BuildIco()
    {
        var frames = IcoSizes.Select(size => Png(Render(size, Paper, Accent, tile: true))).ToArray();
        using var ico = new MemoryStream();
        using (var writer = new BinaryWriter(ico, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write((short)0);
            writer.Write((short)1);
            writer.Write((short)IcoSizes.Length);
            var offset = 6 + 16 * IcoSizes.Length;
            for (var i = 0; i < IcoSizes.Length; i++)
            {
                var side = (byte)(IcoSizes[i] >= 256 ? 0 : IcoSizes[i]);
                writer.Write(side);
                writer.Write(side);
                writer.Write((byte)0);
                writer.Write((byte)0);
                writer.Write((short)1);
                writer.Write((short)32);
                writer.Write(frames[i].Length);
                writer.Write(offset);
                offset += frames[i].Length;
            }
            foreach (var frame in frames) writer.Write(frame);
        }
        return ico.ToArray();
    }

    private static byte[] Png(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
