#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][Diagnostics.Process]$Process,
    [Parameter(Mandatory)][string]$SampleFile,
    [ValidateRange(1000, 5000)][int]$WindowMilliseconds = 1600
)

$ErrorActionPreference = 'Stop'
function Read-BoundSample([string]$expectedIdentity) {
    try {
        $stream = [IO.File]::Open($SampleFile, [IO.FileMode]::Open,
            [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        try {
            $buffer = [byte[]]::new(16385)
            $used = 0
            while ($used -lt $buffer.Length) {
                $count = $stream.Read($buffer, $used, $buffer.Length - $used)
                if ($count -eq 0) { break }
                $used += $count
            }
        } finally { $stream.Dispose() }
    } catch { return }
    if ($used -eq $buffer.Length) { return }
    $lines = [Text.Encoding]::UTF8.GetString($buffer, 0, $used) -split '\r?\n'
    if ($lines.Count -lt 3) { return }
    $hasRendererTime = $lines[0] -ceq "suprachat-desktop-liveness/v2 $expectedIdentity"
    if (!$hasRendererTime -and $lines[0] -cne "suprachat-desktop-liveness/v1 $expectedIdentity") { return }
    $rowPrefix = '^([1-9][0-9]{0,2}) (0|[1-9][0-9]{0,3}) (0|[1-9][0-9]{0,18}) '
    $rowEventTime = if ($hasRendererTime) { '(?<rendererTime>0|[1-9][0-9]{0,18}) ' } else { '' }
    $rowPattern = $rowPrefix + $rowEventTime + '(?<renderer>Unobserved|Navigating|NavigationSucceeded|NavigationFailed|BrowserExited|RendererExited|RendererUnresponsive)$'
    $producer = 0
    $dispatcher = 0
    $observedAt = 0L
    $rendererObservedAt = 0L
    for ($i = 1; $i -lt ($lines.Count - 1); $i++) {
        # A concurrent append can leave a partial last line. Only newline-terminated samples qualify.
        if ($lines[$i] -cnotmatch $rowPattern) {
            return
        }
        $nextDispatcher = [int]$Matches[2]
        $nextObservedAt = 0L
        if (![long]::TryParse($Matches[3], [ref]$nextObservedAt) -or
            [int]$Matches[1] -ne ($producer + 1) -or $producer -ge 240 -or
            $nextDispatcher -lt $dispatcher -or $nextObservedAt -lt $observedAt) {
            return
        }
        $renderer = $Matches['renderer']
        if ($hasRendererTime -and (![long]::TryParse($Matches['rendererTime'], [ref]$rendererObservedAt) -or
                $rendererObservedAt -gt $nextObservedAt -or
                (($renderer -ceq 'Unobserved') -ne ($rendererObservedAt -eq 0)))) { return }
        $producer++
        $dispatcher = $nextDispatcher
        $observedAt = $nextObservedAt
    }
    if ($observedAt -gt [Diagnostics.Stopwatch]::GetTimestamp()) { return }
    [pscustomobject]@{ Producer = $producer; Dispatcher = $dispatcher; ObservedAt = $observedAt;
        Renderer = $renderer; RendererObservedAt = $rendererObservedAt }
}

$clock = [Diagnostics.Stopwatch]::StartNew()
$first = $last = $null
$Process.Refresh()
if (!$Process.HasExited) {
    try { $identity = "$($Process.Id) $($Process.StartTime.ToUniversalTime().Ticks)" }
    catch { $identity = $null }
    if ($identity) {
        $first = Read-BoundSample $identity
        $windowStarted = [Diagnostics.Stopwatch]::GetTimestamp()
        $null = $Process.WaitForExit($WindowMilliseconds)
        $last = Read-BoundSample $identity
    }
}
$Process.Refresh()
$status = if ($Process.HasExited) { 'PROCESS_EXITED' }
    elseif (!$first -or !$last -or $last.Producer -lt $first.Producer -or $last.Dispatcher -lt $first.Dispatcher) { 'UNOBSERVED' }
    elseif ($last.Producer -eq $first.Producer -and $last.Producer -eq 240) { 'CAPTURE_COMPLETE' }
    elseif ($last.Producer -eq $first.Producer) { 'PRODUCER_NOT_ADVANCING' }
    elseif ($last.Dispatcher -eq 0) { 'DISPATCHER_UNOBSERVED' }
    elseif ($last.Dispatcher -eq $first.Dispatcher -or $last.ObservedAt -lt $windowStarted) { 'DISPATCHER_NOT_ADVANCING' }
    else { 'DISPATCHER_ADVANCING' }

[ordered]@{
    schema = 'suprachat-desktop-liveness-observation/v1'
    status = $status
    process_alive = !$Process.HasExited
    elapsed_ms = $clock.ElapsedMilliseconds
    producer_delta = if ($first -and $last) { $last.Producer - $first.Producer }
    dispatcher_delta = if ($first -and $last) { $last.Dispatcher - $first.Dispatcher }
    last_renderer_observation = if ($last) { $last.Renderer } else { 'Unobserved' }
    renderer_sample_fresh = ($status -ceq 'DISPATCHER_ADVANCING' -and $last.Renderer -cne 'Unobserved')
    renderer_event_time_observed = ($null -ne $last -and $last.RendererObservedAt -gt 0)
    renderer_event_fresh = ($status -ceq 'DISPATCHER_ADVANCING' -and $last.RendererObservedAt -gt 0 -and
        $last.RendererObservedAt -ge $windowStarted)
} | ConvertTo-Json -Compress
