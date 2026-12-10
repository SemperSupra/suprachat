#requires -Version 5.1

function ConvertTo-UiaRootObservationReceipt {
    param(
        [ValidateSet('ALIVE','EXITED','UNAVAILABLE')][string]$Producer,
        [ValidateSet('NOT_OBSERVED','UNAVAILABLE','UNOWNED','OWNED','CHANGED')][string]$Window,
        [ValidateSet('NOT_RUN','COMPLETED','TIMED_OUT','FAILED')][string]$Observer,
        $Evidence
    )

    $receipt = [ordered]@{
        schema = 'suprachat-uia-root-observation/v1'
        state = 'PROCESS_STATE_UNAVAILABLE'
        producer = $Producer
        window = $Window
        observer = $Observer
        root = 'NOT_OBSERVED'
        peer_search = 'NOT_STARTED'
        root_tabs = $null
        sessions_tab = $null
        hresult = $null
    }

    if ($Producer -eq 'EXITED') {
        $receipt.state = 'PRODUCER_EXITED'
    }
    elseif ($Producer -eq 'ALIVE') {
        $receipt.state = switch ($Window) {
            'NOT_OBSERVED' { 'WINDOW_STATE_UNAVAILABLE' }
            'UNAVAILABLE' { 'WINDOW_UNAVAILABLE' }
            'UNOWNED' { 'WINDOW_OWNERSHIP_MISMATCH' }
            'CHANGED' { 'WINDOW_CHANGED' }
            'OWNED' {
                if ($Observer -eq 'TIMED_OUT') { 'OBSERVER_TIMED_OUT' }
                else { 'OBSERVER_FAILED' }
            }
        }

        if ($Window -eq 'OWNED' -and $Observer -eq 'COMPLETED') {
            $fields = @('root','peer_search','root_tabs','sessions_tab','hresult')
            if ($Evidence -is [pscustomobject] -and
                @($Evidence.PSObject.Properties).Count -eq $fields.Count -and
                @($fields | Where-Object { $_ -cnotin $Evidence.PSObject.Properties.Name }).Count -eq 0 -and
                $Evidence.root -is [string] -and
                $Evidence.root -cin @('NOT_OBSERVED','UNAVAILABLE','IDENTITY_MISMATCH','EXACT') -and
                $Evidence.peer_search -is [string] -and
                $Evidence.peer_search -cin @('NOT_STARTED','COMPLETE','NODE_LIMIT','FAULT') -and
                ($null -eq $Evidence.hresult -or
                    (($Evidence.hresult -is [int] -or $Evidence.hresult -is [long]) -and
                    $Evidence.hresult -ge [int]::MinValue -and $Evidence.hresult -lt 0))) {
                $shapeMatches = switch ($Evidence.peer_search) {
                    'NOT_STARTED' {
                        $Evidence.root -cne 'EXACT' -and
                        $null -eq $Evidence.root_tabs -and $null -eq $Evidence.sessions_tab -and
                        ($Evidence.root -cne 'IDENTITY_MISMATCH' -or $null -eq $Evidence.hresult)
                    }
                    'COMPLETE' {
                        $Evidence.root -ceq 'EXACT' -and $null -eq $Evidence.hresult -and
                        $Evidence.root_tabs -is [bool] -and $Evidence.sessions_tab -is [bool]
                    }
                    default {
                        $Evidence.root -ceq 'EXACT' -and $null -eq $Evidence.root_tabs -and
                        $null -eq $Evidence.sessions_tab -and
                        ($Evidence.peer_search -cne 'NODE_LIMIT' -or $null -eq $Evidence.hresult)
                    }
                }
                if ($shapeMatches) {
                    $receipt.root = $Evidence.root
                    $receipt.peer_search = $Evidence.peer_search
                    $receipt.root_tabs = $Evidence.root_tabs
                    $receipt.sessions_tab = $Evidence.sessions_tab
                    if ($null -ne $Evidence.hresult) { $receipt.hresult = [int]$Evidence.hresult }
                    $receipt.state = switch ($Evidence.root) {
                        'NOT_OBSERVED' { 'OBSERVER_FAILED' }
                        'UNAVAILABLE' { 'ROOT_UNAVAILABLE' }
                        'IDENTITY_MISMATCH' { 'ROOT_IDENTITY_MISMATCH' }
                        'EXACT' {
                            if ($Evidence.peer_search -ceq 'NODE_LIMIT') { 'OBSERVER_NODE_LIMIT' }
                            elseif ($Evidence.peer_search -cne 'COMPLETE') { 'OBSERVER_FAILED' }
                            elseif ($Evidence.root_tabs -and $Evidence.sessions_tab) { 'PASS' }
                            else { 'PEER_UNAVAILABLE' }
                        }
                    }
                }
            }
        }
    }

    return [pscustomobject]$receipt
}

