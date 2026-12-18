#requires -Version 5.1
param(
    [string]$DotNet = 'dotnet',
    [string]$ProbeDll = (Join-Path $PSScriptRoot '../../SupraChat.WebViewProbe/bin/Release/net10.0-windows/SupraChat.WebViewProbe.dll'),
    [Parameter(Mandatory = $true)][string]$ReceiptPath,
    [string]$ProtocolCaptureDirectory
)

$ErrorActionPreference = 'Stop'
$probePath = (Resolve-Path -LiteralPath $ProbeDll).Path
$receiptFullPath = [IO.Path]::GetFullPath($ReceiptPath)
if (Test-Path -LiteralPath $receiptFullPath) { throw 'Use a fresh receipt path.' }
$launcher = (Get-Command $DotNet -ErrorAction Stop).Source
$phase = 'launch'
if ($ProtocolCaptureDirectory) {
    $ProtocolCaptureDirectory = [IO.Path]::GetFullPath($ProtocolCaptureDirectory)
    if (Test-Path -LiteralPath $ProtocolCaptureDirectory) { throw 'Use a fresh protocol capture directory.' }
    $null = [IO.Directory]::CreateDirectory($ProtocolCaptureDirectory)
}

function Find-OnlyObservation($Events, [scriptblock]$Predicate) {
    $matches = @($Events | Where-Object $Predicate)
    if ($matches.Count -ne 1) { throw 'Missing or duplicate protocol observation.' }
    return $matches[0]
}

