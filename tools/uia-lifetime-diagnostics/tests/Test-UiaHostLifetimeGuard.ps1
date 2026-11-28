#requires -Version 5.1
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path (Split-Path -Parent $PSScriptRoot) 'Assert-UiaHostAlive.ps1')
$checks = 0
function New-ObservedProcess([bool]$Exited, [int]$Code = 70) {
    $process = [pscustomobject]@{ HasExited = $Exited; ExitCode = $Code; RefreshCalls = 0 }
    $process | Add-Member ScriptMethod Refresh { $this.RefreshCalls++ }
    return $process
}
function Require-Failure($Process, [string]$Phase, [string]$Expected) {
    $observed = $null
    try { Assert-UiaHostAlive -Process $Process -Phase $Phase }
    catch { $observed = $_.Exception.Message }
    if ($observed -cne $Expected) { throw 'LIFETIME_GUARD_NEGATIVE_FAILED' }
    $script:checks++
}
$expected = [ordered]@{
    RootSearch = 'UIA_HOST_PROCESS_EXITED_BEFORE_ROOT'
    RootBoundary = 'UIA_HOST_PROCESS_EXITED_BEFORE_ROOT'
    InitialTree = 'UIA_HOST_PROCESS_EXITED_DURING_INITIAL_TREE'
    InitialPeerRead = 'UIA_HOST_PROCESS_EXITED_DURING_INITIAL_TREE'
    PeerBoundary = 'UIA_HOST_PROCESS_EXITED_BEFORE_SEMANTIC_PEERS'
    SemanticPeers = 'UIA_HOST_PROCESS_EXITED_BEFORE_SEMANTIC_PEERS'
    FinalReceipt = 'UIA_HOST_PROCESS_EXITED_BEFORE_FINAL_RECEIPT'
}
foreach ($phase in $expected.Keys) {
    $alive = New-ObservedProcess $false
    Assert-UiaHostAlive -Process $alive -Phase $phase
    if ($alive.RefreshCalls -ne 1) { throw 'LIFETIME_GUARD_DID_NOT_REFRESH' }
    $checks++
    foreach ($code in @(0,70)) {
        $dead = New-ObservedProcess $true $code
        Require-Failure $dead $phase $expected[$phase]
        if ($dead.RefreshCalls -ne 1) { throw 'LIFETIME_GUARD_DID_NOT_REFRESH_DEAD' }
    }
}
# A stale cached live value must not be used after Refresh reports termination.
$stale = New-ObservedProcess $false
$stale | Add-Member ScriptMethod Refresh { $this.HasExited = $true } -Force
Require-Failure $stale RootBoundary 'UIA_HOST_PROCESS_EXITED_BEFORE_ROOT'
$stale = New-ObservedProcess $false
$stale | Add-Member ScriptMethod Refresh { $this.HasExited = $true } -Force
Require-Failure $stale PeerBoundary 'UIA_HOST_PROCESS_EXITED_BEFORE_SEMANTIC_PEERS'
$stale = New-ObservedProcess $false
$stale | Add-Member ScriptMethod Refresh { $this.HasExited = $true } -Force
Require-Failure $stale FinalReceipt 'UIA_HOST_PROCESS_EXITED_BEFORE_FINAL_RECEIPT'
$unreadable = New-ObservedProcess $false
$unreadable | Add-Member ScriptMethod Refresh { throw 'untrusted detail' } -Force
Require-Failure $unreadable RootSearch 'UIA_HOST_LIFETIME_UNAVAILABLE'
Require-Failure $null RootSearch 'UIA_HOST_LIFETIME_UNAVAILABLE'
# Real process witness, without launching the product or a child.
$current = Get-Process -Id $PID
Assert-UiaHostAlive -Process $current -Phase FinalReceipt
$checks++
# Exact signed HRESULT policy. No E_UNEXPECTED or generic failures are retryable.
$rpcChecks = 0
foreach ($code in @(-2147418111,-2147417846)) {
    if (-not (Test-UiaTransientRpcHResult -HResult $code)) { throw 'TRANSIENT_RPC_REFUSED' }
    $rpcChecks++
}
foreach ($code in @(-2147418113,-2147467259,-2147417848,-2147220991,0,1,
                     [long]-2147418111, [long]2147549185, '-2147418111', $true, $null)) {
    if (Test-UiaTransientRpcHResult -HResult $code) { throw 'UNEXPECTED_RPC_RETRY_ACCEPTED' }
    $rpcChecks++
}
# Finite owned-operation labels may identify a declared control, never input text.
$operationReceipt = Set-UiaOwnedOperation -Phase Select -Target 'Tab.AgentLab' 6>&1 | Out-String
if ($operationReceipt -notmatch '"phase":"Select"' -or
    $script:uiaLastOwnedOperation.target -cne 'Tab.AgentLab') { throw 'OWNED_OPERATION_LABEL_MISSING' }
