# Renders the Dhun Bench v2 dictation scripts with every installed English Windows voice: the SAPI desktop voices
# (System.Speech) and the OneCore voices that SAPI can't see (Windows.Media.SpeechSynthesis), skipping OneCore copies
# of a SAPI voice. Called by `dotnet run --project tools/VoxType.Bench -- v2 prepare`; run by hand with Windows PowerShell:
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/bench/make-dictation.ps1 -Script <cases.tsv> -OutDir <folder>
# <cases.tsv> has one "id<TAB>text" per line. Writes <OutDir>/<voice>/<id>.wav (16 kHz, 16-bit, mono) and prints
# "voice<TAB><folder><TAB><name><TAB><engine>" for each voice used.
param(
    [Parameter(Mandatory = $true)][string]$Script,
    [Parameter(Mandatory = $true)][string]$OutDir,
    [string]$Culture = "en-"
)

$ErrorActionPreference = "Stop"
$cases = Get-Content -LiteralPath $Script -Encoding UTF8 | Where-Object { $_ -match "`t" } | ForEach-Object {
    $id, $text = $_ -split "`t", 2
    [pscustomobject]@{ Id = $id; Text = $text }
}
New-Item -ItemType Directory -Force $OutDir | Out-Null

function Slug([string]$name) { ($name -replace '^Microsoft\s+', '' -replace '\s+Desktop$', '' -replace '[^A-Za-z0-9]+', '-').ToLowerInvariant().Trim('-') }

# SAPI desktop voices
Add-Type -AssemblyName System.Speech
$format = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(
    16000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono)
$sapiNames = @()
$probe = New-Object System.Speech.Synthesis.SpeechSynthesizer
$sapiVoices = $probe.GetInstalledVoices() | Where-Object { $_.Enabled -and $_.VoiceInfo.Culture.Name.StartsWith($Culture) } | ForEach-Object { $_.VoiceInfo.Name }
$probe.Dispose()
foreach ($voice in $sapiVoices) {
    $slug = "sapi-" + (Slug $voice)
    $folder = Join-Path $OutDir $slug
    New-Item -ItemType Directory -Force $folder | Out-Null
    $synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
    try {
        $synth.SelectVoice($voice)
        foreach ($case in $cases) {
            $path = Join-Path $folder ($case.Id + ".wav")
            $synth.SetOutputToWaveFile($path, $format)
            $synth.Speak($case.Text)
            $synth.SetOutputToNull()
        }
    }
    finally {
        $synth.Dispose()
    }
    $sapiNames += (Slug $voice)
    Write-Output ("voice`t{0}`t{1}`tSAPI" -f $slug, $voice)
}

# OneCore voices (Windows 10+), through WinRT
try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $null = [Windows.Media.SpeechSynthesis.SpeechSynthesizer, Windows.Media.SpeechSynthesis, ContentType = WindowsRuntime]
    $null = [Windows.Storage.Streams.DataReader, Windows.Storage.Streams, ContentType = WindowsRuntime]
    $asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
            $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
    function Await($operation, [Type]$type) {
        $task = $asTask.MakeGenericMethod($type).Invoke($null, @($operation))
        $task.Wait() | Out-Null
        $task.Result
    }

    $oneCore = [Windows.Media.SpeechSynthesis.SpeechSynthesizer]::AllVoices | Where-Object { $_.Language.StartsWith($Culture) }
    foreach ($voice in $oneCore) {
        $name = Slug $voice.DisplayName
        if ($sapiNames -contains $name) { continue } # the same speaker as a SAPI voice
        $slug = "onecore-" + $name
        $folder = Join-Path $OutDir $slug
        New-Item -ItemType Directory -Force $folder | Out-Null
        $synth = New-Object Windows.Media.SpeechSynthesis.SpeechSynthesizer
        $synth.Voice = $voice
        foreach ($case in $cases) {
            $stream = Await ($synth.SynthesizeTextToStreamAsync($case.Text)) ([Windows.Media.SpeechSynthesis.SpeechSynthesisStream])
            $size = [uint32]$stream.Size
            $reader = New-Object Windows.Storage.Streams.DataReader($stream.GetInputStreamAt(0))
            $null = Await ($reader.LoadAsync($size)) ([uint32])
            $bytes = New-Object byte[] $size
            $reader.ReadBytes($bytes)
            $reader.Dispose()
            $stream.Dispose()
            [System.IO.File]::WriteAllBytes((Join-Path $folder ($case.Id + ".wav")), $bytes)
        }
        $synth.Dispose()
        Write-Output ("voice`t{0}`t{1}`tOneCore" -f $slug, $voice.DisplayName)
    }
}
catch {
    Write-Output ("warning`tOneCore voices unavailable: {0}" -f $_.Exception.Message)
}
