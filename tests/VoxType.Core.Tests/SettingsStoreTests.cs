using VoxType.Core.Settings;

namespace VoxType.Core.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("settings-tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Imports_settings_saved_under_the_old_name_once()
    {
        var legacy = new SettingsStore(Path.Combine(_folder, "VoxType", "settings.json"));
        legacy.Save(new AppSettings { Trigger = TriggerKey.CapsLock });
        var store = new SettingsStore(Path.Combine(_folder, "Dhun", "settings.json"));

        Assert.True(store.ImportFrom(legacy.FilePath));
        Assert.Equal(TriggerKey.CapsLock, store.Load().Trigger);

        // Later changes stay put: the old file never overwrites the new one.
        store.Save(new AppSettings { Trigger = TriggerKey.RightAlt });
        Assert.False(store.ImportFrom(legacy.FilePath));
        Assert.Equal(TriggerKey.RightAlt, store.Load().Trigger);
    }

    [Fact]
    public void Import_without_old_settings_does_nothing()
    {
        var store = new SettingsStore(Path.Combine(_folder, "Dhun", "settings.json"));
        Assert.False(store.ImportFrom(Path.Combine(_folder, "missing", "settings.json")));
        Assert.False(File.Exists(store.FilePath));
    }

    [Fact]
    public void Theme_round_trips_and_defaults_to_system()
    {
        var store = new SettingsStore(Path.Combine(_folder, "settings.json"));
        Assert.Equal(ThemePreference.System, store.Load().Theme);

        store.Save(new AppSettings { Theme = ThemePreference.Light });
        Assert.Equal(ThemePreference.Light, store.Load().Theme);
    }
}