# The hosted diagnostic caller dot-sources this file and supplies the Process
# returned by its own disposable launch.
# The observer has a separate process deadline even if a UIA provider call never returns.
function Invoke-UiaRootObservation {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)][Diagnostics.Process]$Process,
        [ValidateRange(500,10000)][int]$TimeoutMilliseconds = 8000
    )

    if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or
        $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:GITHUB_REPOSITORY -ne 'SemperSupra/suprachat' -or
        [Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        throw 'DISPOSABLE_PUBLIC_WINDOWS_RUNNER_REQUIRED'
    }

    $producer = 'UNAVAILABLE'
    $window = 'NOT_OBSERVED'
    $observer = 'NOT_RUN'
    $evidence = $null
    $worker = $null
    try {
        # Preserve the process handle across sampling to distinguish exit from PID reuse.
        $null = $Process.Handle
        if ($Process.WaitForExit(0)) {
            return ConvertTo-UiaRootObservationReceipt -Producer EXITED -Window $window -Observer $observer
        }
        $producer = 'ALIVE'

        if (-not ('SupraChat.Diagnostics.UiaWindow' -as [type])) {
            Add-Type -ErrorAction Stop -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace SupraChat.Diagnostics
{
    public static class UiaWindow
    {
        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    }
}
'@
        }

        $Process.Refresh()
        $handle = $Process.MainWindowHandle
        $window = 'UNAVAILABLE'
        if ($handle -ne [IntPtr]::Zero) {
            [uint32]$owner = 0
            $thread = [SupraChat.Diagnostics.UiaWindow]::GetWindowThreadProcessId($handle, [ref]$owner)
            if ($thread -ne 0) {
                $window = 'UNOWNED'
                if ($owner -eq $Process.Id -and $Process.SessionId -eq [Diagnostics.Process]::GetCurrentProcess().SessionId) {
                    $window = 'OWNED'
                    $observer = 'FAILED'
                    $start = [Diagnostics.ProcessStartInfo]::new()
                    $start.FileName = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
                    $workerPath = Join-Path $PSScriptRoot 'Read-UiaRootObservation.ps1'
                    $start.Arguments = '-NoLogo -NoProfile -NonInteractive -MTA -File "{0}" -TargetProcessId {1} -WindowHandle {2}' -f
                        $workerPath, $Process.Id, $handle.ToInt64()
                    $start.UseShellExecute = $false
                    $start.CreateNoWindow = $true
                    $start.RedirectStandardOutput = $true
                    $start.RedirectStandardError = $true
                    $clock = [Diagnostics.Stopwatch]::StartNew()
                    $worker = [Diagnostics.Process]::Start($start)

                    # The observer emits a single compact JSON line. Drain stderr without exporting it.
                    $stdout = $worker.StandardOutput.ReadLineAsync()
                    $worker.BeginErrorReadLine()
                    $remaining = [Math]::Max(0, $TimeoutMilliseconds - [int]$clock.ElapsedMilliseconds)
                    if ($worker.WaitForExit($remaining)) {
                        $remaining = [Math]::Max(0, $TimeoutMilliseconds - [int]$clock.ElapsedMilliseconds)
                        if ($stdout.Wait($remaining)) {
                            $line = $stdout.GetAwaiter().GetResult()
                            if ($worker.ExitCode -eq 0 -and $null -ne $line -and $line.Length -le 256 -and
                                $line.StartsWith('{') -and $line.EndsWith('}')) {
                                $evidence = ConvertFrom-Json -InputObject $line -ErrorAction Stop
                                $observer = 'COMPLETED'
                            }
                        }
                        else { $observer = 'TIMED_OUT' }
                    }
                    else { $observer = 'TIMED_OUT' }

                    $window = 'NOT_OBSERVED'
                    $Process.Refresh()
                    $after = $Process.MainWindowHandle
                    $afterThread = [SupraChat.Diagnostics.UiaWindow]::GetWindowThreadProcessId($after, [ref]$owner)
                    if ($after -eq $handle -and $afterThread -eq $thread -and $owner -eq $Process.Id) {
                        $window = 'OWNED'
                    }
                    else { $window = 'CHANGED' }
                }
            }
        }
    }
    catch {
        # Exception messages and paths can contain environmental data.
        if ($observer -ne 'NOT_RUN') { $observer = 'FAILED' }
    }
    finally {
        if ($null -ne $worker) {
            try {
                if (!$worker.HasExited) {
                    $worker.Kill()
                    if (!$worker.WaitForExit(1000)) { $observer = 'FAILED' }
                }
            }
            catch {
                # The worker may exit naturally between HasExited and Kill.
                try { if (!$worker.HasExited) { $observer = 'FAILED' } }
                catch { $observer = 'FAILED' }
            }
            finally { $worker.Dispose() }
        }
        try {
            if ($Process.WaitForExit(0)) { $producer = 'EXITED' }
        }
        catch { $producer = 'UNAVAILABLE' }
    }

    return ConvertTo-UiaRootObservationReceipt -Producer $producer -Window $window -Observer $observer -Evidence $evidence
}
