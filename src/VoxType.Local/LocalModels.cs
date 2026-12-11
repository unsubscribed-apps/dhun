using System.Security.Cryptography;
using VoxType.Core;

namespace VoxType.Local;

/// <summary>One file of a model, as published: where it comes from, its SHA-256 and its size.</summary>
public sealed record ModelFile(string Name, string Url, string Sha256, long Bytes);

/// <summary>A model Private mode downloads on first use, into its own folder.</summary>
public sealed record LocalModel(string Folder, string Credit, string License, IReadOnlyList<ModelFile> Files)
{
    public long Bytes => Files.Sum(f => f.Bytes);
}

/// <summary>
/// What Private mode runs and where it keeps it. The files come straight from Hugging Face, each checked against the
/// SHA-256 the Hub publishes (the Parakeet files match the official sherpa-onnx release archive, checked 2026-10-20), into
/// %LOCALAPPDATA%\Dhun\models, shared by every profile since they never change. Nothing in them is executed.
/// </summary>
public static class LocalModels
{
    private const string ParakeetHub = "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8/resolve/1ab9323565ddb038682214b292f588070a538ce2/";
    private const string WriterHub = "https://huggingface.co/superwhisper/s1-mini-GGUF/resolve/34add00a48a2e5d24e5a4ee5405a99620a3a240c/";

    /// <summary>NVIDIA Parakeet TDT 0.6B v2, English, int8: hears better than Gemini Live on every Dhun Bench set.</summary>
    public static readonly LocalModel Parakeet = new(
        "parakeet-tdt-0.6b-v2-int8", "Speech recognition: NVIDIA Parakeet TDT 0.6B v2", "CC-BY-4.0",
        [
            new("encoder.int8.onnx", ParakeetHub + "encoder.int8.onnx", "a32b12d17bbbc309d0686fbbcc2987b5e9b8333a7da83fa6b089f0a2acd651ab", 652_184_296),
            new("decoder.int8.onnx", ParakeetHub + "decoder.int8.onnx", "b6bb64963457237b900e496ee9994b59294526439fbcc1fecf705b31a15c6b4e", 7_257_753),
            new("joiner.int8.onnx", ParakeetHub + "joiner.int8.onnx", "7946164367946e7f9f29a122407c3252b680dbae9a51343eb2488d057c3c43d2", 1_739_080),
            new("tokens.txt", ParakeetHub + "tokens.txt", "ec182b70dd42113aff6c5372c75cac58c952443eb22322f57bbd7f53977d497d", 9_384),
        ]);

    /// <summary>
    /// "S1-mini" by "Superwhisper", Q4_K_M: writes. Its license (Apache-2.0 with an additional term) requires that name
    /// wherever it is used; its LICENSE and NOTICE come down with it.
    /// </summary>
    public static readonly LocalModel Writer = new(
        "s1-mini", "Writing: \"S1-mini\" by \"Superwhisper\"", "Apache-2.0 + naming term",
        [
            new("s1-mini-q4_k_m.gguf", WriterHub + "s1-mini-q4_k_m.gguf", "3b41ebe2502cbd03e811d5d16b022f5ab551eda58d62597d152f89535003c634", 484_219_808),
            new("LICENSE", WriterHub + "LICENSE", "f715982df6ce767ae64864d74b95644e5d658aab54717dbceeb252eb3cbcb421", 12_033),
            new("NOTICE", WriterHub + "NOTICE", "6eb1e98a0d0046dd1b71da19d3b64ebccc12622e7d62e5efcad10298b4d66292", 507),
        ]);

    public static IReadOnlyList<LocalModel> All { get; } = [Parakeet, Writer];

    public static string Root { get; set; } =
        Path.Combine(Product.LocalRoot, Product.Name, "models");

    public static string PathOf(LocalModel model, string file) => Path.Combine(Root, model.Folder, file);

    /// <summary>Every file in place at its published size (the hash was checked when it came down).</summary>
    public static bool Installed => All.All(model => model.Files.All(file => new FileInfo(PathOf(model, file.Name)) is { Exists: true } info && info.Length == file.Bytes));

    /// <summary>Bytes still to download.</summary>
    public static long Missing => All.Sum(model => model.Files.Where(file => new FileInfo(PathOf(model, file.Name)) is not { Exists: true } info || info.Length != file.Bytes).Sum(f => f.Bytes));

    public static long TotalBytes => All.Sum(model => model.Bytes);

    /// <summary>
    /// Download whatever is missing, resuming a partial file, then check its SHA-256 before it takes its place. Reports
    /// bytes done of the total.
    /// </summary>
    public static async Task InstallAsync(IProgress<(long Done, long Total)>? progress, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"{Product.Name}/{typeof(LocalModels).Assembly.GetName().Version}");
        var total = TotalBytes;
        long done = TotalBytes - Missing;
        progress?.Report((done, total));
        foreach (var model in All)
        foreach (var file in model.Files)
        {
            var target = PathOf(model, file.Name);
            if (new FileInfo(target) is { Exists: true } existing && existing.Length == file.Bytes) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var partial = target + ".partial";
            var have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
            if (have > file.Bytes) have = 0;

            using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
            if (have > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            if (have > 0 && response.StatusCode != System.Net.HttpStatusCode.PartialContent) have = 0; // the server sent it all again

            await using (var output = new FileStream(partial, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            {
                var buffer = new byte[1 << 16];
                var written = have;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    written += read;
                    progress?.Report((done + written, total));
                }
            }

            if (new FileInfo(partial).Length != file.Bytes)
                throw new InvalidDataException($"{file.Name} came down at the wrong size; try again.");
            if (file.Sha256.Length > 0)
            {
                await using var check = File.OpenRead(partial);
                var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(check, cancellationToken));
                if (actual != file.Sha256)
                {
                    File.Delete(partial);
                    throw new InvalidDataException($"{file.Name} failed its checksum and was deleted; try again.");
                }
            }
            File.Move(partial, target, overwrite: true);
            done += file.Bytes;
            progress?.Report((done, total));
        }
    }

    /// <summary>Delete the models (Settings > Remove), freeing the disk space.</summary>
    public static void Remove()
    {
        foreach (var model in All)
        {
            var folder = Path.Combine(Root, model.Folder);
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }
}
