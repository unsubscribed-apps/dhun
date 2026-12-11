// Checks Mach-O code signatures without a Mac: dotnet run scripts/package/MachO.cs -- <file or folder>...
//
// Apple Silicon refuses to run a binary or load a library whose code signature is missing or doesn't match its bytes,
// and Dhun's Mac build is made on Windows, where Apple's codesign doesn't exist. This reads each Mach-O's
// LC_CODE_SIGNATURE, finds the CodeDirectory, and recomputes every page hash, which is what the kernel checks (an
// ad-hoc signature is exactly that). Exit code 1 when any arm64 binary is unsigned or doesn't match.
using System.Buffers.Binary;
using System.Security.Cryptography;

var files = args.SelectMany(path => Directory.Exists(path) ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories) : [path]);
var failures = 0;
var checkedCount = 0;
foreach (var file in files.OrderBy(f => f, StringComparer.Ordinal))
{
    var bytes = File.ReadAllBytes(file);
    if (bytes.Length < 32) continue;
    // A universal binary (big-endian fat header) holds one Mach-O per architecture; each is checked on its own.
    var slices = BinaryPrimitives.ReadUInt32BigEndian(bytes) == 0xCAFEBABE
        ? Enumerable.Range(0, (int)BigEndian(bytes, 4)).Select(i => bytes.AsSpan((int)BigEndian(bytes, 8 + i * 20 + 8), (int)BigEndian(bytes, 8 + i * 20 + 12)).ToArray()).ToList()
        : [bytes];
    foreach (var slice in slices)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(slice) != 0xFEEDFACF) continue; // 64-bit little-endian Mach-O only
        checkedCount++;
        var cpu = BinaryPrimitives.ReadUInt32LittleEndian(slice.AsSpan(4));
        var arch = cpu == 0x0100000C ? "arm64" : cpu == 0x01000007 ? "x86_64" : $"cpu {cpu:X}";
        var verdict = Verify(slice);
        var bad = verdict != "ok" && arch == "arm64"; // Intel Macs run unsigned code; Apple Silicon never does
        if (bad) failures++;
        Console.WriteLine($"{(bad ? "FAIL" : verdict == "ok" ? "ok  " : "warn")} {arch,-6} {verdict,-36} {(slices.Count > 1 ? "(universal) " : "")}{Path.GetRelativePath(Environment.CurrentDirectory, file)}");
    }
}
Console.WriteLine($"{checkedCount} Mach-O slices, {failures} that Apple Silicon would refuse");
return failures == 0 && checkedCount > 0 ? 0 : 1;

static string Verify(byte[] file)
{
    var commands = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(16));
    var at = 32;
    for (var i = 0; i < commands; i++)
    {
        var command = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(at));
        var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(at + 4));
        if (command == 0x1D) // LC_CODE_SIGNATURE
        {
            var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(at + 8));
            return CheckSignature(file, offset);
        }
        at += size;
    }
    return "unsigned";
}

// The signature is a big-endian SuperBlob; its CodeDirectory holds one hash per page of the file up to codeLimit.
static string CheckSignature(byte[] file, int superBlob)
{
    if (BigEndian(file, superBlob) != 0xFADE0CC0) return "bad signature blob";
    var count = BigEndian(file, superBlob + 8);
    for (var i = 0; i < count; i++)
    {
        var type = BigEndian(file, superBlob + 12 + i * 8);
        var offset = (int)BigEndian(file, superBlob + 16 + i * 8);
        if (type != 0) continue; // CSSLOT_CODEDIRECTORY
        var cd = superBlob + offset;
        if (BigEndian(file, cd) != 0xFADE0C02) return "bad code directory";
        var hashOffset = (int)BigEndian(file, cd + 16);
        var codeSlots = (int)BigEndian(file, cd + 28);
        var codeLimit = (long)BigEndian(file, cd + 32);
        var hashSize = file[cd + 36];
        var hashType = file[cd + 37];
        var pageSize = 1 << file[cd + 39];
        var version = BigEndian(file, cd + 8);
        if (version >= 0x20300 && BigEndian(file, cd + 56) is var high && high != 0) codeLimit = (long)BinaryPrimitives.ReadUInt64BigEndian(file.AsSpan(cd + 56));
        Func<ReadOnlySpan<byte>, byte[]>? hash = (hashType, hashSize) switch
        {
            (1, 20) => data => SHA1.HashData(data),
            (2, 32) => data => SHA256.HashData(data),
            _ => null,
        };
        if (hash is null) return $"hash type {hashType} not checked";
        for (var page = 0; page < codeSlots; page++)
        {
            var start = (long)page * pageSize;
            var length = (int)Math.Min(pageSize, codeLimit - start);
            var actual = hash(file.AsSpan((int)start, length));
            if (!actual.AsSpan().SequenceEqual(file.AsSpan(cd + hashOffset + page * hashSize, hashSize))) return $"page {page} doesn't match its hash";
        }
        var flags = BigEndian(file, cd + 12);
        return (flags & 0x2) != 0 ? "ok" : "ok"; // ad-hoc (0x2) or real identity: either runs once quarantine is cleared
    }
    return "no code directory";
}

static uint BigEndian(byte[] file, int at) => BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(at));
