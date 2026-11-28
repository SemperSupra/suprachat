param([string]$DotNet = 'dotnet', [Parameter(Mandatory = $true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$oraclePhaseTokens = @(
    'startup', 'environment-override-refused', 'playwright-fixture-create', 'playwright-create',
    'playwright-launch', 'playwright-context-create', 'playwright-page-create', 'playwright-cdp-create',
    'playwright-observe', 'playwright-enable', 'playwright-navigate', 'playwright-fixture-wait',
    'playwright-settle', 'playwright-context-cleanup', 'playwright-browser-cleanup',
    'playwright-driver-cleanup', 'playwright-fixture-cleanup', 'webview2-host-create',
    'webview2-host-run', 'webview2-fixture-create', 'webview2-environment-create',
    'webview2-controller-create', 'webview2-observe', 'webview2-enable', 'webview2-navigate',
    'webview2-fixture-wait', 'webview2-settle', 'webview2-fixture-cleanup', 'webview2-form-close',
    'webview2-host-stopped', 'webview2-view-cleanup', 'webview2-form-cleanup',
    'receipt-write', 'receipt-written', 'caught-error', 'process-exit'
)
function Write-OracleProgress([string]$Path, [string]$Engine) {
    $lastPhase = 'unavailable'
    $lastElapsed = [long]-1
    try {
        $progressStream = [IO.FileStream]::new($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        try {
            # The owned oracle writes fewer than 64 small records. Never relay raw
            # child output, unknown tokens, or a partial record from a killed child.
            if ($progressStream.Length -le 16384) {
                $progressReader = [IO.StreamReader]::new($progressStream)
                try {
                    for ($progressIndex = 0; $progressIndex -lt 64 -and !$progressReader.EndOfStream; $progressIndex++) {
                        $progress = $progressReader.ReadLine() | ConvertFrom-Json -ErrorAction Stop
                        if ($progress.engine -cne $Engine -or $oraclePhaseTokens -cnotcontains $progress.phase -or
                            ($progress.elapsed_ms -isnot [long] -and $progress.elapsed_ms -isnot [int]) -or
                            $progress.elapsed_ms -lt 0 -or $progress.elapsed_ms -lt $lastElapsed) { break }
                        $lastPhase = $progress.phase
                        $lastElapsed = $progress.elapsed_ms
                        [Console]::WriteLine(('Oracle progress engine={0} phase={1} elapsed_ms={2}' -f $Engine, $lastPhase, $lastElapsed))
                    }
                }
                finally { $progressReader.Dispose() }
            }
        }
        finally { $progressStream.Dispose() }
    }
    catch { # Progress is best effort; the process outcome and fixed deadline remain authoritative.
    }
    [pscustomobject]@{ phase = $lastPhase; elapsed_ms = $lastElapsed }
}
$oracleRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$oracleAssembly = Join-Path $oracleRoot 'SupraChat.WebViewOracle/bin/Release/net10.0-windows/SupraChat.WebViewOracle.dll'
$oracleOutput = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($oracleOutput) | Out-Null
$oracleReceipts = @()
foreach ($oracleEngine in @('playwright','webview2')) {
    $oracleReceipt = Join-Path $oracleOutput ($oracleEngine + '.json')
    if (Test-Path -LiteralPath $oracleReceipt) { throw 'Use fresh oracle receipt paths.' }
    $oracleProgressPath = $oracleReceipt + '.progress.jsonl'
    if (Test-Path -LiteralPath $oracleProgressPath) { throw 'Use fresh oracle progress paths.' }
    $oracleStart = [Diagnostics.ProcessStartInfo]::new()
    $oracleStart.FileName = (Get-Command $DotNet -ErrorAction Stop).Source
    $oracleStart.UseShellExecute = $false
    $oracleStart.RedirectStandardOutput = $true
    $oracleStart.RedirectStandardError = $true
    $oracleStart.CreateNoWindow = $true
    $oracleStart.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $oracleStart.ArgumentList.Add($oracleAssembly)
    $oracleStart.ArgumentList.Add('--engine')
    $oracleStart.ArgumentList.Add($oracleEngine)
    $oracleStart.ArgumentList.Add('--receipt')
    $oracleStart.ArgumentList.Add($oracleReceipt)
    $oracleProcess = [Diagnostics.Process]::Start($oracleStart)
    try {
        # Drain dependency output without exporting it or allowing pipe backpressure.
        $oracleProcess.BeginOutputReadLine()
        $oracleProcess.BeginErrorReadLine()
        $oracleExited = $oracleProcess.WaitForExit(35000)
        if (!$oracleExited) {
            try { $oracleProcess.Kill($true) }
            catch { # A concurrent child exit must not replace the timeout diagnostic.
            }
        }
        $oracleProgress = Write-OracleProgress -Path $oracleProgressPath -Engine $oracleEngine
        if (!$oracleExited) {
            $oracleReceiptExists = Test-Path -LiteralPath $oracleReceipt
            throw ('Independent browser oracle timed out; engine={0}; last_phase={1}; receipt_exists={2}.' -f
                $oracleEngine, $oracleProgress.phase, $oracleReceiptExists.ToString().ToLowerInvariant())
        }
        $oracleJson = [IO.File]::ReadAllText($oracleReceipt)
        foreach ($oracleForbidden in @('synthetic-private-sentinel-51', 'http://', 'https://', 'Bearer ', 'Cookie:', 'Authorization:')) {
            if ($oracleJson.Contains($oracleForbidden)) { throw 'Independent oracle receipt privacy check failed.' }
        }
        $oracleDoc = $oracleJson | ConvertFrom-Json
        $expectedEngine = if ($oracleEngine -ceq 'playwright') { 'playwright-chromium' } else { 'microsoft-webview2' }
        if ($oracleDoc.schema -cne 'suprachat-independent-browser-oracle/v1' -or
            $oracleDoc.engine -cne $expectedEngine -or $oracleDoc.fixture -cne 'SYNTHETIC_LOOPBACK_ONLY' -or
            $oracleDoc.raw_payload_exported -isnot [bool] -or $oracleDoc.raw_payload_exported -or
            $oracleDoc.production_admitted -isnot [bool] -or $oracleDoc.production_admitted) {
            throw 'Independent browser oracle scope contract refused.'
        }
        if ($oracleProcess.ExitCode -ne 0 -or !$oracleDoc.passed -or !$oracleDoc.fixture_complete -or $oracleDoc.production_admitted) {
            throw ('Independent browser oracle failed in phase ' + $oracleDoc.phase)
        }
        if (($oracleDoc.counts.'loadingFinished:stream' + $oracleDoc.counts.'loadingFailed:stream') -ne 1) {
            throw 'Independent oracle did not observe exactly one terminal stream event.'
        }
        $oracleReceipts += $oracleDoc
    }
    finally { $oracleProcess.Dispose() }
}
$comparison = [ordered]@{
    schema = 'suprachat-browser-comparison/v1'
    passed = $true
    same_synthetic_fixture = $true
    playwright_stream_finished = ($oracleReceipts[0].counts.'loadingFinished:stream' -eq 1)
    webview2_stream_finished = ($oracleReceipts[1].counts.'loadingFinished:stream' -eq 1)
    webview2_stream_aborted = ($oracleReceipts[1].counts.'aborted:stream' -eq 1)
    versions = @($oracleReceipts.runtime_version)
    cause_established = $false
    production_admitted = $false
} | ConvertTo-Json
$comparisonStream = [IO.FileStream]::new((Join-Path $oracleOutput 'comparison.json'),
    [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
$comparisonWriter = [IO.StreamWriter]::new($comparisonStream)
try { $comparisonWriter.Write($comparison) } finally { $comparisonWriter.Dispose() }
'Independent Playwright / Microsoft-only WebView2 comparison PASS (synthetic observation only).'
