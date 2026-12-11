#if DEBUG
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Styling;

namespace VoxType.Mac.UI;

/// <summary>Development only: Settings (light and dark) and the pill's states as PNGs, for checking the layout on any OS.</summary>
internal static class Preview
{
    public static async Task RenderAsync(MacController controller, string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (var listening in new[] { false, true })
        {
            await using var icon = File.Create(Path.Combine(folder, $"menubar-{(listening ? "listening" : "idle")}.png"));
            Mark.MenuBarIcon(listening).Save(icon);
        }
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            Application.Current!.RequestedThemeVariant = theme;
            var settings = new SettingsWindow(controller) { Height = 1180 };
            settings.Show();
            await Task.Delay(600);
            Save(settings, Path.Combine(folder, $"settings-{theme}.png"));
            settings.Close();
        }

        var pill = new PillWindow();
        (string Name, Action Show)[] states =
        [
            ("listening", () => { pill.ShowListening(); pill.SetLevel(0.7); }),
            ("transcript", () => pill.ShowTranscript("Let's meet on Thursday at three and go through the launch plan together")),
            ("working", () => pill.ShowWorking("Writing")),
            ("error", () => pill.ShowMessage("Dhun hears only silence. Allow the microphone for Dhun in System Settings > Privacy & Security > Microphone.", Tone.Error)),
        ];
        foreach (var (name, show) in states)
        {
            show();
            await Task.Delay(400);
            Save(pill, Path.Combine(folder, $"pill-{name}.png"));
        }
        pill.Close();
    }

    private static void Save(Window window, string path)
    {
        var size = new PixelSize((int)Math.Ceiling(window.Bounds.Width), (int)Math.Ceiling(window.Bounds.Height));
        using var bitmap = new RenderTargetBitmap(size);
        bitmap.Render(window);
        bitmap.Save(path);
    }
}
#endif
