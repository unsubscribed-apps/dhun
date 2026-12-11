# What the Gemini engines cost

Private mode is free: it runs on your computer. Live and Economy run on Google's Gemini with your own API key, and Google bills that key.

Prices from Google's pricing page, checked 2026-10-13: https://ai.google.dev/gemini-api/docs/pricing. Paid tier, standard (not batch). Audio is billed at 25 tokens per second. The engine catalog with these prices is `src/VoxType.Core/Transcription/SpeechEngines.cs`; the Home page in Settings shows an estimate from it after every dictation.

## What gets billed

Audio for every second the dictation key is held, silence included, plus the text Gemini writes. Prompted models (Economy) also pay for their instructions on every dictation: about 375 tokens, which costs more than the audio in a dictation under 15 seconds. Dhun never uploads a clip with no sound in it (digital silence, a muted mic), so those cost nothing on Economy.

## The engines (measured 2026-10-13 with `tools/VoxType.Probe`)

| Engine | Model | In / out per 1M tokens | Per hour of talking | Text ready after release | Live words |
|---|---|---|---|---|---|
| Live | `gemini-3.5-transcribe-live` | $3.50 / $21.00 | about $0.55 (Google's figure) | 0.37 to 0.39 s | Yes |
| Economy | `gemini-3.5-flash-lite` | $0.30 / $2.50 | about $0.08 to $0.13 (measured; short dictations cost the most) | 0.5 to 0.8 s; near zero after a pause (2026-10-14) | No |

The prompt style for AI assistants adds a text-only pass on either engine: about 300 tokens in and 60 out, roughly $0.0002 a dictation. Spoken edits like "make it shorter" cost the same. Spelling hints add a few dozen input tokens.

Economy measurements, 9 to 13 s clips: 580 to 704 input tokens and 23 to 40 output tokens per dictation, $0.00023 to $0.00030 each, which is $0.0014 to $0.0016 per minute of audio. Live is $0.0092 per minute, so Economy is about 6 times cheaper on short dictations and up to about 8 times on long ones.

Quality: on the clean sample both engines wrote the same text ("So let's meet on Wednesday at 3:00 to go over the fourth quarter numbers with Anya."). Through a real microphone, Economy once kept a self-correction ("Tuesday, no, Wednesday") that Live removed. Live's cleanup is built into the model; Economy's comes from a prompt (`ClipProtocol.Instructions`).

Ruled out:

- `gemini-2.5-flash-lite` (the cheapest, about $0.03 an hour): Google returns "no longer available to new users" for keys created now.
- `gemini-3.5-transcribe` (the non-live transcription model, about $0.32 an hour): accurate, and it handles silence and spoken commands well, but it took 4 to 12 s per dictation.

## Per month (22 working days)

| Key held per day | Live | Economy |
|---|---|---|
| 10 min | $2.00 | $0.31 |
| 30 min | $6.10 | $0.92 |
| 60 min | $12.20 | $1.85 |

Economy column at $0.0014 per minute, the measured rate for short dictations.

The free tier costs nothing, but Google may use free-tier audio to improve its products. Fine for testing; not for work audio or other people's.

## Spending less

- **Private mode** costs nothing: it runs on your computer and sends nothing anywhere. Settings > Dictation.
- **Economy** is about 6 times cheaper than Live. The trade is no live words and about a second of wait after you let go.
