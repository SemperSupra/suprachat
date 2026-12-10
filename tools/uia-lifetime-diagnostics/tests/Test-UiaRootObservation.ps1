#requires -Version 5.1
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$diagnostics = Split-Path -Parent $PSScriptRoot
. (Join-Path $diagnostics 'Invoke-UiaRootObservation.ps1')

function Get-SyntheticEvidence($Root, $PeerSearch, $RootTabs, $SessionsTab, $HResult = $null) {
    [pscustomobject]@{
        root = $Root
        peer_search = $PeerSearch
        root_tabs = $RootTabs
        sessions_tab = $SessionsTab
        hresult = $HResult
    }
}

$positive = Get-SyntheticEvidence EXACT COMPLETE $true $true
$workerPositive = $positive | ConvertTo-Json -Compress | ConvertFrom-Json
$missingRootTabs = Get-SyntheticEvidence EXACT COMPLETE $false $true
$missingSessions = Get-SyntheticEvidence EXACT COMPLETE $true $false
$noRoot = Get-SyntheticEvidence UNAVAILABLE NOT_STARTED $null $null
$proxy = Get-SyntheticEvidence IDENTITY_MISMATCH NOT_STARTED $null $null
$rootFault = Get-SyntheticEvidence UNAVAILABLE NOT_STARTED $null $null ([int]-2147220991)
$workerRootFault = $rootFault | ConvertTo-Json -Compress | ConvertFrom-Json
$setupFault = Get-SyntheticEvidence NOT_OBSERVED NOT_STARTED $null $null ([int]-2147467259)
$scanFault = Get-SyntheticEvidence EXACT FAULT $null $null ([int]-2147418111)
$nodeLimit = Get-SyntheticEvidence EXACT NODE_LIMIT $null $null
$invalidType = Get-SyntheticEvidence EXACT COMPLETE $true 'true'
$invalidCase = Get-SyntheticEvidence exact COMPLETE $true $true
$invalidCombination = Get-SyntheticEvidence IDENTITY_MISMATCH COMPLETE $true $true
$invalidHResult = Get-SyntheticEvidence UNAVAILABLE NOT_STARTED $null $null 'synthetic-extra'
$overflowHResult = Get-SyntheticEvidence UNAVAILABLE NOT_STARTED $null $null ([long]-2147483649)
$extraField = Get-SyntheticEvidence EXACT COMPLETE $true $true
$extraField | Add-Member NoteProperty detail 'synthetic-extra'

