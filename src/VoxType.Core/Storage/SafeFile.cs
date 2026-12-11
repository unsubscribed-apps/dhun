namespace VoxType.Core.Storage;

/// <summary>
/// Writes that survive a crash or a power cut, and reads that never throw away a file they can't parse. A plain write and
/// rename can leave an empty file after a power cut, and loading defaults over an unreadable settings file used to wipe
/// the API key and the dictionary on the next save.
/// </summary>
public static class SafeFile
{
    /// <summary>
    /// Write <paramref name="bytes"/> to <paramref name="path"/> in one step: a temporary file flushed to disk, then swapped in.
    /// The previous version is kept as <c>path.bak</c>.
    /// </summary>
    public static void Write(string path, ReadOnlySpan<byte> bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp"; // two writers never share a temporary file
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(path)) File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true);
            else File.Move(temp, path);
        }
        finally
        {
            if (File.Exists(temp)) TryDelete(temp);
        }
    }

    /// <summary>The file's bytes, or its backup's when the file is gone. Null when neither exists.</summary>
    public static byte[]? Read(string path)
    {
        if (File.Exists(path)) return File.ReadAllBytes(path);
        var backup = path + ".bak";
        return File.Exists(backup) ? File.ReadAllBytes(backup) : null;
    }

    /// <summary>The backup's bytes, for when the file itself can't be parsed. Null when there is none.</summary>
    public static byte[]? ReadBackup(string path)
    {
        var backup = path + ".bak";
        try
        {
            return File.Exists(backup) ? File.ReadAllBytes(backup) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Move an unreadable file aside, so a save can't overwrite what support might recover. Returns its new name.</summary>
    public static string? Quarantine(string path)
    {
        if (!File.Exists(path)) return null;
        var aside = $"{path}.broken-{DateTime.Now:yyyyMMdd-HHmmss}";
        try
        {
            File.Move(path, aside, overwrite: true);
            return aside;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Delete a file and its backup and leftovers, for data the user asked to have gone.</summary>
    public static void DeleteWithBackups(string path)
    {
        TryDelete(path);
        TryDelete(path + ".bak");
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (folder is null || !Directory.Exists(folder)) return;
        foreach (var leftover in Directory.EnumerateFiles(folder, Path.GetFileName(path) + ".*.tmp")) TryDelete(leftover);
        foreach (var leftover in Directory.EnumerateFiles(folder, Path.GetFileName(path) + ".broken-*")) TryDelete(leftover);
        if (File.Exists(path)) throw new IOException($"Could not delete {Path.GetFileName(path)}.");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Reported by the caller's own check where it matters.
        }
    }
}
