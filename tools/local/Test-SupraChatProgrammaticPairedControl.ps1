#requires -Version 5.1
param(
    [string]$DotNet = 'dotnet',
    [string]$ProbeDll = (Join-Path $PSScriptRoot '../../SupraChat.WebViewProbe/bin/Release/net10.0-windows/SupraChat.WebViewProbe.dll'),
    [Parameter(Mandatory = $true)][string]$ReceiptPath
)

$ErrorActionPreference = 'Stop'
$probePath = (Resolve-Path -LiteralPath $ProbeDll).Path
$receiptFullPath = [IO.Path]::GetFullPath($ReceiptPath)
if (Test-Path -LiteralPath $receiptFullPath) { throw 'Use a fresh receipt path.' }
$launcher = (Get-Command $DotNet -ErrorAction Stop).Source
$phase = 'launch'

function Read-PairedLine($Process, [int]$TimeoutMs = 8000) {
    $pending = $Process.StandardOutput.ReadLineAsync()
    if (!$pending.Wait($TimeoutMs) -or [string]::IsNullOrWhiteSpace($pending.Result)) {
        throw 'Missing response from the paired control fixture.'
    }
    if ($pending.Result -match 'https?://|Bearer |Cookie:|witness\.txt|synthetic-private-sentinel-51') {
        throw 'Unexpected content in the paired control response.'
    }
    return ($pending.Result | ConvertFrom-Json)
}

function Invoke-PairedRequest($Process, [int]$Id, [string]$Method, [hashtable]$Parameters, [string]$ExpectedError) {
    $script:lastRequest = "$Id $Method"
    $request = @{jsonrpc = '2.0'; id = $Id; method = $Method; params = $Parameters}
    $Process.StandardInput.WriteLine(($request | ConvertTo-Json -Compress))
    $Process.StandardInput.Flush()
    $reply = Read-PairedLine $Process
    if ($reply.jsonrpc -ne '2.0' -or $reply.id -ne $Id) {
        throw "Response identity mismatch for request $Id (RPC error $($reply.error.code))."
    }
    if ($ExpectedError) {
        if ($reply.error.message -ne $ExpectedError -or $null -ne $reply.result) { throw "Expected $ExpectedError." }
    } elseif ($reply.error -or $null -eq $reply.result) { throw "Request failed for $Method." }
    return $reply.result
}

