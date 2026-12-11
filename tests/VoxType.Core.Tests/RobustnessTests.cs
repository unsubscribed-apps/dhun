using VoxType.Core.History;
using VoxType.Core.Settings;
using VoxType.Core.Storage;
using VoxType.Core.Transcription;

namespace VoxType.Core.Tests;

public sealed class RobustnessTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("robustness-tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void A_damaged_settings_file_falls_back_to_the_last_good_save_and_is_kept()
    {
        var store = new SettingsStore(Path.Combine(_folder, "settings.json"));
        store.Save(new AppSettings { Vocabulary = ["quill.com"], Trigger = TriggerKey.CapsLock });
        store.Save(new AppSettings { Vocabulary = ["quill.com", "Kaitlyn"], Trigger = TriggerKey.CapsLock }); // the first is now the backup
        File.WriteAllText(store.FilePath, "{ \"vocabulary\": [\"quill.com\", "); // cut off mid-write

        var settings = store.Load();
        Assert.Equal(["quill.com"], settings.Vocabulary); // the backup, not the defaults
        Assert.Equal(TriggerKey.CapsLock, settings.Trigger);
        Assert.NotNull(store.LoadProblem);
        Assert.Single(Directory.GetFiles(_folder, "settings.json.broken-*")); // kept for recovery, never overwritten
    }

    [Fact]
    public void Without_a_backup_a_damaged_file_loads_defaults_and_says_so()
    {
        var store = new SettingsStore(Path.Combine(_folder, "settings.json"));
        File.WriteAllText(store.FilePath, "not json");
        Assert.Equal(TriggerKey.RightCtrl, store.Load().Trigger);
        Assert.Contains("no backup", store.LoadProblem);
    }

    [Fact]
    public void Unknown_names_and_missing_lists_do_not_reset_everything()
    {
        var store = new SettingsStore(Path.Combine(_folder, "settings.json"));
        File.WriteAllText(store.FilePath, """
            { "trigger": "CapsLock", "theme": "Sepia", "vocabulary": null, "learnedCorrections": [null, { "heard": "", "meant": "x" }] }
            """);

        var settings = store.Load();
        Assert.Null(store.LoadProblem);
        Assert.Equal(TriggerKey.CapsLock, settings.Trigger); // kept
        Assert.Equal(ThemePreference.System, settings.Theme); // a theme from a newer version reads as the default
        Assert.Empty(settings.Vocabulary);
        Assert.Empty(settings.LearnedCorrections);
        Assert.Equal(MicrophoneReady.AfterUse, settings.MicrophoneReady);
    }

    [Fact]
    public void Saves_replace_the_file_whole_and_keep_one_backup()
    {
        var path = Path.Combine(_folder, "data.json");
        SafeFile.Write(path, "one"u8);
        SafeFile.Write(path, "two"u8);
        Assert.Equal("two", File.ReadAllText(path));
        Assert.Equal("one", File.ReadAllText(path + ".bak"));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));

        File.Delete(path);
        Assert.Equal("one"u8.ToArray(), SafeFile.Read(path)); // the backup when the file is gone
    }

    [Fact]
    public void Unreadable_history_is_set_aside_not_overwritten_and_clearing_removes_every_copy()
    {
        var store = new HistoryStore(Path.Combine(_folder, "history.dat"));
        File.WriteAllText(store.FilePath, "not encrypted history");
        Assert.Empty(store.Load());

        store.Add(new HistoryEntry(DateTimeOffset.Now, "Hello.", "notepad", "Live", 1.2));
        Assert.Single(Directory.GetFiles(_folder, "history.dat.broken-*"));
        store.Add(new HistoryEntry(DateTimeOffset.Now, "Again.", "notepad", "Live", 1.0));
        Assert.Equal(2, store.Load().Count);

        store.Clear();
        Assert.Empty(Directory.GetFiles(_folder, "history.dat*"));
    }

    [Fact]
    public void An_empty_or_cut_off_rewrite_is_a_failure_not_an_empty_text()
    {
        Assert.Equal("Shorter.", TextRewriter.Accept(new ClipResponse { Text = "Shorter.", FinishReason = "STOP" }));
        Assert.Throws<TranscriptionException>(() => TextRewriter.Accept(new ClipResponse { Text = "", FinishReason = "SAFETY" }));
        Assert.Throws<TranscriptionException>(() => TextRewriter.Accept(new ClipResponse { Text = "Half of i", FinishReason = "MAX_TOKENS" }));
        Assert.Throws<TranscriptionException>(() => TextRewriter.Accept(new ClipResponse { Text = "", FinishReason = "STOP" }));
        Assert.Throws<TranscriptionException>(() => TextRewriter.Accept(new ClipResponse { BlockReason = "OTHER" }));
    }
}
