<#
.SYNOPSIS
    Builds Dhun for sharing: a Windows installer and the Mac beta for Apple Silicon, all into dist/.

.DESCRIPTION
    1. Runs the tests.
    2. Windows: a self-contained win-x64 publish (no .NET needed on the PC), packed by Velopack into a per-user
       Setup.exe (no admin rights, Start menu entry, uninstall from Settings > Apps) and a portable zip.
    3. Mac: a self-contained single-file publish, every arm64 binary's code signature checked (MachO.cs: Apple Silicon
       refuses unsigned code), wrapped into Dhun.app and archived as .tar.gz (MacBundle.cs). The Intel build hasn't
       been tested on a real Mac, so it's only built with -MacIntel and isn't part of a release.
    4. SHA-256 checksums, and the install guide (docs/install.md).

    File names carry no version (the release does), so the README's links to releases/latest/download/<file> always
    get the newest build.

    Nothing is signed with a certificate yet: Windows SmartScreen and macOS Gatekeeper warn once, and the guide says
    how to get past each.

.EXAMPLE
    powershell -File scripts/package/build.ps1
    powershell -File scripts/package/build.ps1 -SkipTests -SkipMac
#>
param(
    [switch]$SkipTests,
    [switch]$SkipWindows,
    [switch]$SkipMac,
    [switch]$MacIntel
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$dotnet = 'dotnet'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { $dotnet = 'C:\Program Files\dotnet\dotnet.exe' }
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
$artifacts = Join-Path $root 'artifacts'
$dist = Join-Path $root 'dist'

function Step([string]$message) { Write-Host "`n== $message" -ForegroundColor Cyan }

# Native commands don't throw on failure: stop on a non-zero exit code.
function Run([string]$what, [scriptblock]$command) {
    & $command
    if ($LASTEXITCODE -ne 0) { throw "$what failed (exit code $LASTEXITCODE)" }
}

Push-Location $root
try {
    Step "Dhun $version"
    foreach ($folder in @((Join-Path $artifacts 'publish'), (Join-Path $artifacts 'velopack'), $dist)) {
        if (Test-Path $folder) { Remove-Item $folder -Recurse -Force }
    }
    New-Item -ItemType Directory -Force $dist | Out-Null

    if (-not $SkipTests) {
        Step 'Tests'
        Run 'Tests' { & $dotnet test VoxType.slnx -c Release --verbosity quiet }
    }

    if (-not $SkipWindows) {
        Step 'Windows (x64): publish'
        $win = Join-Path $artifacts 'publish\win-x64'
        Run 'Windows publish' { & $dotnet publish src\VoxType.App\VoxType.App.csproj -c Release -r win-x64 --self-contained -o $win -p:DebugType=none }

        Step 'Windows: installer (Velopack)'
        Run 'Tool restore' { & $dotnet tool restore }
        $velopack = Join-Path $artifacts 'velopack'
        # DhunApp, not Dhun: Velopack installs to %LOCALAPPDATA%\<id> and deletes that folder on uninstall, and
        # %LOCALAPPDATA%\Dhun holds the user's logs, models and history.
        Run 'Velopack' {
            & $dotnet vpk pack --packId DhunApp --packVersion $version --packDir $win --mainExe Dhun.exe --packTitle Dhun `
                --packAuthors "Rabin Singh" --icon src\VoxType.App\Assets\Dhun.ico --shortcuts StartMenuRoot --outputDir $velopack
        }
        Copy-Item (Join-Path $velopack 'DhunApp-win-Setup.exe') (Join-Path $dist 'Dhun-Windows-Setup.exe')
        Copy-Item (Join-Path $velopack 'DhunApp-win-Portable.zip') (Join-Path $dist 'Dhun-Windows-Portable.zip')
    }

    if (-not $SkipMac) {
        $macs = @(@{ Rid = 'osx-arm64'; Name = 'AppleSilicon' })
        if ($MacIntel) { $macs += @{ Rid = 'osx-x64'; Name = 'Intel' } }
        foreach ($mac in $macs) {
            Step "Mac ($($mac.Name)): publish"
            $out = Join-Path $artifacts "publish\$($mac.Rid)"
            Run 'Mac publish' {
                & $dotnet publish src\VoxType.Mac\VoxType.Mac.csproj -c Release -r $mac.Rid --self-contained -o $out `
                    -p:PublishSingleFile=true -p:DebugType=none
            }

            Step "Mac ($($mac.Name)): code signatures"
            Run 'Signature check' { & $dotnet run scripts\package\MachO.cs -- $out }

            Step "Mac ($($mac.Name)): Dhun.app"
            Run 'Bundle' {
                & $dotnet run scripts\package\MacBundle.cs -- $out $version src\VoxType.Mac\Bundle\Dhun.icns (Join-Path $dist "Dhun-Mac-$($mac.Name).tar.gz")
            }
        }
    }

    Step 'Checksums and the install guide'
    Copy-Item docs\install.md (Join-Path $dist 'INSTALL.md')
    $sums = Get-ChildItem $dist -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' } | Sort-Object Name | ForEach-Object {
        "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"
    }
    # LF line endings, not Windows' CRLF: sha256sum -c (Linux) and shasum -a 256 -c (macOS) read a CR as part of the name.
    [IO.File]::WriteAllText((Join-Path $dist 'SHA256SUMS.txt'), (($sums -join "`n") + "`n"))

    Step 'Done'
    Get-ChildItem $dist -File | ForEach-Object { '{0,8:N1} MB  {1}' -f ($_.Length / 1MB), $_.Name }
}
finally {
    Pop-Location
}
