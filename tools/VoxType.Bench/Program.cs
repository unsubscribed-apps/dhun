using System.Text;
using VoxType.Core.Bench;
using VoxType.Core.Settings;
using VoxType.Core.Transcription;

// Dhun Bench: every sentence in Bench.Cases through every engine, scored for accuracy, wait and cost.
// Run it before and after a change to a model, a prompt or the cleanup, and compare.
//
//   dotnet run --project tools/VoxType.Bench                 # samples/bench (synthetic voice)
//   dotnet run --project tools/VoxType.Bench -- <folder>     # e.g. %LOCALAPPDATA%\Dhun\bench, your own voice from Voice check
//   dotnet run --project tools/VoxType.Bench -- --list       # id and spoken text, for scripts/make-bench.ps1
//   dotnet run --project tools/VoxType.Bench -- v2 ...       # Dhun Bench v2: bigger datasets, more engines (docs/bench.md)

Console.OutputEncoding = Encoding.UTF8;

if (args.Length > 0 && args[0] == "v2") return await VoxType.Bench.V2.BenchV2.MainAsync(args[1..]);

if (args.Contains("--list"))
{
    foreach (var @case in Bench.Cases) Console.WriteLine($"{@case.Id}\t{@case.Spoken}");
    return 0;
}

var folder = args.FirstOrDefault(arg => !arg.StartsWith("--", StringComparison.Ordinal)) ?? Path.Combine("samples", "bench");
var cases = Bench.Cases.Where(@case => File.Exists(Path.Combine(folder, @case.Id + ".wav"))).ToList();
if (cases.Count == 0)
{
    Console.Error.WriteLine($"No recordings in {folder}. Make them with: powershell -File scripts/make-bench.ps1");
    return 2;
}

var apiKey = SettingsStore.ResolveApiKey(new SettingsStore().Load());
if (apiKey is null)
{
    Console.Error.WriteLine("No Gemini API key. Set GEMINI_API_KEY or save one in Dhun settings.");
    return 2;
}

var options = new TranscriptionOptions { ApiKey = apiKey, Cleanup = CleanupMode.Smart };
var results = new List<BenchResult>();
foreach (var @case in cases)
{
    var pcm = Pcm(File.ReadAllBytes(Path.Combine(folder, @case.Id + ".wav")));
    var both = await Task.WhenAll(SpeechEngines.All.Select(engine => Bench.RunAsync(@case, pcm, engine, options)));
    results.AddRange(both);
    foreach (var result in both)
    {
        var verdict = result.Error ?? (result.Wer == 0 ? "exact" : $"{result.Wer:P0} words off");
        Console.WriteLine($"{@case.Id,-14} {result.Engine,-8} {result.Latency.TotalMilliseconds,6:F0} ms  {verdict}");
        if (result.Error is null && result.Wer > 0)
        {
            Console.WriteLine($"{"",-14} want: {@case.Expected}");
            Console.WriteLine($"{"",-14} got:  {result.Text.ReplaceLineEndings(" ")}");
        }
    }
}

Console.WriteLine();
Console.WriteLine($"{"Engine",-8} {"Accuracy",9} {"Median wait",12} {"Per hour",9}");
foreach (var engine in SpeechEngines.All)
{
    var summary = Bench.Summarize(engine.Name, results.Where(result => result.Engine == engine.Name).ToList());
    Console.WriteLine($"{summary.Engine,-8} {summary.Accuracy,9:P0} {summary.MedianWait.TotalSeconds,10:F2} s {summary.CostPerHour,8:C2}" +
                      (summary.Failures > 0 ? $"  ({summary.Failures} failed)" : ""));
}
return 0;

// The samples of a 16 kHz mono WAV: everything in its "data" chunk.
static byte[] Pcm(byte[] wav)
{
    for (var i = 12; i + 8 <= wav.Length; i++)
    {
        if (wav[i] != 'd' || wav[i + 1] != 'a' || wav[i + 2] != 't' || wav[i + 3] != 'a') continue;
        var length = Math.Min(BitConverter.ToInt32(wav, i + 4), wav.Length - (i + 8));
        return wav.AsSpan(i + 8, length).ToArray();
    }
    return [];
}
