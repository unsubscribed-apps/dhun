using System.Runtime.InteropServices;
using PortAudioSharp;
using SharpHook.Providers;
using VoxType.Core.Audio;
using VoxType.Core.Transcription;
using VoxType.Local;
using VoxType.Mac.Platform;

namespace VoxType.Mac;

/// <summary>
/// Dhun --self-test [speech.wav]: every macOS call Dhun makes, run once on a real Mac without the UI, for CI and for a
/// first install; with a recording and Private mode downloaded, a whole Private dictation too. Prints one line per check
/// and exits 1 if any failed. It puts the user's clipboard back and leaves no Keychain item.
/// </summary>
internal static class SelfTest
{
    public static int Run(string? speech)
    {
        var failed = 0;
        void Check(string name, Func<string> test)
        {
            try
            {
                Console.WriteLine($"ok    {name}: {test()}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Console.WriteLine($"Dhun {App.Version} self-test on {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})");

        Check("pasteboard", () =>
        {
            var saved = Pasteboard.Save();
            var before = Pasteboard.ChangeCount;
            const string text = "Dhun self-test: ü, “quotes”, 日本";
            var ours = Pasteboard.WriteText(text);
            var read = Pasteboard.ReadText();
            Pasteboard.Restore(saved);
            if (ours <= before) throw new InvalidOperationException($"change count didn't move ({before} → {ours})");
            if (read != text) throw new InvalidOperationException($"read back \"{read}\"");
            return $"wrote and read {text.Length} characters, put {saved.Items.Count} item(s) back";
        });

        Check("front app", () => FrontApp.Current() is { } app ? $"{app.Name} (pid {app.Pid})" : "none in front");

        Check("modifier keys", () => $"held: {Quartz.ModifiersHeld}");

        Check("accessibility", () => $"allowed: {Quartz.AXIsProcessTrusted()} (needed for the key and the paste, not for this test)");

        Check("keyboard hook library", () => $"libuiohook loaded, accessibility per it: {UioHookProvider.Instance.IsAxApiEnabled(false)}");

        Check("keychain", () =>
        {
            var vault = new Keychain("self-test");
            var reference = vault.Save("self-test-secret");
            var fresh = new Keychain("self-test").Read(reference); // a new instance: no cache, a real Keychain read
            vault.Delete();
            if (fresh != "self-test-secret") throw new InvalidOperationException($"read back {(fresh is null ? "nothing" : "something else")}");
            return $"saved, read and deleted ({reference})";
        });

        Check("microphone library", () =>
        {
            PortAudio.LoadNativeLibrary();
            PortAudio.Initialize();
            try
            {
                var input = PortAudio.DefaultInputDevice;
                var info = input == PortAudio.NoDevice ? (DeviceInfo?)null : PortAudio.GetDeviceInfo(input);
                return $"PortAudio {PortAudio.VersionInfo.versionText}, {PortAudio.DeviceCount} device(s), " +
                       (info is { } device ? $"default input \"{device.name}\" at {device.defaultSampleRate} Hz" : "no input device");
            }
            finally
            {
                PortAudio.Terminate();
            }
        });

        Check("resampler", () =>
        {
            var tone = Enumerable.Range(0, 48_000).Select(i => (float)(0.5 * Math.Sin(2 * Math.PI * 440 * i / 48_000))).ToArray();
            var pcm = new Resampler(48_000).Process(tone);
            return $"1 s at 48 kHz became {pcm.Length / 2} samples at 16 kHz";
        });

        Check("speech recognizer library", () =>
        {
            // Asks the native library, so it has to load.
            return $"sherpa-onnx {SherpaOnnx.VersionInfo.Version}, ONNX Runtime {SherpaOnnx.VersionInfo.OnnxruntimeVersion}";
        });

        Check("writer library", () =>
        {
            LLama.Native.NativeApi.llama_empty_call();
            return "llama.cpp loaded";
        });

        Check("private mode models", () => LocalModels.Installed ? "installed" : $"not downloaded ({LocalModels.TotalBytes / 1e9:0.0} GB on first use)");

        // With a recording and the models: a whole Private dictation, Parakeet hearing and S1-mini writing, as the app runs it.
        if (speech is not null && LocalModels.Installed)
            Check("private mode dictation", () =>
            {
                LocalSpeech.Register();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                LocalEngine.Shared.WarmUpAsync().GetAwaiter().GetResult();
                var loaded = clock.Elapsed;
                var pcm = Pcm16k(speech);
                var session = TranscriptionSessions.Start(new TranscriptionOptions { ApiKey = "", Model = SpeechEngines.Private.Model });
                for (var offset = 0; offset < pcm.Length; offset += 3_200) session.AddAudio(pcm.AsSpan(offset, Math.Min(3_200, pcm.Length - offset)));
                clock.Restart();
                var result = session.FinishAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
                session.DisposeAsync().AsTask().GetAwaiter().GetResult();
                if (string.IsNullOrWhiteSpace(result.Text)) throw new InvalidOperationException("no words");
                // The words are the test recording's, not the user's: printing them is fine.
                return $"models loaded in {loaded.TotalSeconds:F1} s, {result.AudioDuration.TotalSeconds:F1} s of audio written in " +
                       $"{clock.Elapsed.TotalMilliseconds:F0} ms: \"{result.Text}\"";
            });

        Console.WriteLine(failed == 0 ? "all checks passed" : $"{failed} check(s) failed");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>Dhun --install-private: Private mode's models without the UI (for CI), with the app's own checks.</summary>
    public static int InstallPrivate()
    {
        if (LocalModels.Installed)
        {
            Console.WriteLine("Private mode is already installed.");
            return 0;
        }
        var reported = -1L;
        var progress = new Progress<(long Done, long Total)>(p =>
        {
            var percent = p.Total == 0 ? 0 : p.Done * 100 / p.Total;
            if (percent / 10 == reported) return;
            reported = percent / 10;
            Console.WriteLine($"{percent}% of {p.Total / 1e9:0.0} GB");
        });
        try
        {
            LocalModels.InstallAsync(progress, CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine("Private mode installed, every file checked against its SHA-256.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAIL  {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    // A 16-bit PCM WAV of any rate and channel count, as 16 kHz mono.
    private static byte[] Pcm16k(string wav)
    {
        var bytes = File.ReadAllBytes(wav);
        int channels = 1, rate = 16_000, at = 12;
        while (at + 8 <= bytes.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(bytes, at, 4);
            var size = BitConverter.ToInt32(bytes, at + 4);
            if (id == "fmt ")
            {
                channels = BitConverter.ToInt16(bytes, at + 10);
                rate = BitConverter.ToInt32(bytes, at + 12);
                if (BitConverter.ToInt16(bytes, at + 22) != 16) throw new InvalidDataException("only 16-bit WAV files");
            }
            else if (id == "data")
            {
                var frames = Math.Min(size, bytes.Length - at - 8) / 2 / channels;
                var mono = new float[frames];
                for (var i = 0; i < frames; i++)
                {
                    float sum = 0;
                    for (var c = 0; c < channels; c++) sum += BitConverter.ToInt16(bytes, at + 8 + (i * channels + c) * 2) / 32768f;
                    mono[i] = sum / channels;
                }
                return new Resampler(rate).Process(mono);
            }
            at += 8 + size + (size & 1);
        }
        throw new InvalidDataException("no audio in the WAV file");
    }
}
