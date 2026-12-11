<p align="center">
  <img src="docs/assets/dhun-icon.png" width="112" alt="Dhun">
</p>

<h1 align="center">Dhun</h1>

<p align="center">
  Hold a key, talk, let go. Your words land in whatever app you're typing in.<br>
  Free and open source. Private mode runs entirely on your computer.
</p>

<p align="center">
  <a href="https://github.com/rabinsingh123/dhun/releases/latest/download/Dhun-Windows-Setup.exe"><b>Download for Windows</b></a>
  &nbsp;·&nbsp;
  <a href="docs/install.md#mac-beta">Mac (beta)</a>
  &nbsp;·&nbsp;
  <a href="docs/install.md">Install guide</a>
</p>

Dhun is Nepali for melody.

## What you get

- **No word limit and no subscription.** Private mode is free and runs on your own computer, so nothing meters what you say.
- **Nothing leaves your computer in Private mode.** No account, no key, and it works with your wifi off.
- **Clean text when you let go.** Fillers dropped, and "Tuesday, no, Wednesday" comes out as Wednesday.
- **Works in any app.** Email, chat, documents, AI chats, terminals. Dhun never presses Enter, and terminals get a single line so nothing runs by accident.
- **Never loses a dictation.** If a paste doesn't land, the text stays on your clipboard and Dhun tells you. The tray menu can copy your last dictation any time.
- **Spoken edits.** Right after a paste, say "scratch that" or "change Tuesday to Wednesday".
- **Learns your words.** Names on screen near the cursor help it spell, and a word you fix by hand is remembered.

With your own Gemini API key you also get text word by word while you talk (Live), a clear prompt when you dictate into ChatGPT, Claude or Cursor, and rewrites like "make it shorter". Spelling from the screen, spoken edits and learning are Windows only for now.

## Three ways to hear you

| | Private | Live | Economy |
|---|---|---|---|
| Runs on | Your computer | Google's Gemini | Google's Gemini |
| You need | A one-time 1.1 GB download | Your Gemini API key | Your Gemini API key |
| Cost | Free | About $0.55 per hour of talking | About $0.08 to $0.13 per hour |
| Words while you talk | At each pause | Word by word | No, about a second after you let go |

Prices are Google's paid tier, billed to your key ([details](docs/cost.md)). Google's free tier costs nothing, but Google may use free-tier audio to improve its products, so use Private for anything sensitive.

## How well it hears

Every engine is measured on Dhun Bench: 595 clips, from dictation scripts read by three Windows voices to accented conversation from 23 accent groups, audiobooks, noisy rooms and silence. On the dictation set, Private mode's word error rate was 2.1%, against 2.2% for Google's Gemini Live, and it typed nothing on 17 recordings of silence and noise. Method, every number and the caveats: [docs/bench.md](docs/bench.md).

## Install

**Windows 10 or 11:**

1. Download and run [`Dhun-Windows-Setup.exe`](https://github.com/rabinsingh123/dhun/releases/latest/download/Dhun-Windows-Setup.exe).
2. If Windows says "Windows protected your PC", click **More info**, then **Run anyway**. Dhun isn't code-signed yet.
3. In Settings, click **Use Private mode**. It downloads once (1.1 GB) while you keep working.
4. Hold **Right Ctrl**, talk, and let go. Prefer Caps Lock or Right Alt? Pick it in Settings.

**Mac (beta, Apple Silicon):** see the [install guide](docs/install.md#mac-beta).

The [install guide](docs/install.md) also covers the portable version, uninstalling and troubleshooting.

## What leaves your computer

- **Private:** nothing. Audio and text stay on your computer.
- **Live and Economy:** your audio goes to Google's Gemini API under your key, only while you dictate. On Windows, names visible near your cursor are sent as spelling hints: never the text around them, nothing with a digit, and nothing from password fields, private browser windows or password managers.
- **Dhun has no server.** Settings, your dictionary and daily usage counts (numbers, never words) stay on your computer. History is off until you turn it on, and then it's encrypted.

## Build from source

You need Windows 10 or 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet build
dotnet test
dotnet run --project src/VoxType.App
```

The code uses the codename VoxType for its projects and namespaces.

| Path | What it holds |
|---|---|
| `src/VoxType.Core` | Platform-free logic: Gemini clients, transcript assembly, hotkey gestures, settings, the speech gate |
| `src/VoxType.Local` | Private mode: speech recognition and writing on the computer |
| `src/VoxType.App` | The Windows app: tray, overlay, keyboard hook, microphone, paste |
| `src/VoxType.Mac` | The Mac app (beta): menu bar, pill, key watcher, microphone, paste |
| `tests/VoxType.Core.Tests` | Unit tests |
| `tools/VoxType.Bench` | Dhun Bench: every engine on the same recordings, scored for accuracy, wait and cost |
| `tools/VoxType.Probe` | Streams a WAV file to Gemini and prints what comes back |
| `tools/VoxType.TestPad` | The window the end-to-end test dictates into |
| `scripts/` | Release packaging, the end-to-end test, sample audio |
| `docs/` | How it works, install guide, bench, costs, Gemini notes, design system |

How the pieces fit together, and why: [docs/architecture.md](docs/architecture.md). Release builds: `powershell -File scripts/package/build.ps1`.

## What's next

Ideas being worked on, in no fixed order:

- Updates from inside the app
- Code signing, so Windows and macOS stop warning on install
- The Windows extras on Mac: spelling from the screen, spoken edits, learning and history
- Key presets for laptops without a Right Ctrl
- Snippets, and edits on any selected text
- Dictations longer than 10 minutes on Live

## Contributing

Issues and pull requests are welcome. Run `dotnet test` before sending a change. If it touches a model, a prompt, the cleanup or the speech gate, run Dhun Bench too ([docs/bench.md](docs/bench.md)) and include the numbers. Please report security problems privately: see [SECURITY.md](SECURITY.md).

## Credits

Designed and engineered by Rabin Singh.

Private mode runs NVIDIA Parakeet TDT 0.6B v2 to hear and "S1-mini" by "Superwhisper" to write, through sherpa-onnx and llama.cpp. Every component and its license: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## License

Dhun is open source under the [GNU General Public License v3.0](LICENSE). The Dhun name and the bird mark aren't covered by the license.
