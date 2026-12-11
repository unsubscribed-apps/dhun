using System.Net;
using System.Text.Json;

namespace VoxType.Bench.V2;

/// <summary>One row from the datasets-server: its index in the split and its fields.</summary>
internal sealed record HfRow(int Index, JsonElement Fields)
{
    public string? Text(string name) =>
        Fields.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public long? Number(string name) =>
        Fields.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : null;

    /// <summary>The signed URL of the row's audio (it expires after a while, so download soon after fetching).</summary>
    public string? AudioUrl(string column = "audio")
    {
        if (!Fields.TryGetProperty(column, out var audio)) return null;
        if (audio.ValueKind == JsonValueKind.Array && audio.GetArrayLength() > 0) audio = audio[0];
        return audio.ValueKind == JsonValueKind.Object && audio.TryGetProperty("src", out var src) ? src.GetString() : null;
    }

    /// <summary>The dataset revision in the asset URL (".../cached-assets/{dataset}/--/{revision}/--/..."), if there is one.</summary>
    public string? Revision()
    {
        var url = AudioUrl();
        if (url is null) return null;
        var parts = new Uri(url).AbsolutePath.Split("/--/");
        return parts.Length >= 3 ? parts[1] : null;
    }
}

/// <summary>
/// The Hugging Face datasets-server (https://huggingface.co/docs/dataset-viewer): rows of public datasets over plain HTTPS,
/// no login and no dataset download. Only the rows the bench uses are fetched.
/// </summary>
internal sealed class DatasetsServer(HttpClient http, Action<string> log)
{
    private const string Base = "https://datasets-server.huggingface.co";

    public async Task<(IReadOnlyList<HfRow> Rows, int Total)> RowsAsync(string dataset, string config, string split, int offset, int length, CancellationToken ct)
    {
        var url = $"{Base}/rows?dataset={Uri.EscapeDataString(dataset)}&config={Uri.EscapeDataString(config)}&split={Uri.EscapeDataString(split)}&offset={offset}&length={length}";
        for (var attempt = 1; ; attempt++)
        {
            using var response = await http.GetAsync(url, ct);
            if (response.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var root = document.RootElement;
                var rows = root.GetProperty("rows").EnumerateArray()
                    .Select(row => new HfRow(row.GetProperty("row_idx").GetInt32(), row.GetProperty("row").Clone()))
                    .ToList();
                var total = root.TryGetProperty("num_rows_total", out var count) ? count.GetInt32() : rows.Count;
                return (rows, total);
            }
            if (attempt >= 8 || response.StatusCode is not (HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError))
                throw new HttpRequestException($"datasets-server: HTTP {(int)response.StatusCode} for {dataset} {split} offset {offset}");
            var wait = TimeSpan.FromSeconds(Math.Min(90, 5 * Math.Pow(2, attempt - 1)));
            log($"  datasets-server HTTP {(int)response.StatusCode}; retrying in {wait.TotalSeconds:F0} s");
            await Task.Delay(wait, ct);
        }
    }

    /// <summary>Saves a row's audio to <paramref name="path"/> (data only: it is decoded, never run).</summary>
    public async Task DownloadAsync(string url, string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        for (var attempt = 1; ; attempt++)
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode)
            {
                var temp = path + ".partial";
                await using (var file = File.Create(temp))
                    await response.Content.CopyToAsync(file, ct);
                File.Move(temp, path, overwrite: true);
                return;
            }
            if (attempt >= 5 || response.StatusCode is not (HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError))
                throw new HttpRequestException($"audio download: HTTP {(int)response.StatusCode}");
            await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
        }
    }
}
