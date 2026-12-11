# End-to-end test: a real Dhun (debug build) dictating into a real app (TestPad), against the real Gemini API.
# It runs in a profile of its own (DHUN_PROFILE=e2e), so the Dhun you use stays untouched; the test copy listens to
# Right Alt, which it swallows, and reads each recording from a file instead of the microphone (DHUN_TEST_AUDIO).
# The PC must be unlocked and not used during the run (about a minute): the test types keys into TestPad.
#   powershell -File scripts/e2e/run.ps1 [-Engine private]
# The API key comes from GEMINI_API_KEY, or from your own Dhun settings (copied, still encrypted, and deleted afterwards).
# -Engine private runs the same checks on Private mode (its models must be downloaded); nothing is sent anywhere.
param([switch]$KeepProfile, [ValidateSet("live", "private")][string]$Engine = "live")
$ErrorActionPreference = "Stop"
$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$work = Join-Path $env:TEMP "dhun-e2e"
$samples = Join-Path $repo "samples\e2e"
$profileName = "e2e"
$roaming = Join-Path $env:APPDATA "Dhun-$profileName"
$local = Join-Path $env:LOCALAPPDATA "Dhun-$profileName"
$logFile = Join-Path $local "logs\dhun.log"
$control = Join-Path $work "control.txt"
$dotnet = if (Get-Command dotnet -ErrorAction SilentlyContinue) { "dotnet" } else { "C:\Program Files\dotnet\dotnet.exe" }

Add-Type -AssemblyName System.Windows.Forms, UIAutomationClient, UIAutomationTypes
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class E2e {
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] static extern void SwitchToThisWindow(IntPtr hwnd, bool altTab);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    public static void Key(byte vk, bool up) { keybd_event(vk, 0, up ? 2u : 0u, UIntPtr.Zero); }
    public static void RightAlt(bool up) { keybd_event(0xA5, 0x38, (up ? 2u : 0u) | 1u, UIntPtr.Zero); }
    public static uint ForegroundProcess() { uint pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid); return pid; }

    // Windows lets a background process take the focus only from the thread that has it: share its input for a moment.
    public static bool Focus(IntPtr hwnd) {
        uint pid;
        uint foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out pid);
        uint me = GetCurrentThreadId();
        bool attached = foregroundThread != 0 && foregroundThread != me && AttachThreadInput(me, foregroundThread, true);
        try {
            ShowWindow(hwnd, 9); // SW_RESTORE
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        } finally {
            if (attached) AttachThreadInput(me, foregroundThread, false);
        }
        if (GetForegroundWindow() != hwnd) SwitchToThisWindow(hwnd, true);
        return GetForegroundWindow() == hwnd;
    }
}
"@

$results = New-Object System.Collections.Generic.List[string]
$failed = 0
function Check([string]$name, [bool]$ok, [string]$detail = "") {
    $script:results.Add(("{0}  {1}{2}" -f $(if ($ok) { "PASS" } else { "FAIL" }), $name, $(if ($detail) { ": $detail" } else { "" })))
    if (-not $ok) { $script:failed++ }
}

$foreground = Get-Process -Id ([E2e]::ForegroundProcess()) -ErrorAction SilentlyContinue
if ($foreground.ProcessName -eq "LockApp") { throw "The PC is locked. Unlock it and run the test again." }

# Build what the test runs, outside the repo's own output folders (your Dhun may be running from them).
New-Item -ItemType Directory -Force $work | Out-Null
& $dotnet build (Join-Path $repo "src\VoxType.App") -c Debug -o (Join-Path $work "app") -v q -nologo | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Dhun didn't build." }
& $dotnet build (Join-Path $repo "tools\VoxType.TestPad") -c Debug -o (Join-Path $work "testpad") -v q -nologo | Out-Null
if ($LASTEXITCODE -ne 0) { throw "TestPad didn't build." }
if (-not (Test-Path (Join-Path $samples "quiet-names.wav"))) { & powershell -NoProfile -File (Join-Path $PSScriptRoot "make-samples.ps1") | Out-Null }

