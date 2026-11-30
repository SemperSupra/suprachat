#requires -Version 5.1
<#
Fixed-category launch receipt, independent of raw stdout/stderr or exception text.
Never grants release/UIA admission and never exports local paths or secrets.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][bool]$ProcessAlive,
    [Parameter(Mandatory=$true)][bool]$WindowHandleObserved,
    [Parameter(Mandatory=$true)][bool]$WindowResponding,
    [string]$StartupLog,
    [string]$StdoutLog,
    [string]$StderrLog
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$parser = Join-Path $PSScriptRoot 'Get-RedactedUiaFailureReceipt.ps1'
$fixed = & $parser -StartupLog $StartupLog -StdoutLog $StdoutLog -StderrLog $StderrLog |
    ConvertFrom-Json
if ($fixed.schema -ne 'suprachat-redacted-uia-startup-observation/v3') {
    throw 'GUI_LAUNCH_STARTUP_RECEIPT_SCHEMA_INVALID'
}
$disposition = if (-not $ProcessAlive) { 'PROCESS_EXITED' }
    elseif (-not $WindowHandleObserved) { 'WINDOW_NOT_OBSERVED' }
    elseif (-not $WindowResponding) { 'WINDOW_UNRESPONSIVE' }
    else { 'RESPONSIVE_WINDOW_OBSERVED' }

[ordered]@{
    schema = 'suprachat-redacted-gui-launch-disposition/v1'
    evidence_class = 'CI_SYMPTOM_ONLY'
    disposition = $disposition
    process_alive = [bool]$ProcessAlive
    main_window_handle_observed = [bool]$WindowHandleObserved
    window_responding_observed = [bool]($WindowHandleObserved -and $WindowResponding)
    startup_log_present = [bool]$fixed.startup_log_present
    startup_log_oversized = [bool]$fixed.startup_log_oversized
    fatal_startup_exception_marker_observed = [bool]$fixed.fatal_startup_exception_marker_observed
    exception_category_observed = [string]$fixed.exception_category_observed
    last_pre_fatal_lifecycle_stage = [string]$fixed.last_pre_fatal_lifecycle_stage
    root_cause = 'UNKNOWN'
    native_uia_passed = $false
    product_release_qualified = $false
    privileged_capture_performed = $false
    credential_or_raw_log_exported = $false
    failed_qualification_gate_waived = $false
} | ConvertTo-Json -Depth 3 -Compress