function Invoke-PairedTrial([string]$Mode, [string]$PriorAttempt) {
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = $launcher
    $start.Arguments = '"' + $probePath + '" --stdio-control'
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($start)
    $stderr = $process.StandardError.ReadToEndAsync()
    try {
        $script:phase = "$Mode-ready"
        $ready = Read-PairedLine $process 30000
        $session = $ready.params.session
        if ($ready.method -ne 'control/ready' -or $ready.params.schema -ne 'suprachat-paired-control-fixture/v1' -or
            $ready.params.scope -ne 'SYNTHETIC_LOOPBACK_ONLY' -or $session -notmatch '^[0-9a-f-]{36}$' -or
            $ready.params.methods.Count -ne 5) { throw 'Invalid fixture discovery response.' }
        $script:phase = "$Mode-admission"
        $target = @{session = $session}
        $null = Invoke-PairedRequest $process 1 'webui/activate' @{session = [guid]::NewGuid().ToString()} 'SESSION_MISMATCH'
        $null = Invoke-PairedRequest $process 2 'webui/activate' @{session = $session; url = 'https://example.invalid'} 'INVALID_PARAMS'
        $null = Invoke-PairedRequest $process 3 'terminal/run' @{session = $session; attempt = [guid]::NewGuid().ToString(); mode = $Mode} 'ATTEMPT_MISMATCH'
        $before = Invoke-PairedRequest $process 4 'terminal/read' $target
        $web = Invoke-PairedRequest $process 5 'webui/read' $target
        if ($before.state -ne 'Ready' -or $before.effect_observed -or $web.state -ne 'READY') {
            throw 'Rejected requests changed a fixture surface.'
        }

        $script:phase = "$Mode-browser"
        $web = Invoke-PairedRequest $process 6 'webui/activate' $target
        if ($web.state -ne 'ACCEPTED' -or $web.attempt -notmatch '^[0-9a-f-]{36}$') { throw 'Browser effect unverified.' }
        $attempt = $web.attempt
        $readback = Invoke-PairedRequest $process 7 'webui/read' $target
        if ($readback.attempt -ne $attempt -or $readback.state -ne 'ACCEPTED') { throw 'Browser readback mismatch.' }
        if ($PriorAttempt) {
            $null = Invoke-PairedRequest $process 8 'terminal/run' @{session = $session; attempt = $PriorAttempt; mode = $Mode} 'ATTEMPT_MISMATCH'
        }
        $script:phase = "$Mode-terminal"
        $run = @{session = $session; attempt = $attempt; mode = $Mode}
        $stop = @{session = $session; attempt = $attempt}
        $null = Invoke-PairedRequest $process 9 'terminal/run' ($run + @{command = 'unauthorized'}) 'INVALID_PARAMS'
        $null = Invoke-PairedRequest $process 10 'terminal/run' $run
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $id = 10
        do {
            $status = Invoke-PairedRequest $process (++$id) 'terminal/read' $target
            $script:terminalPhase = $status.state
            $script:terminalExitCode = $status.exit_code
            if ($status.state -in @('Failed', 'StopUnverified')) { throw "Terminal entered $($status.state)." }
            if ($Mode -eq 'complete' -and $status.state -eq 'Exited') { break }
            if ($Mode -eq 'hold' -and $status.state -eq 'Running' -and $status.effect_observed) { break }
            Start-Sleep -Milliseconds 250
        } while ($clock.ElapsedMilliseconds -lt 20000)
        if (!$status.effect_observed) { throw 'Terminal file effect unverified.' }
        if ($Mode -eq 'hold') {
            if (!$status.can_stop -or $status.state -ne 'Running') { throw 'Terminal did not reach the running phase.' }
            $null = Invoke-PairedRequest $process (++$id) 'terminal/stop' @{session = $session; attempt = [guid]::NewGuid().ToString()} 'ATTEMPT_MISMATCH'
            $requested = Invoke-PairedRequest $process (++$id) 'terminal/stop' $stop
            if ($requested.state -ne 'STOP_REQUESTED') { throw 'Missing stop request receipt.' }
            $clock.Restart()
            do {
                $status = Invoke-PairedRequest $process (++$id) 'terminal/read' $target
                $script:terminalPhase = $status.state
                $script:terminalExitCode = $status.exit_code
                if ($status.state -eq 'Stopped' -and $status.stop_verified) { break }
                Start-Sleep -Milliseconds 250
            } while ($clock.ElapsedMilliseconds -lt 10000)
            if (!$status.stop_verified -or !$status.effect_observed) { throw 'Terminal stop unverified.' }
        } elseif ($status.state -ne 'Exited' -or $status.exit_code -ne 0 -or !$status.sequence_verified) {
            throw 'Terminal completion and cross-plane ordering unverified.'
        }

        $script:phase = "$Mode-replay"
        $replay = Invoke-PairedRequest $process (++$id) 'webui/activate' $target
        if ($replay.state -ne 'REPLAY_REFUSED' -or $replay.attempt) { throw 'Browser replay applied.' }
        $null = Invoke-PairedRequest $process (++$id) 'terminal/run' $run 'TERMINAL_ATTEMPT_USED'
        $after = Invoke-PairedRequest $process (++$id) 'terminal/read' $target
        if ($after.state -ne $status.state -or !$after.effect_observed -or
            $after.sequence_verified -ne $status.sequence_verified -or $after.stop_verified -ne $status.stop_verified) {
            throw 'Replay changed the terminal observation.'
        }
        $process.StandardInput.Close()
        if (!$process.WaitForExit(8000) -or $process.ExitCode -ne 0) { throw 'Fixture did not exit cleanly.' }
        return $attempt
    } finally {
        if (!$process.HasExited) { $process.Kill(); $null = $process.WaitForExit(5000) }
        if ($stderr.IsCompleted -and $stderr.Result -match 'CONTROL_(?:FIXTURE_FAILED:[a-z]+|STARTUP_FAILED)') {
            $script:hostDiagnostic = $Matches[0]
        }
        $process.Dispose()
    }
}

$receipt = [ordered]@{
    schema = 'suprachat-programmatic-paired-control-qualification/v1'
    scope = 'SYNTHETIC_LOOPBACK_ONLY'
    assembly_sha256 = (Get-FileHash -LiteralPath $probePath -Algorithm SHA256).Hash.ToLowerInvariant()
    product_assembly_sha256 = (Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $probePath) 'SupraChat.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
    passed = $false
    phase = $phase
    terminal_completion_verified = $false
    terminal_stop_verified = $false
}
$hostDiagnostic = $null
$lastRequest = $null
$terminalPhase = $null
$terminalExitCode = $null
try {
    $firstAttempt = Invoke-PairedTrial 'complete'
    $receipt.terminal_completion_verified = $true
    $null = Invoke-PairedTrial 'hold' $firstAttempt
    $receipt.terminal_stop_verified = $true
    $receipt.passed = $true
    $phase = 'verified'
} finally {
    $receipt.phase = $phase
    $receipt.host_diagnostic = $hostDiagnostic
    $receipt.last_request = $lastRequest
    $receipt.terminal_phase = $terminalPhase
    $receipt.terminal_exit_code = $terminalExitCode
    $receipt | ConvertTo-Json | Set-Content -LiteralPath $receiptFullPath -Encoding UTF8
}
