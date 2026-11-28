#requires -Version 5.1
# Fail closed at every product UIA liveness boundary. No raw process content.
function Assert-UiaHostAlive {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)][AllowNull()]$Process,
        [Parameter(Mandatory=$true)]
        [ValidateSet('RootSearch','RootBoundary','InitialTree','InitialPeerRead','PeerBoundary','SemanticPeers','FinalReceipt')]
        [string]$Phase
    )
    if ($null -eq $Process) { throw 'UIA_HOST_LIFETIME_UNAVAILABLE' }
    try {
        $Process.Refresh()
        $exited = $Process.HasExited
        if ($exited -isnot [bool]) { throw 'INVALID_LIFETIME_OBSERVATION' }
    } catch {
        throw 'UIA_HOST_LIFETIME_UNAVAILABLE'
    }
    if (-not $exited) { return }
    $exitCode = 'unavailable'
    try { $exitCode = [string][int]$Process.ExitCode } catch {}
    Write-Host ('UIA host lifetime: processAlive=False exitCode=' + $exitCode)
    Write-Host ('UIA_LIFETIME_FAILURE_PHASE=' + $Phase)
    switch ($Phase) {
        'RootSearch'      { throw 'UIA_HOST_PROCESS_EXITED_BEFORE_ROOT' }
        'RootBoundary'    { throw 'UIA_HOST_PROCESS_EXITED_BEFORE_ROOT' }
        'InitialTree'     { throw 'UIA_HOST_PROCESS_EXITED_DURING_INITIAL_TREE' }
        'InitialPeerRead' { throw 'UIA_HOST_PROCESS_EXITED_DURING_INITIAL_TREE' }
        'PeerBoundary'    { throw 'UIA_HOST_PROCESS_EXITED_BEFORE_SEMANTIC_PEERS' }
        'SemanticPeers'   { throw 'UIA_HOST_PROCESS_EXITED_BEFORE_SEMANTIC_PEERS' }
        'FinalReceipt'    { throw 'UIA_HOST_PROCESS_EXITED_BEFORE_FINAL_RECEIPT' }
    }
}

# Do not coerce malformed observations or expand the finite retry policy.
function Test-UiaTransientRpcHResult {
    [CmdletBinding()]
    param([Parameter(Mandatory=$true)][AllowNull()]$HResult)
    return ($HResult -is [int] -and $HResult -in @(-2147418111,-2147417846))
}

# Only source-declared operations and targets can enter the public receipt.
# This marks the next attempted operation, not its completion or crash cause.
function Set-UiaOwnedOperation {
    [CmdletBinding()]
    param([string]$Phase, [string]$Target)
    $phases = @('Find','Select','ReadSelection','Invoke','SetValue','ReadValue',
        'Toggle','ReadToggle','InspectPattern')
    $targets = @(
        'RootTabs','Nav.Back','Nav.Home','Tab.ChatGPT','Tab.Sessions','Tab.AgentLab',
        'Tab.Settings','Tab.AutomationAgents','Auth.SignIn','Auth.Status',
        'Auth.BundlePassphrase','AgentLab.Prompt','Settings.Appearance',
        'Accessibility.Status','Accessibility.ScaleUp','Accessibility.ReducedMotion',
        'Accessibility.ScaleReset','Trace.Start','Trace.Stop','Trace.Read','Trace.Export',
        'Trace.Status','Trace.Output','Control.Streams','Control.Refresh',
        'Control.Preview','Control.Confirm','Control.Status','Sessions.Heading',
        'Sessions.NewTitle','Sessions.NewConversation','Sessions.NewWorkspace',
        'Sessions.Create','Sessions.Rename','Sessions.List','Sessions.Status',
        'Sessions.ExportJsonPreview','Sessions.ExportMarkdownPreview','Sessions.ExportPreview',
        'Sessions.DraftHeading','Sessions.DraftInput','Sessions.ReviewToTerminal',
        'Sessions.ReviewToChat','Sessions.StageDraft','Sessions.DraftReview',
        'Sessions.DraftStatus','Sessions.TerminalDraft','Sessions.ChatDraft','Sessions.DiscardDrafts')
    if ($Phase -cnotin $phases -or $Target -cnotin $targets) {
        throw 'UIA_OWNED_OPERATION_CATEGORY_INVALID'
    }
    $script:uiaLastOwnedOperation = [ordered]@{
        schema = 'suprachat-uia-owned-operation/v1'
        phase = $Phase
        target = $Target
    }
    Write-Host ($script:uiaLastOwnedOperation | ConvertTo-Json -Compress)
}
