param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][ValidateSet('keyboard','idle')][string]$Arm,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or -not $IsWindows) { throw 'DISPOSABLE_WINDOWS_REQUIRED' }

Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class ForegroundWindow {
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
}
"@

New-Item -ItemType Directory -Path $Output | Out-Null
$Output = (Resolve-Path -LiteralPath $Output).Path
$exe = (Resolve-Path -LiteralPath $Executable).Path
$env:SUPRACHAT_STARTUP_LOG = Join-Path $Output 'startup.log'
$script:startup = $env:SUPRACHAT_STARTUP_LOG

function Read-Startup {
    if ((Test-Path -LiteralPath $startup) -and (Get-Item -LiteralPath $startup).Length -le 65536) {
        Get-Content -LiteralPath $startup -ErrorAction SilentlyContinue
    }
}
function Read-Stages([string[]]$Lines) {
    foreach ($line in $Lines) {
        if ($line -cmatch ' chat-webview-stage=(Attached|Detached|EnvironmentRequested|EnvironmentConfigured|NavigationSucceeded|NavigationFailed|WindowClosed) mount-epoch=(\d{1,2}) seq=(\d{1,2})$') {
            [ordered]@{ stage = $Matches[1]; epoch = [int]$Matches[2]; sequence = [int]$Matches[3] }
        }
    }
}

$producer = $null
$ready = $false
$shortcutIssued = $false
$shortcutReturned = $false
$completedWindow = $false
$exitCode = $null
$before = @()
$fault = $null
try {
    $producer = Start-Process -FilePath $exe -PassThru `
        -RedirectStandardOutput (Join-Path $Output 'stdout.log') `
        -RedirectStandardError (Join-Path $Output 'stderr.log')
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while (!$producer.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        $producer.Refresh()
        $window = $producer.MainWindowHandle
        if ($window -ne [IntPtr]::Zero) {
            $before = @(Read-Stages @(Read-Startup))
            if (($before | Where-Object { $_.stage -eq 'Attached' -and $_.epoch -eq 1 }) -and
                !($before | Where-Object { $_.stage -in 'Detached','WindowClosed' })) {
                if ([ForegroundWindow]::GetForegroundWindow() -ne $window) {
                    $null = [ForegroundWindow]::SetForegroundWindow($window)
                }
                if ([ForegroundWindow]::GetForegroundWindow() -eq $window) {
                    $ready = $true
                    break
                }
            }
        }
        Start-Sleep -Milliseconds 25
    }

    if ($ready) {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        if ($Arm -eq 'keyboard') {
            if ([ForegroundWindow]::GetForegroundWindow() -ne $window) {
                $fault = 'FOREGROUND_LOST'
            } else {
                $shortcutIssued = $true
                try {
                    [Windows.Forms.SendKeys]::SendWait('^4')
                    $shortcutReturned = $true
                } catch {
                    $fault = 'SEND_KEYS_FAILED'
                }
            }
        }
        $remaining = [Math]::Max(0, 3000 - [int]$clock.ElapsedMilliseconds)
        $completedWindow = !$producer.WaitForExit($remaining)
    }
    if ($producer.HasExited) { $exitCode = $producer.ExitCode }
    $lines = @(Read-Startup)
    $stages = @(Read-Stages $lines)
    $lastBefore = if ($before.Count) { $before[-1].sequence } else { 0 }
    $detachedAfterGate = @($stages | Where-Object {
        $_.stage -eq 'Detached' -and $_.epoch -eq 1 -and $_.sequence -gt $lastBefore
    }).Count -gt 0
    $fatal = @($lines | Select-String 'fatal-startup-exception').Count -gt 0
    $com = $lines | Select-String 'fatal-com-evidence depth=\d+ hresult=([0-9A-F]{8}) ' | Select-Object -First 1
    $valid = $ready -and !$fault -and
        (($Arm -eq 'keyboard' -and $shortcutIssued -and $shortcutReturned -and $detachedAfterGate) -or
         ($Arm -eq 'idle' -and !$shortcutIssued -and !$detachedAfterGate))
    $receipt = [ordered]@{
        schema = 'suprachat-prefixed-keyboard-detach/v1'
        checkout = (git rev-parse HEAD)
        apphost_sha256 = (Get-FileHash -LiteralPath $exe).Hash
        assembly_sha256 = (Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $exe) 'SupraChat.dll')).Hash
        arm = $Arm
        owned_foreground_ready = $ready
        shortcut_issued = $shortcutIssued
        shortcut_returned = $shortcutReturned
        input_fault = $fault
        before_gate = $before
        producer_stages = $stages
        detach_after_gate = $detachedAfterGate
        observation_window_completed = $completedWindow
        natural_producer_exit = $exitCode
        producer_fatal = $fatal
        producer_com = if ($com) { $com.Matches[0].Groups[1].Value }
        evidence_complete = $valid
    }
    $receipt | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $Output 'receipt.json')
    $receipt | ConvertTo-Json -Depth 5 -Compress | Write-Host
    if (!$valid -or !$completedWindow -or $fatal) { exit 1 }
} finally {
    if ($producer) {
        if (!$producer.HasExited) { $producer.Kill($true); $null = $producer.WaitForExit(5000) }
        $producer.Dispose()
    }
}