# The test profile: Right Alt, nothing kept, the key from the environment or a copy of yours.
New-Item -ItemType Directory -Force $roaming | Out-Null
$settings = if (-not $env:GEMINI_API_KEY -and (Test-Path (Join-Path $env:APPDATA "Dhun\settings.json"))) {
    Get-Content (Join-Path $env:APPDATA "Dhun\settings.json") -Raw | ConvertFrom-Json
} else { [pscustomobject]@{} }
foreach ($p in @{ trigger = "RightAlt"; keepHistory = $false; startWithWindows = $false; microphoneReady = "WhileDictating"; readySound = $false; learnFromFixes = $false }.GetEnumerator()) {
    $settings | Add-Member -NotePropertyName $p.Key -NotePropertyValue $p.Value -Force
}
if ($Engine -eq "private") {
    if (-not (Test-Path (Join-Path $env:LOCALAPPDATA "Dhun\models\s1-mini\s1-mini-q4_k_m.gguf"))) { throw "Private mode isn't downloaded: Settings > Dictation > Private > Download." }
    $settings | Add-Member -NotePropertyName model -NotePropertyValue "local/parakeet-tdt-0.6b-v2+s1-mini" -Force
}
[IO.File]::WriteAllText((Join-Path $roaming "settings.json"), ($settings | ConvertTo-Json -Depth 10), (New-Object System.Text.UTF8Encoding $false))