foreach ($case in @(
    @{phase='Find';target='SYNTHETIC_PRIVATE_TARGET'},
    @{phase='SYNTHETIC_PRIVATE_PHASE';target='Tab.AgentLab'},
    @{phase='find';target='Tab.AgentLab'},
    @{phase='Find';target='tab.agentlab'}
)) {
    $observed = $null
    try { Set-UiaOwnedOperation -Phase $case.phase -Target $case.target }
    catch { $observed = $_.Exception.Message }
    if ($observed -cne 'UIA_OWNED_OPERATION_CATEGORY_INVALID' -or
        $script:uiaLastOwnedOperation.target -cne 'Tab.AgentLab') { throw 'UNTRUSTED_OPERATION_LABEL_ACCEPTED' }
}

# Execute the actual workflow's outer catch/finally in a child PowerShell.
# This checks the public error stream as well as the structured receipt; a
# helper-only test would miss a raw ErrorRecord rethrow in the workflow itself.
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$workflow = [IO.File]::ReadAllText((Join-Path $repoRoot '.github/workflows/qualify-suprachat.yml'))
$step = [regex]::Match($workflow,
    '(?ms)^      - name: Windows live UI Automation accessibility smoke\r?\n.*?^        run: \|\r?\n(?<body>.*?)(?=^      - name:|\z)')
