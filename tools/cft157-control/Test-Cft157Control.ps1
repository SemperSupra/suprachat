param([Parameter(Mandatory = $true)][string]$Archive,
      [Parameter(Mandatory = $true)][string]$ReceiptPath,
      [string]$DotNet = 'dotnet')
$ErrorActionPreference = 'Stop'
$controlRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$controlAssembly = Join-Path $controlRoot 'SupraChat.FullChromeControl/bin/Release/net10.0-windows/SupraChat.FullChromeControl.dll'
$controlReceipt = [IO.Path]::GetFullPath($ReceiptPath)
$controlHostReceipt = $controlReceipt + '.host.json'
if ((Test-Path -LiteralPath $controlReceipt) -or (Test-Path -LiteralPath $controlHostReceipt)) {
    throw 'Use fresh full-Chrome receipt paths.'
}
$controlProcess = $null
$controlOutcome = 'HOST_SETUP_FAILED'
$controlExited = $false
$controlForced = $false
$controlExitCode = $null
try {
    if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted') {
        $controlOutcome = 'HOSTED_RUNNER_REQUIRED'
        throw 'This fixture requires the disposable hosted CI runner.'
    }
    # Only exact SHA-256-verified Chrome for Testing assets in this owned CI
    # directory are allowed. Installed Chrome is not the experimental target.
    $pairRoot = Join-Path $env:RUNNER_TEMP 'SupraChat-CfT157-Verified'
    $controlBrowser = Join-Path $pairRoot 'chrome-win64/chrome.exe'
    $controlDriver = Join-Path $pairRoot 'chromedriver-win64/chromedriver.exe'
    if (!(Test-Path -LiteralPath $controlBrowser) -or !(Test-Path -LiteralPath $controlDriver)) {
        $controlOutcome = 'HOSTED_BROWSER_OR_DRIVER_UNAVAILABLE'
        throw 'The hosted Chrome pair is unavailable.'
    }
    $controlStart = [Diagnostics.ProcessStartInfo]::new((Get-Command $DotNet -ErrorAction Stop).Source)
    $controlStart.UseShellExecute = $false
    $controlStart.RedirectStandardOutput = $true
    $controlStart.RedirectStandardError = $true
    $controlStart.CreateNoWindow = $true
    foreach ($controlArgument in @($controlAssembly, '--archive', [IO.Path]::GetFullPath($Archive),
            '--chrome', $controlBrowser, '--driver', $controlDriver, '--receipt', $controlReceipt)) {
        $controlStart.ArgumentList.Add($controlArgument)
    }
    $controlOutcome = 'START_FAILED'
    $controlProcess = [Diagnostics.Process]::Start($controlStart)
    # Drain vendor/browser output without exporting raw messages, paths, or
    # debugging endpoints. The child writes categorical checkpoint receipts.
    $controlProcess.BeginOutputReadLine()
    $controlProcess.BeginErrorReadLine()
    if (!$controlProcess.WaitForExit(240000)) {
        $controlOutcome = 'WATCHDOG_TIMEOUT'
        $controlForced = $true
        try { $controlProcess.Kill($true) } catch { }
        $controlExited = $controlProcess.WaitForExit(10000)
    }
    else {
        $controlExited = $true
        $controlExitCode = $controlProcess.ExitCode
        $controlOutcome = if ($controlExitCode -eq 0) { 'CHILD_COMPLETED' } else { 'CHILD_FAILED' }
    }
}
catch {
    # Only the fixed outcome crosses this boundary. No raw exception message.
}
finally {
    if ($controlProcess) {
        try {
            if (!$controlProcess.HasExited) {
                $controlForced = $true
                $controlProcess.Kill($true)
                $controlExited = $controlProcess.WaitForExit(10000)
            }
        } catch { $controlOutcome = 'OWNED_PROCESS_STOP_UNCONFIRMED' }
        $controlProcess.Dispose()
    }
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($controlReceipt)) | Out-Null
    [ordered]@{
        schema = 'suprachat-cft157-experimental-host/v1'
        outcome = $controlOutcome
        child_exit_observed = $controlExited
        child_exit_code = $controlExitCode
        forced_termination = $controlForced
        child_receipt_present = (Test-Path -LiteralPath $controlReceipt)
        cleanup_inferred_from_host_exit = $false
        production_admitted = $false
    } | ConvertTo-Json | Set-Content -LiteralPath $controlHostReceipt -Encoding utf8
}
if ($controlOutcome -ne 'CHILD_COMPLETED') { throw ('CfT157 experimental control did not pass; outcome=' + $controlOutcome) }
Write-Output 'CfT157 experimental child completed; validate the bounded receipt independently.'
