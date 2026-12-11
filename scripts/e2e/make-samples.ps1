# Makes the end-to-end test's recordings in samples/e2e (16 kHz mono 16-bit, Windows text-to-speech).
# Run with Windows PowerShell (System.Speech isn't in PowerShell 7): powershell -File scripts/e2e/make-samples.ps1
param([string]$OutDir = (Join-Path $PSScriptRoot "..\..\samples\e2e"))

Add-Type -AssemblyName System.Speech
New-Item -ItemType Directory -Force $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path

function Write-Wav([string]$path, [byte[]]$pcm) {
    $stream = [System.IO.File]::Create($path)
    $w = New-Object System.IO.BinaryWriter($stream)
    $w.Write([Text.Encoding]::ASCII.GetBytes("RIFF")); $w.Write([int](36 + $pcm.Length))
    $w.Write([Text.Encoding]::ASCII.GetBytes("WAVEfmt ")); $w.Write([int]16); $w.Write([int16]1); $w.Write([int16]1)
    $w.Write([int]16000); $w.Write([int]32000); $w.Write([int16]2); $w.Write([int16]16)
    $w.Write([Text.Encoding]::ASCII.GetBytes("data")); $w.Write([int]$pcm.Length); $w.Write($pcm)
    $w.Close()
}

$format = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(
    16000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono)
$lines = [ordered]@{
    "names"       = "Kaitlyn, can you send the Kandl invoice to Rabin before Friday?"
    "cmd-change"  = "Change Friday to Monday."
    "cmd-scratch" = "Scratch that."
    "ask-summary" = "Summarize this article for me."
}
foreach ($entry in $lines.GetEnumerator()) {
    $synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
    try {
        $synth.SetOutputToWaveFile((Join-Path $OutDir "$($entry.Key).wav"), $format)
        $synth.Speak($entry.Value)
    }
    finally { $synth.Dispose() }
}

# Three seconds of digital silence, and names.wav 20 dB quieter: a quiet microphone, which a fixed threshold threw away.
Write-Wav (Join-Path $OutDir "silence.wav") (New-Object byte[] (32000 * 3))
$bytes = [IO.File]::ReadAllBytes((Join-Path $OutDir "names.wav"))
$pcm = New-Object byte[] ($bytes.Length - 44)
for ($i = 44; $i + 1 -lt $bytes.Length; $i += 2) {
    $v = [int16][Math]::Round([BitConverter]::ToInt16($bytes, $i) * 0.1)
    $b = [BitConverter]::GetBytes($v); $pcm[$i - 44] = $b[0]; $pcm[$i - 43] = $b[1]
}
Write-Wav (Join-Path $OutDir "quiet-names.wav") $pcm
Get-ChildItem $OutDir -Filter *.wav | ForEach-Object { "{0} {1:N0} bytes" -f $_.Name, $_.Length }
