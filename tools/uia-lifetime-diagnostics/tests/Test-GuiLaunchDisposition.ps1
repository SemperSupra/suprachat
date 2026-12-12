#requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$helper = Join-Path (Split-Path -Parent $PSScriptRoot) 'Get-GuiLaunchDisposition.ps1'
$temp = Join-Path ([IO.Path]::GetTempPath()) ('suprachat-r66-launch-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp -Force | Out-Null
try {
    $startup = Join-Path $temp 'startup.log'
    $stdout = Join-Path $temp 'stdout.log'
    $stderr = Join-Path $temp 'stderr.log'
    $stamp = '2026-11-29T16:20:00.0000000+00:00 '
    @(
      ($stamp + 'managed-main-entered framework=10 os=synthetic'),
      ($stamp + 'lifecycle-stage=MainWindowAssigned'),
      ($stamp + 'fatal-startup-exception'),
      ($stamp + 'fatal-exception-kind=INVALID_OPERATION'),
      ($stamp + 'PRIVATE-DO-NOT-EMIT-SECRET')
    ) | Set-Content -LiteralPath $startup -Encoding UTF8
    'PRIVATE-STDOUT-SECRET' | Set-Content -LiteralPath $stdout -Encoding UTF8
    'PRIVATE-STDERR-SECRET' | Set-Content -LiteralPath $stderr -Encoding UTF8
    $cases = @(
      @{ alive=$false; window=$false; responding=$false; expected='PROCESS_EXITED' },
      @{ alive=$true; window=$false; responding=$false; expected='WINDOW_NOT_OBSERVED' },
      @{ alive=$true; window=$true; responding=$false; expected='WINDOW_UNRESPONSIVE' },
      @{ alive=$true; window=$true; responding=$true; expected='RESPONSIVE_WINDOW_OBSERVED' }
    )
    foreach($case in $cases) {
        $raw = & $helper -ProcessAlive ([bool]$case.alive) -WindowHandleObserved ([bool]$case.window) -WindowResponding ([bool]$case.responding) -StartupLog $startup -StdoutLog $stdout -StderrLog $stderr
        $receipt = $raw | ConvertFrom-Json
        if ($receipt.schema -ne 'suprachat-redacted-gui-launch-disposition/v1' -or
            $receipt.disposition -cne $case.expected -or
            $receipt.root_cause -ne 'UNKNOWN' -or
            $receipt.exception_category_observed -ne 'INVALID_OPERATION' -or
            -not $receipt.fatal_startup_exception_marker_observed -or
            -not $receipt.startup_log_present -or
            $receipt.native_uia_passed -or $receipt.product_release_qualified -or
            $receipt.credential_or_raw_log_exported -or
            $receipt.failed_qualification_gate_waived) {
            throw 'GUI_LAUNCH_FIXED_RECEIPT_CONTRACT_FAILED'
        }
        foreach ($secret in @('PRIVATE-DO-NOT-EMIT','PRIVATE-STDOUT','PRIVATE-STDERR')) {
            if ($raw.Contains($secret)) { throw 'GUI_LAUNCH_RAW_SECRET_LEAKED' }
        }
    }
    $missing = (& $helper -ProcessAlive $true -WindowHandleObserved $false -WindowResponding $false -StartupLog (Join-Path $temp 'missing') | ConvertFrom-Json)
    if ($missing.startup_log_present -or $missing.fatal_startup_exception_marker_observed -or
        $missing.exception_category_observed -ne 'UNAVAILABLE' -or
        $missing.disposition -ne 'WINDOW_NOT_OBSERVED') {
        throw 'GUI_LAUNCH_MISSING_LOG_ATTRIBUTION_FABRICATED'
    }
    Write-Output '{"schema":"suprachat-r66-gui-launch-disposition-test/v1","result":"PASS","synthetic_only":true,"raw_log_exported":false,"product_release_qualified":false}'
}
finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