function Test-ProtocolCapture([string]$Path, [string]$Mode, [string]$Session, [string]$Attempt) {
    $source = [IO.File]::ReadAllText($Path)
    if ($source -match 'https?://|Bearer |Cookie:|Authorization:|witness\.txt|synthetic-private-sentinel-51') {
        throw 'Unexpected content in the plaintext protocol receipt.'
    }
    $capture = $source | ConvertFrom-Json
    if ($capture.schema -ne 'suprachat-paired-plaintext-protocol/v1' -or
        $capture.scope -ne 'SYNTHETIC_LOOPBACK_ONLY' -or $capture.session -ne $Session -or
        $capture.clock -ne 'receiver_monotonic' -or $capture.tick_frequency -le 0) {
        throw 'Invalid plaintext protocol receipt.'
    }
    $events = @($capture.events)
    $previousTicks = -1
    for ($i = 0; $i -lt $events.Count; $i++) {
        if ($events[$i].sequence -ne ($i + 1) -or $events[$i].ticks -lt $previousTicks) {
            throw 'Plaintext receipt order is inconsistent.'
        }
        $previousTicks = $events[$i].ticks
    }
    $rpc = @($events | Where-Object plane -eq 'controller' | ForEach-Object {
        [pscustomobject]@{ sequence = $_.sequence; kind = $_.kind; frame = ($_.data.wire | ConvertFrom-Json) }
    })
    $click = Find-OnlyObservation $rpc { $_.kind -eq 'rpc.request' -and $_.frame.id -eq 6 -and
        $_.frame.method -eq 'webui/activate' -and $_.frame.params.session -eq $Session }
    $accepted = Find-OnlyObservation $rpc { $_.kind -eq 'rpc.reply' -and $_.frame.id -eq 6 -and
        $_.frame.result.state -eq 'ACCEPTED' -and $_.frame.result.attempt -eq $Attempt }
    $start = Find-OnlyObservation $rpc { $_.kind -eq 'rpc.request' -and $_.frame.id -eq 10 -and
        $_.frame.method -eq 'terminal/run' -and $_.frame.params.session -eq $Session -and
        $_.frame.params.attempt -eq $Attempt -and $_.frame.params.mode -eq $Mode }
    $browser = Find-OnlyObservation $events { $_.plane -eq 'webui' -and $_.kind -eq 'native.accepted' -and $_.data.attempt -eq $Attempt }
    $terminal = Find-OnlyObservation $events { $_.plane -eq 'terminal' -and $_.kind -eq 'native.launched' -and $_.data.attempt -eq $Attempt }
    $settled = Find-OnlyObservation $events { $_.plane -eq 'terminal' -and $_.kind -eq 'native.settled' -and $_.data.attempt -eq $Attempt }
    $wireAttempt = ([guid]$Attempt).ToString('N')
    $httpResponse = Find-OnlyObservation $events { $_.kind -eq 'http.response.issued' -and $_.data.status -eq 200 -and $_.data.body -ceq $wireAttempt }
    $httpRequest = Find-OnlyObservation $events { $_.kind -eq 'http.request' -and $_.data.transaction -eq $httpResponse.data.transaction -and
        $_.data.method -eq 'POST' -and $_.data.route -eq 'paired-action' -and $_.data.body -ceq 'paired-action/v1' }
    $stdout = Find-OnlyObservation $events { $_.kind -eq 'stdout.line' -and $_.data.attempt -eq $Attempt -and
        $_.data.body -ceq "PAIRED_WITNESS:$wireAttempt" }
    $file = Find-OnlyObservation $events { $_.kind -eq 'file.readback' -and $_.data.attempt -eq $Attempt -and $_.data.body -ceq $wireAttempt }
    $replay = Find-OnlyObservation $events { $_.kind -eq 'http.response.issued' -and $_.data.status -eq 409 }
    if ($click.sequence -ge $httpRequest.sequence -or $httpRequest.sequence -ge $httpResponse.sequence -or
        $httpResponse.sequence -ge $browser.sequence -or $browser.sequence -ge $accepted.sequence -or
        $accepted.sequence -ge $start.sequence -or $start.sequence -ge $terminal.sequence -or
        $terminal.sequence -ge $stdout.sequence -or $terminal.sequence -ge $file.sequence -or
        $stdout.sequence -ge $settled.sequence -or $file.sequence -ge $settled.sequence -or $settled.sequence -ge $replay.sequence -or
        $browser.data.turn -ne $terminal.data.turn -or $browser.data.native_run -ne $terminal.data.native_run -or
        $terminal.data.native_run -ne $settled.data.native_run -or $terminal.data.native_stream -ne $settled.data.native_stream -or
        $browser.data.native_stream -eq $terminal.data.native_stream -or
        $browser.data.native_completion_sequence -ge $terminal.data.native_sequence -or
        $terminal.data.native_sequence -ge $settled.data.native_sequence) { throw 'Cross-plane plaintext link or order was unverified.' }
    if ($Mode -eq 'complete') {
        if ($settled.data.phase -ne 'Exited' -or $settled.data.exit_code -ne 0) { throw 'Expected clean terminal exit.' }
    } else {
        $stop = Find-OnlyObservation $rpc { $_.kind -eq 'rpc.request' -and $_.frame.method -eq 'terminal/stop' -and
            $_.frame.params.session -eq $Session -and $_.frame.params.attempt -eq $Attempt }
        $stopReply = Find-OnlyObservation $rpc { $_.kind -eq 'rpc.reply' -and $_.frame.id -eq $stop.frame.id -and
            $_.frame.result.state -eq 'STOP_REQUESTED' }
        if ($settled.data.phase -ne 'ScopeStopped' -or $terminal.sequence -ge $stop.sequence -or
            $stop.sequence -ge $stopReply.sequence -or $stopReply.sequence -ge $settled.sequence) {
            throw 'Stop request and verification were not linked.'
        }
    }
}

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
    if ($ProtocolCaptureDirectory) {
        $protocolPath = Join-Path $ProtocolCaptureDirectory "$Mode.json"
        $start.Arguments += ' --protocol-receipt "' + $protocolPath + '"'
    }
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
                if ($status.state -eq 'ScopeStopped' -and $status.stop_verified) { break }
                Start-Sleep -Milliseconds 250
            } while ($clock.ElapsedMilliseconds -lt 10000)
            if ($status.state -ne 'ScopeStopped' -or !$status.local_exit_after_stop_observed -or
                !$status.stop_verified -or !$status.effect_observed) {
                throw 'Expected an empty terminal job, shell exit, and output drainage.'
            }
        } elseif ($status.state -ne 'Exited' -or $status.exit_code -ne 0 -or !$status.sequence_verified) {
            throw 'Terminal completion and cross-plane ordering unverified.'
        }

        $script:phase = "$Mode-replay"
        $replay = Invoke-PairedRequest $process (++$id) 'webui/activate' $target
        if ($replay.state -ne 'REPLAY_REFUSED' -or $replay.attempt) { throw 'Browser replay applied.' }
        $null = Invoke-PairedRequest $process (++$id) 'terminal/run' $run 'TERMINAL_ATTEMPT_USED'
        $after = Invoke-PairedRequest $process (++$id) 'terminal/read' $target
        if ($after.state -ne $status.state -or !$after.effect_observed -or
            $after.sequence_verified -ne $status.sequence_verified -or $after.stop_verified -ne $status.stop_verified -or
            $after.local_exit_after_stop_observed -ne $status.local_exit_after_stop_observed) {
            throw 'Replay changed the terminal observation.'
        }
        $process.StandardInput.Close()
        if (!$process.WaitForExit(8000) -or $process.ExitCode -ne 0) { throw 'Fixture did not exit cleanly.' }
        if ($ProtocolCaptureDirectory) {
            $script:phase = "$Mode-plaintext"
            Test-ProtocolCapture $protocolPath $Mode $session $attempt
        }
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
    terminal_local_exit_after_stop_observed = $false
    plaintext_protocol_verified = $false
}
$hostDiagnostic = $null
$lastRequest = $null
$terminalPhase = $null
$terminalExitCode = $null
try {
    $firstAttempt = Invoke-PairedTrial 'complete'
    $receipt.terminal_completion_verified = $true
    $null = Invoke-PairedTrial 'hold' $firstAttempt
    $receipt.terminal_local_exit_after_stop_observed = $true
    $receipt.terminal_stop_verified = $true
    $receipt.plaintext_protocol_verified = [bool]$ProtocolCaptureDirectory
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
