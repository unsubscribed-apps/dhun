# Makes samples/bench/*.wav for Dhun Bench (tools/VoxType.Bench): each sentence in Bench.Cases, read by Windows text-to-speech.
# The sentences come from the bench tool itself, so the code stays the only list. Run with Windows PowerShell:
#   powershell -File scripts/make-bench.ps1
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root "samples\bench"
New-Item -ItemType Directory -Force $out | Out-Null

$lines = & "C:\Program Files\dotnet\dotnet.exe" run --project (Join-Path $root "tools\VoxType.Bench") -- --list
foreach ($line in $lines) {
    $id, $text = $line -split "`t", 2
    if (-not $text) { continue }
    & (Join-Path $PSScriptRoot "make-sample.ps1") -Text $text -OutFile (Join-Path $out "$id.wav") | Out-Null
    Write-Output "Wrote $id.wav"
}
