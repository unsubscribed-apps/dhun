using VoxType.Core.Storage;

namespace VoxType.Core.Tests;

public sealed class DataMigrationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("migration-tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Former => Path.Combine(_folder, Product.FormerName);

    private string Current => Path.Combine(_folder, Product.Name);

    private void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void Moves_the_whole_folder_when_the_new_one_does_not_exist()
    {
        Write(Path.Combine(Former, "settings.json"), "old settings");
        Write(Path.Combine(Former, "models", "parakeet", "encoder.onnx"), "model");

        var moved = DataMigration.Merge(Former, Current);

        Assert.Single(moved);
        Assert.False(Directory.Exists(Former));
        Assert.Equal("old settings", File.ReadAllText(Path.Combine(Current, "settings.json")));
        Assert.Equal("model", File.ReadAllText(Path.Combine(Current, "models", "parakeet", "encoder.onnx")));
    }

    [Fact]
    public void Merges_into_an_existing_folder_without_replacing_anything()
    {
        Write(Path.Combine(Former, "usage.json"), "old usage");
        Write(Path.Combine(Former, "settings.json"), "old settings");
        Write(Path.Combine(Former, "logs", "myna.log"), "old log");
        Write(Path.Combine(Current, "settings.json"), "new settings");
        Write(Path.Combine(Current, "logs", "dhun.log"), "new log");

        DataMigration.Merge(Former, Current);

        Assert.Equal("old usage", File.ReadAllText(Path.Combine(Current, "usage.json")));
        Assert.Equal("new settings", File.ReadAllText(Path.Combine(Current, "settings.json")));
        Assert.Equal("old log", File.ReadAllText(Path.Combine(Current, "logs", "myna.log")));
        Assert.Equal("new log", File.ReadAllText(Path.Combine(Current, "logs", "dhun.log")));
        // What couldn't move stays where it was, with nothing lost.
        Assert.Equal("old settings", File.ReadAllText(Path.Combine(Former, "settings.json")));
        Assert.False(Directory.Exists(Path.Combine(Former, "logs")));
    }

    [Fact]
    public void Does_nothing_without_a_former_folder_and_again_after_moving()
    {
        Assert.Empty(DataMigration.Merge(Former, Current));
        Assert.False(Directory.Exists(Current));

        Write(Path.Combine(Former, "metrics.json"), "metrics");
        Assert.NotEmpty(DataMigration.Merge(Former, Current));
        Assert.Empty(DataMigration.Merge(Former, Current));
    }
}