$cases = @(
    ,@('ALIVE','OWNED','COMPLETED',$positive,'PASS','EXACT')
    ,@('ALIVE','OWNED','COMPLETED',$workerPositive,'PASS','EXACT')
    ,@('ALIVE','OWNED','COMPLETED',$missingRootTabs,'PEER_UNAVAILABLE','EXACT')
    ,@('ALIVE','OWNED','COMPLETED',$missingSessions,'PEER_UNAVAILABLE','EXACT')
    ,@('ALIVE','OWNED','COMPLETED',$noRoot,'ROOT_UNAVAILABLE','UNAVAILABLE')
    ,@('ALIVE','OWNED','COMPLETED',$proxy,'ROOT_IDENTITY_MISMATCH','IDENTITY_MISMATCH')
    ,@('ALIVE','OWNED','COMPLETED',$rootFault,'ROOT_UNAVAILABLE','UNAVAILABLE')
    ,@('ALIVE','OWNED','COMPLETED',$workerRootFault,'ROOT_UNAVAILABLE','UNAVAILABLE')
    ,@('ALIVE','OWNED','COMPLETED',$setupFault,'OBSERVER_FAILED','NOT_OBSERVED')
    ,@('ALIVE','OWNED','COMPLETED',$scanFault,'OBSERVER_FAILED','EXACT')
    ,@('ALIVE','OWNED','COMPLETED',$nodeLimit,'OBSERVER_NODE_LIMIT','EXACT')
    ,@('ALIVE','OWNED','TIMED_OUT',$positive,'OBSERVER_TIMED_OUT','NOT_OBSERVED')
    ,@('ALIVE','OWNED','FAILED',$positive,'OBSERVER_FAILED','NOT_OBSERVED')
    ,@('ALIVE','CHANGED','COMPLETED',$positive,'WINDOW_CHANGED','NOT_OBSERVED')
    ,@('ALIVE','UNOWNED','NOT_RUN',$positive,'WINDOW_OWNERSHIP_MISMATCH','NOT_OBSERVED')
    ,@('ALIVE','UNAVAILABLE','NOT_RUN',$positive,'WINDOW_UNAVAILABLE','NOT_OBSERVED')
    ,@('ALIVE','NOT_OBSERVED','NOT_RUN',$positive,'WINDOW_STATE_UNAVAILABLE','NOT_OBSERVED')
    ,@('EXITED','OWNED','COMPLETED',$positive,'PRODUCER_EXITED','NOT_OBSERVED')
    ,@('EXITED','OWNED','TIMED_OUT',$positive,'PRODUCER_EXITED','NOT_OBSERVED')
    ,@('UNAVAILABLE','OWNED','COMPLETED',$positive,'PROCESS_STATE_UNAVAILABLE','NOT_OBSERVED')
    ,@('ALIVE','OWNED','COMPLETED',$invalidType,'OBSERVER_FAILED','NOT_OBSERVED')
    ,@('ALIVE','OWNED','COMPLETED',$invalidCase,'OBSERVER_FAILED','NOT_OBSERVED')
    ,@('ALIVE','OWNED','COMPLETED',$invalidCombination,'OBSERVER_FAILED','NOT_OBSERVED')
    ,@('ALIVE','OWNED','COMPLETED',$invalidHResult,'OBSERVER_FAILED','NOT_OBSERVED')
    ,@('ALIVE','OWNED','COMPLETED',$overflowHResult,'OBSERVER_FAILED','NOT_OBSERVED')
    ,@('ALIVE','OWNED','COMPLETED',$extraField,'OBSERVER_FAILED','NOT_OBSERVED')
)
foreach ($case in $cases) {
    $receipt = ConvertTo-UiaRootObservationReceipt -Producer $case[0] -Window $case[1] -Observer $case[2] -Evidence $case[3]
    if ($receipt.state -cne $case[4] -or $receipt.root -cne $case[5]) {
        throw ('UIA_ROOT_SYNTHETIC_CLASSIFICATION_MISMATCH: ' + $case[4] + '/' + $receipt.state)
    }
    if ($receipt.peer_search -ceq 'COMPLETE' -and
        ($receipt.root_tabs -cne $case[3].root_tabs -or $receipt.sessions_tab -cne $case[3].sessions_tab)) {
        throw 'UIA_ROOT_PEER_VALUES_MISMATCH'
    }
    if (($receipt | ConvertTo-Json -Compress) -clike '*synthetic-extra*') {
        throw 'UIA_ROOT_UNTRUSTED_EVIDENCE_EXPORTED'
    }
}
if ((ConvertTo-UiaRootObservationReceipt -Producer ALIVE -Window OWNED -Observer COMPLETED -Evidence $workerRootFault).hresult -ne [int]-2147220991) {
    throw 'UIA_ROOT_PROBE_HRESULT_MISSING'
}

# Zero HWND is rejected before loading or calling UI Automation, including on hosted runners.
$refused = $false
try { & (Join-Path $diagnostics 'Read-UiaRootObservation.ps1') -TargetProcessId $PID -WindowHandle 0 }
catch { $refused = $_.Exception.Message -ceq 'DISPOSABLE_PUBLIC_WINDOWS_RUNNER_REQUIRED' }
if (!$refused) { throw 'UIA_ROOT_UNSAFE_WORKER_ENTRY' }

[ordered]@{
    schema = 'suprachat-uia-root-observation-test/v1'
    state = 'PASS'
    cases = $cases.Count
    invalid_worker_handle_refused = $refused
    native_uia_exercised = $false
} | ConvertTo-Json -Compress
