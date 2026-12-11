# Makes samples/hello.wav (16 kHz, 16-bit, mono) with Windows text-to-speech, for the probe.
# The default sentence has filler words and a self-correction, to show what SMART mode cleans up.
# Run it with Windows PowerShell (System.Speech is not available in PowerShell 7):
#   powershell -File scripts/make-sample.ps1
param(
    [string]$Text = "Um, so let's meet on Tuesday, no, Wednesday at three, to go over the, uh, fourth quarter numbers with Anya.",
    [string]$OutFile = (Join-Path $PSScriptRoot "..\samples\hello.wav")
)

Add-Type -AssemblyName System.Speech

$folder = Split-Path -Parent $OutFile
New-Item -ItemType Directory -Force $folder | Out-Null
$path = Join-Path (Resolve-Path $folder) (Split-Path -Leaf $OutFile)

$format = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(
    16000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono)
$synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
try {
    $synth.SetOutputToWaveFile($path, $format)
    $synth.Speak($Text)
}
finally {
    $synth.Dispose()
}
Write-Output "Wrote $path"