if (-not $step.Success) { throw 'WORKFLOW_UIA_STEP_MISSING' }
$body = [regex]::Replace($step.Groups['body'].Value, '(?m)^          ', '')
$tokens = $null; $parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseInput($body, [ref]$tokens, [ref]$parseErrors)
$outerTry = @($ast.EndBlock.Statements | Where-Object {
    $_ -is [System.Management.Automation.Language.TryStatementAst]
})
if ($parseErrors.Count -ne 0 -or $outerTry.Count -ne 1 -or
    $outerTry[0].CatchClauses.Count -ne 1 -or $null -eq $outerTry[0].Finally) {
    throw 'WORKFLOW_UIA_FAILURE_BOUNDARY_INVALID'
}
$temp = Join-Path ([IO.Path]::GetTempPath()) ('suprachat-r58-uia-boundary-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    $childScript = Join-Path $temp 'boundary.ps1'
    $preamble = @'
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$uiaPhase = 'SemanticPeers'
$script:uiaFirstObserverFault = $null
. ./tools/uia-lifetime-diagnostics/Assert-UiaHostAlive.ps1
Set-UiaOwnedOperation -Phase Select -Target 'Tab.AgentLab'
$p = [pscustomobject]@{HasExited=$true;ExitCode=70}
$p | Add-Member ScriptMethod Refresh {}
$uiaLogDir = Join-Path $PSScriptRoot 'logs'
New-Item -ItemType Directory -Path $uiaLogDir | Out-Null
$uiaStartupLog = Join-Path $uiaLogDir 'startup.log'
$uiaStdoutLog = Join-Path $uiaLogDir 'stdout.log'
$uiaStderrLog = Join-Path $uiaLogDir 'stderr.log'
$previousStartupLog = $env:SUPRACHAT_STARTUP_LOG
$env:SUPRACHAT_STARTUP_LOG = $uiaStartupLog
'SYNTHETIC_PRIVATE_UIA_MESSAGE' | Set-Content -LiteralPath $uiaStartupLog
'SYNTHETIC_PRIVATE_UIA_STDOUT' | Set-Content -LiteralPath $uiaStdoutLog
'SYNTHETIC_PRIVATE_UIA_STDERR' | Set-Content -LiteralPath $uiaStderrLog
try {
    $inner = New-Object System.Runtime.InteropServices.COMException(
        'SYNTHETIC_PRIVATE_UIA_INNER C:\SYNTHETIC_PRIVATE_UIA_PATH\private.txt', -2147418113)
    throw (New-Object System.InvalidOperationException('SYNTHETIC_PRIVATE_UIA_MESSAGE', $inner))
}
'@
    $testSource = $preamble + "`n" + $outerTry[0].CatchClauses[0].Extent.Text +
        "`nfinally " + $outerTry[0].Finally.Extent.Text
    [IO.File]::WriteAllText($childScript, $testSource)
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = (Get-Process -Id $PID).Path
    $start.Arguments = '-NoLogo -NoProfile -NonInteractive -File "' + $childScript + '"'
    $start.WorkingDirectory = $repoRoot
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $child = New-Object System.Diagnostics.Process
    $child.StartInfo = $start
    try {
        if (-not $child.Start()) { throw 'BOUNDARY_FIXTURE_START_FAILED' }
        $stdoutTask = $child.StandardOutput.ReadToEndAsync()
        $stderrTask = $child.StandardError.ReadToEndAsync()
        if (-not $child.WaitForExit(10000)) {
            $child.Kill()
            $child.WaitForExit()
            throw 'BOUNDARY_FIXTURE_TIMEOUT'
        }
        $stdoutText = $stdoutTask.Result
        $allOutput = $stdoutText + $stderrTask.Result
        if ($child.ExitCode -eq 0 -or $allOutput -notmatch 'UIA_QUALIFICATION_FAILED' -or
            $allOutput -match 'SYNTHETIC_PRIVATE_UIA' -or
            (Test-Path -LiteralPath (Join-Path $temp 'logs'))) {
            throw 'OUTER_FAILURE_BOUNDARY_PRIVACY_OR_GATE_FAILED'
        }
        $receipts = @($stdoutText -split "\r?\n" | Where-Object { $_.StartsWith('{') } |
            ForEach-Object { $_ | ConvertFrom-Json })
        $boundary = @($receipts | Where-Object { $_.schema -eq 'suprachat-uia-failure-boundary/v2' })
        if ($boundary.Count -ne 1 -or $boundary[0].phase -cne 'SemanticPeers' -or
            $boundary[0].last_owned_operation.phase -cne 'Select' -or
            $boundary[0].last_owned_operation.target -cne 'Tab.AgentLab' -or
            $boundary[0].process_alive -ne $false -or $boundary[0].process_exit_code -ne 70 -or
            $boundary[0].observer_inner_hresult -ne -2147418113 -or
            $boundary[0].root_cause -cne 'UNKNOWN') { throw 'OUTER_FAILURE_BOUNDARY_RECEIPT_FAILED' }
    }
    finally { $child.Dispose() }
}
finally { Remove-Item -LiteralPath $temp -Recurse -Force }
[ordered]@{schema='suprachat-uia-outer-failure-privacy-test/v1';result='PASS';
    synthetic_only=$true;workflow_boundary_exercised=$true;raw_error_exported=$false;
    failed_gate_waived=$false;root_cause='UNKNOWN'} | ConvertTo-Json -Compress
[ordered]@{schema='suprachat-uia-rpc-retry-policy-test/v1';result='PASS';checks=$rpcChecks;
    e_unexpected_retryable=$false;release_gate_waived=$false} | ConvertTo-Json -Compress
[ordered]@{schema='suprachat-uia-lifetime-guard-test/v1';result='PASS';checks=$checks;
    actual_desktop_repaired=$false;release_gate_waived=$false} | ConvertTo-Json -Compress