$pad = $null
$dhun = $null
try {
    $start = Join-Path $work "start.txt"
    [IO.File]::WriteAllText($start, "Re: Kandl renewal`r`nHi Rabin, Kaitlyn Okafor here. The Kandl invoice is attached.`r`n`r`n")
    $pad = Start-Process (Join-Path $work "testpad\TestPad.exe") -ArgumentList "`"$start`"" -PassThru
    Start-Sleep -Milliseconds 1500
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $pad.Id)
    $window = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
    $hwnd = [IntPtr]$window.Current.NativeWindowHandle
    $editCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
    $edit = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $editCond)
    function Text { $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value }
    function LastLine { (Text).Split("`n")[-1].Trim() }

    Set-Content -Path $control -Value (Join-Path $samples "silence.wav") -Encoding ASCII
    $info = New-Object System.Diagnostics.ProcessStartInfo (Join-Path $work "app\Dhun.exe"), "--background"
    $info.UseShellExecute = $false
    $info.EnvironmentVariables["DHUN_PROFILE"] = $profileName
    $info.EnvironmentVariables["DHUN_TEST_AUDIO"] = $control
    $logBefore = if (Test-Path $logFile) { (Get-Content $logFile).Count } else { 0 }
    $dhun = [System.Diagnostics.Process]::Start($info)
    $started = $false
    for ($i = 0; $i -lt 40 -and -not $started; $i++) {
        Start-Sleep -Milliseconds 200
        $started = [bool]((Test-Path $logFile) -and ((Get-Content $logFile | Select-Object -Skip $logBefore) -match "started on Windows"))
    }
    if (-not $started) { throw "The test copy of Dhun didn't start in its own profile." }
    function NewLog { Get-Content $logFile | Select-Object -Skip $logBefore }
    if ($Engine -eq "private") {
        # The models load in the background at start (several seconds the first time); dictations wait for them otherwise.
        for ($i = 0; $i -lt 150 -and -not ((NewLog) -match "Private mode: models (loaded|didn't load)"); $i++) { Start-Sleep -Milliseconds 200 }
        if (-not ((NewLog) -match "Private mode: models loaded")) { throw "Private mode's models didn't load; see $logFile." }
    }

    for ($i = 0; $i -lt 5 -and -not [E2e]::Focus($hwnd); $i++) { Start-Sleep -Milliseconds 300 }
    Start-Sleep -Milliseconds 300
    $edit.SetFocus() # the window in front isn't enough: the text box needs the keyboard focus
    Start-Sleep -Milliseconds 300
    if ([E2e]::GetForegroundWindow() -ne $hwnd) { throw "TestPad didn't get the focus, so no keys were sent. Click nothing during the test and run it again." }
    $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
    if (-not [System.Windows.Automation.Automation]::Compare($focused, $edit)) { throw "TestPad's text box didn't get the keyboard focus; no keys were sent." }

    function Dictate([string]$name, [int]$wait = 3200) {
        if ([E2e]::GetForegroundWindow() -ne $hwnd) { throw "Focus left TestPad mid-test; stopped before typing anywhere else." }
        $wav = Join-Path $samples "$name.wav"
        Set-Content -Path $control -Value $wav -Encoding ASCII
        $ms = [int]((Get-Item $wav).Length / 32)
        [E2e]::RightAlt($false)
        Start-Sleep -Milliseconds ($ms + 450)
        if ([E2e]::GetForegroundWindow() -ne $hwnd) {
            # Someone clicked elsewhere mid-dictation: cancel it (Esc belongs to Dhun while recording), so nothing is pasted there.
            [E2e]::Key(0x1B, $false); [E2e]::Key(0x1B, $true); [E2e]::RightAlt($true)
            throw "Focus left TestPad mid-dictation; cancelled it and stopped."
        }
        [E2e]::RightAlt($true)
        Start-Sleep -Milliseconds $wait
    }

    Set-Clipboard -Value "ORIGINAL CLIPBOARD"
    Dictate "names"
    $line = LastLine
    Check "a dictation is pasted" ($line -match "invoice") $line
    Check "the paste receipt comes from the app pasting, not a clipboard monitor" ([bool]((NewLog) -match "paste read \d+ ms after Ctrl\+V by TestPad"))
    if ($Engine -eq "private") {
        Check "Private mode wrote it on this PC" ([bool]((NewLog) -match "private: .*wrote \d+ words")) ((NewLog) -match "private: " | Select-Object -Last 1)
    }
    Start-Sleep -Milliseconds 400
    Check "the clipboard comes back after the paste" ((Get-Clipboard -Raw) -eq "ORIGINAL CLIPBOARD")

    Dictate "cmd-change" 3800
    $line = LastLine
    Check "'change Friday to Monday' edits the paste in place" ($line -match "invoice" -and $line -match "Monday" -and $line -notmatch "Friday|Change") $line

    Dictate "cmd-scratch" 3200
    $line = LastLine
    Check "'scratch that' takes the paste out" ($line -notmatch "invoice") $line

    Dictate "quiet-names"
    $line = LastLine
    Check "a quiet microphone (-20 dB) is still pasted" ($line -match "invoice") $line

    Dictate "ask-summary"
    $line = LastLine
    Check "a request for an AI right after a paste is text, not an edit" ($line -match "Summarize this article") $line

    $before = Text
    Dictate "silence" 2600
    Check "silence pastes nothing" ((Text) -eq $before)

    [E2e]::RightAlt($false); Start-Sleep -Milliseconds 90; [E2e]::RightAlt($true)
    Start-Sleep -Milliseconds 1500
    Check "a quick tap closes the mic instead of recording on" ([bool]((NewLog) -match "dictation cancelled \(single tap\)"))
}
finally {
    if ($dhun -and -not $dhun.HasExited) { $dhun.Kill() }
    if ($pad -and -not $pad.HasExited) { $pad.Kill() }
    Start-Sleep -Milliseconds 300
    if (-not $KeepProfile) {
        Remove-Item -Recurse -Force $roaming -ErrorAction SilentlyContinue # it may hold a copy of your encrypted key
        if (Test-Path $logFile) { Copy-Item $logFile (Join-Path $work "last-run.log") -Force }
        Remove-Item -Recurse -Force $local -ErrorAction SilentlyContinue
    }
}

$results
"{0} passed, {1} failed. The test copy's log: {2}" -f ($results.Count - $failed), $failed, (Join-Path $work "last-run.log")
if ($failed -gt 0) { exit 1 }
