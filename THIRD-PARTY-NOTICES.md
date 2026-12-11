# Third-party notices

Dhun includes the following components. Their licenses require these notices to travel with copies of Dhun.

## NAudio

NAudio.Core, NAudio.Wasapi and NAudio.WinMM 3.1.0: https://github.com/naudio/NAudio

MIT License. © Mark Heath 2026.

## System.Security.Cryptography.ProtectedData

10.0.13, part of .NET: https://github.com/dotnet/runtime

MIT License. Copyright (c) .NET Foundation and Contributors.

## sherpa-onnx

org.k2fsa.sherpa.onnx 1.13.8, with ONNX Runtime: https://github.com/k2-fsa/sherpa-onnx

Apache License 2.0. Copyright (c) Xiaomi Corporation and the sherpa-onnx contributors. ONNX Runtime: MIT License,
Copyright (c) Microsoft Corporation.

## LLamaSharp and llama.cpp

LLamaSharp and LLamaSharp.Backend.Cpu 0.30.0: https://github.com/SciSharp/LLamaSharp, MIT License, Copyright (c) 2023
SciSharp STACK. It includes llama.cpp (https://github.com/ggml-org/llama.cpp), MIT License, Copyright (c) 2023-2026 The
ggml authors.

## Velopack (Windows installer)

Velopack 1.2.161: https://github.com/velopack/velopack. MIT License. Copyright (c) Velopack Ltd.

## Mac app

- **Avalonia** 11.3.22 (the windows, the menu bar item): https://github.com/AvaloniaUI/Avalonia. MIT License. Copyright (c)
  The Avalonia Project. It ships SkiaSharp and HarfBuzzSharp (https://github.com/mono/SkiaSharp, MIT License, Copyright (c)
  2015-2016 Xamarin, Inc. and Microsoft Corporation), with Skia (BSD 3-Clause License, Copyright (c) 2011 Google Inc.) and
  HarfBuzz (Old MIT License, Copyright (c) the HarfBuzz authors).
- **SharpHook** 8.0.0 (the dictation key): https://github.com/TolikPylypchuk/SharpHook. MIT License. Copyright (c) 2021
  Tolik Pylypchuk. It loads **libuiohook** as a separate library (`libuiohook.dylib`, which you may replace with your own
  build): https://github.com/TolikPylypchuk/libuiohook, GNU Lesser General Public License v3.0
  (https://www.gnu.org/licenses/lgpl-3.0.html, with the GPL v3.0 it extends: https://www.gnu.org/licenses/gpl-3.0.html),
  Copyright (c) 2006-2023 Alexander Barker and contributors.
- **PortAudioSharp2** 1.0.6 (the microphone): https://github.com/csukuangfj/PortAudioSharp2. Apache License 2.0. It includes
  **PortAudio** (https://github.com/PortAudio/portaudio), the PortAudio License (MIT style), Copyright (c) 1999-2011 Ross
  Bencina and Phil Burk.

## Models Private mode downloads

Not shipped with Dhun: Settings > Dictation downloads them from Hugging Face on request, each file checked against its
published SHA-256.

- **NVIDIA Parakeet TDT 0.6B v2** (speech recognition), int8 conversion by the sherpa-onnx project:
  https://huggingface.co/nvidia/parakeet-tdt-0.6b-v2, https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.
  Creative Commons Attribution 4.0 (CC-BY-4.0), Copyright (c) NVIDIA Corporation.
- **"S1-mini" by "Superwhisper"** (writing), Q4_K_M: https://huggingface.co/superwhisper/s1-mini-GGUF. Apache License 2.0
  with an additional term: any use must keep its name, "S1-mini" by "Superwhisper". A derivative of Qwen3-0.6B, Copyright
  2024 Alibaba Cloud, Apache License 2.0. Its LICENSE and NOTICE are downloaded with it.

## The MIT License

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
