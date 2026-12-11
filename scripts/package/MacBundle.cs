// Wraps a macOS publish of src/VoxType.Mac into Dhun.app and archives it, on any OS:
//   dotnet run scripts/package/MacBundle.cs -- <publish folder> <version> <icns> <out.tar.gz>
//
// A .tar.gz, not a .zip: a zip made on Windows loses the executable bit, and macOS won't start an app whose main binary
// isn't executable. Archive Utility opens .tar.gz with a double-click. Mach-O files get 0755, everything else 0644.
using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security;

if (args.Length != 4)
{
    Console.Error.WriteLine("usage: MacBundle.cs <publish folder> <version> <icns> <out.tar.gz>");
    return 2;
}
var (publish, version, icon, output) = (args[0], args[1], args[2], args[3]);
const string BundleId = "io.dhun.dictation"; // MacSystem.BundleId
const string MinimumMacOs = "14.0"; // the oldest macOS .NET 10 supports

var plist = $"""
    <?xml version="1.0" encoding="UTF-8"?>
    <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
    <plist version="1.0">
    <dict>
        <key>CFBundleName</key>
        <string>Dhun</string>
        <key>CFBundleDisplayName</key>
        <string>Dhun</string>
        <key>CFBundleIdentifier</key>
        <string>{BundleId}</string>
        <key>CFBundleVersion</key>
        <string>{SecurityElement.Escape(version)}</string>
        <key>CFBundleShortVersionString</key>
        <string>{SecurityElement.Escape(version)}</string>
        <key>CFBundleExecutable</key>
        <string>Dhun</string>
        <key>CFBundlePackageType</key>
        <string>APPL</string>
        <key>CFBundleIconFile</key>
        <string>Dhun</string>
        <key>LSMinimumSystemVersion</key>
        <string>{MinimumMacOs}</string>
        <key>LSApplicationCategoryType</key>
        <string>public.app-category.productivity</string>
        <!-- A menu bar app: no Dock icon, no app menu. -->
        <key>LSUIElement</key>
        <true/>
        <key>NSHighResolutionCapable</key>
        <true/>
        <key>NSHumanReadableCopyright</key>
        <string>Copyright © 2026 Rabin Singh</string>
        <key>NSMicrophoneUsageDescription</key>
        <string>Dhun listens only while you hold the dictation key, and turns what you say into text.</string>
    </dict>
    </plist>
    """;

const string Instructions = """
    Installing Dhun on a Mac
    ========================

    1. Drag Dhun.app into Applications (or double-click the archive again if you only see this file).

    2. Dhun isn't from the App Store, so macOS stops it the first time. Open Terminal and run:

           xattr -dr com.apple.quarantine /Applications/Dhun.app

       then open Dhun from Applications. (This only removes the "downloaded from the internet" mark from Dhun.)

    3. Dhun sits in the menu bar (the bird). Settings opens on first run:
       - Accessibility: click Open Settings and switch Dhun on. It's how Dhun sees the dictation key and pastes.
       - Pick Private (runs on your Mac, free, a one-time 1.1 GB download) or paste a Gemini API key for Live/Economy.

    4. Hold Right Option, talk, let go. The text lands where your cursor is. The first time, macOS asks for the
       microphone: click Allow.

    Shift + Right Option pastes your last dictation again. Esc cancels. Logs: Settings > Show logs.
    Uninstall: quit Dhun from the menu bar, delete /Applications/Dhun.app and ~/Library/Application Support/Dhun.
    """;

var now = DateTimeOffset.UtcNow;
const UnixFileMode Executable = (UnixFileMode)0b111_101_101; // 0755
const UnixFileMode Plain = (UnixFileMode)0b110_100_100; // 0644
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
await using (var file = File.Create(output))
await using (var gzip = new GZipStream(file, CompressionLevel.SmallestSize))
await using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
{
    void Directory(string name) => tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, name) { Mode = Executable, ModificationTime = now });

    void Bytes(string name, byte[] data, UnixFileMode mode) =>
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { Mode = mode, ModificationTime = now, DataStream = new MemoryStream(data) });

    Bytes("How to install Dhun.txt", System.Text.Encoding.UTF8.GetBytes(Instructions.ReplaceLineEndings("\n")), Plain);
    Directory("Dhun.app/");
    Directory("Dhun.app/Contents/");
    Bytes("Dhun.app/Contents/Info.plist", System.Text.Encoding.UTF8.GetBytes(plist.ReplaceLineEndings("\n")), Plain);
    Bytes("Dhun.app/Contents/PkgInfo", "APPL????"u8.ToArray(), Plain);
    Directory("Dhun.app/Contents/Resources/");
    Bytes("Dhun.app/Contents/Resources/Dhun.icns", File.ReadAllBytes(icon), Plain);
    Directory("Dhun.app/Contents/MacOS/");

    var macho = 0;
    var written = new HashSet<string>();
    foreach (var path in System.IO.Directory.EnumerateFiles(publish, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
    {
        if (path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
        var relative = Path.GetRelativePath(publish, path).Replace('\\', '/');
        // Parent folders first (runtimes/osx-arm64/native/), each once.
        var parts = relative.Split('/');
        for (var depth = 1; depth < parts.Length; depth++)
        {
            var folder = "Dhun.app/Contents/MacOS/" + string.Join('/', parts[..depth]) + "/";
            if (written.Add(folder)) Directory(folder);
        }
        var data = File.ReadAllBytes(path);
        var isMachO = data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data) is 0xFEEDFACF or 0xBEBAFECA;
        if (isMachO) macho++;
        Bytes("Dhun.app/Contents/MacOS/" + relative, data, isMachO ? Executable : Plain);
    }
    Console.WriteLine($"Dhun.app {version}: {macho} Mach-O files marked executable");
}
Console.WriteLine($"wrote {output} ({new FileInfo(output).Length / 1e6:F1} MB)");
return 0;
