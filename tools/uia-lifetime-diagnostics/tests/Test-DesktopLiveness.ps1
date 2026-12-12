#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Fixture,
    [Parameter(Mandatory)][string]$ReceiptPath
)
$ErrorActionPreference = 'Stop'
$observe = Join-Path (Split-Path -Parent $PSScriptRoot) 'Measure-SupraChatDesktopLiveness.ps1'
$root = [IO.Directory]::CreateTempSubdirectory('suprachat-liveness-')
$child = $null
try {
    $start = [Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $Fixture).Path)
    $start.UseShellExecute = $false
    $start.ArgumentList.Add($root.FullName)
    $child = [Diagnostics.Process]::Start($start)
    $samples = Join-Path $root.FullName 'samples.txt'
    function Wait-Renderer([string]$renderer) {
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        do {
            $receipt = & $observe -Process $child -SampleFile $samples -WindowMilliseconds 2200 | ConvertFrom-Json
            if ($receipt.status -ceq 'DISPATCHER_ADVANCING' -and $receipt.renderer_sample_fresh -and
                $receipt.last_renderer_observation -ceq $renderer) { return $receipt }
        } while ($deadline.Elapsed.TotalSeconds -lt 14 -and !$child.HasExited)
        throw 'DISPATCHER_OR_RENDERER_EVIDENCE_MISSING'
    }

    $healthy = Wait-Renderer 'NavigationSucceeded'
    $cached = & $observe -Process $child -SampleFile $samples -WindowMilliseconds 1200 | ConvertFrom-Json
    if ($cached.status -cne 'DISPATCHER_ADVANCING' -or !$cached.renderer_sample_fresh -or
        !$cached.renderer_event_time_observed -or $cached.renderer_event_fresh) {
        throw 'CACHED_RENDERER_EVENT_MISCLASSIFIED'
    }
    $foreign = Join-Path $root.FullName 'foreign.txt'
    @("suprachat-desktop-liveness/v1 $($child.Id) 1", '1 1 1 NavigationSucceeded') | Set-Content -LiteralPath $foreign
    $wrongProcess = & $observe -Process $child -SampleFile $foreign -WindowMilliseconds 1000 | ConvertFrom-Json
    if ($wrongProcess.status -cne 'UNOBSERVED' -or $wrongProcess.renderer_sample_fresh) {
        throw 'FOREIGN_PROCESS_SAMPLE_ACCEPTED'
    }
    $stale = Join-Path $root.FullName 'stale.txt'
    $header = "suprachat-desktop-liveness/v1 $($child.Id) $($child.StartTime.ToUniversalTime().Ticks)"
    [IO.File]::WriteAllText($stale, "$header`n1 1 1 NavigationSucceeded`n2 1 PRIVATE-TRAILING-FRAGMENT")
    $stalledProducer = & $observe -Process $child -SampleFile $stale -WindowMilliseconds 1000 | ConvertFrom-Json
    if ($stalledProducer.status -cne 'PRODUCER_NOT_ADVANCING' -or
        $stalledProducer.renderer_sample_fresh -or $stalledProducer.renderer_event_time_observed -or
        $stalledProducer.renderer_event_fresh -or $stalledProducer.last_renderer_observation -cne 'NavigationSucceeded') {
        throw 'STALE_PRODUCER_MISCLASSIFIED'
    }
    $impossible = Join-Path $root.FullName 'impossible.txt'
    $v2Header = "suprachat-desktop-liveness/v2 $($child.Id) $($child.StartTime.ToUniversalTime().Ticks)"
    [IO.File]::WriteAllText($impossible, "$v2Header`n1 1 1 2 NavigationSucceeded`n")
    $invalidTime = & $observe -Process $child -SampleFile $impossible -WindowMilliseconds 1000 | ConvertFrom-Json
    if ($invalidTime.status -cne 'UNOBSERVED' -or $invalidTime.renderer_event_time_observed) {
        throw 'FUTURE_RENDERER_TIME_ACCEPTED'
    }

    New-Item -ItemType File -Path (Join-Path $root.FullName 'stall') | Out-Null
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath (Join-Path $root.FullName 'stall-entered'))) {
        if ($deadline.Elapsed.TotalSeconds -gt 6 -or $child.HasExited) { throw 'STALL_FIXTURE_NOT_READY' }
        Start-Sleep -Milliseconds 50
    }
    $blocked = & $observe -Process $child -SampleFile $samples -WindowMilliseconds 1800 | ConvertFrom-Json
    if ($blocked.status -cne 'DISPATCHER_NOT_ADVANCING' -or !$blocked.process_alive -or
        $blocked.producer_delta -le 0 -or $blocked.renderer_sample_fresh) {
        Write-Output ($blocked | ConvertTo-Json -Compress)
        throw 'STALL_VANTAGE_MISMATCH'
    }
    New-Item -ItemType File -Path (Join-Path $root.FullName 'renderer-loss') | Out-Null
    New-Item -ItemType File -Path (Join-Path $root.FullName 'leave-stall') | Out-Null
    $renderer = Wait-Renderer 'RendererExited'
    if (!$renderer.renderer_event_fresh) { throw 'FRESH_RENDERER_EVENT_NOT_OBSERVED' }
    New-Item -ItemType File -Path (Join-Path $root.FullName 'exit') | Out-Null
    if (!$child.WaitForExit(6000) -or $child.ExitCode -ne 0) { throw 'FIXTURE_EXIT_NOT_OBSERVED' }
    $exited = & $observe -Process $child -SampleFile $samples | ConvertFrom-Json
    if ($exited.status -cne 'PROCESS_EXITED' -or $exited.process_alive) { throw 'EXIT_VANTAGE_MISMATCH' }
    [ordered]@{
        schema = 'suprachat-desktop-liveness-fixture/v1'
        renderer_fault_injected = $true
        owned_native_dispatcher = $true
        separate_observer_process = $true
        healthy = $healthy
        cached_renderer_event = $cached
        stale_producer = $stalledProducer
        blocked_dispatcher = $blocked
        renderer_loss_with_dispatcher_alive = $renderer
        exited_process = $exited
        foreign_sample_refused = $true
        future_renderer_time_refused = $true
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ReceiptPath -Encoding utf8
    Write-Output 'DESKTOP_LIVENESS_PASS dispatcher_stall=true renderer_state_separate=true process_exit=true foreign_sample_refused=true stale_producer_distinct=true'
} finally {
    if ($child) {
        if (!$child.HasExited) { $child.Kill(); $null = $child.WaitForExit(5000) }
        $child.Dispose()
    }
    $root.Delete($true)
}
