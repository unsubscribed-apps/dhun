namespace VoxType.Core.Diagnostics;

/// <summary>
/// Small file log in %LOCALAPPDATA%\Dhun\logs (Application Support/Dhun/logs on a Mac): timings, errors and outcomes, never
/// API keys or transcripts. Up to 1 MB per file and four files, so about a month of normal use stays readable for support.
/// </summary>
public static class Log
{
    private const long MaxBytes = 1_000_000;
    private const int KeptFiles = 3; // dhun.log.1 to .3 besides the current one
    private static readonly Lock Gate = new();
    private static readonly string FilePath = Path.Combine(Product.LocalRoot, Product.DataFolder, "logs", $"{Product.Name.ToLowerInvariant()}.log");

    public static string Folder => Path.GetDirectoryName(FilePath)!;

    public static void Info(string message) => Write("INFO ", message);

    public static void Error(string message, Exception? exception = null) =>
        Write("ERROR", exception is null ? message : $"{message}: {exception}");

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > MaxBytes) Rotate();
                File.AppendAllText(FilePath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {level} {message}{Environment.NewLine}");
            }
        }
        catch (Exception)
        {
            // Logging must never take the app down.
        }
    }

    private static void Rotate()
    {
        var legacy = FilePath + ".old"; // the single backup earlier versions kept
        if (File.Exists(legacy)) File.Delete(legacy);
        for (var i = KeptFiles; i >= 1; i--)
        {
            var from = i == 1 ? FilePath : $"{FilePath}.{i - 1}";
            if (File.Exists(from)) File.Move(from, $"{FilePath}.{i}", overwrite: true);
        }
    }
}
