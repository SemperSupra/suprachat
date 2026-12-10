#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidateRange(1,2147483647)][int]$TargetProcessId,
    [Parameter(Mandatory=$true)][long]$WindowHandle
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:GITHUB_REPOSITORY -ne 'SemperSupra/suprachat' -or
    [Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or $WindowHandle -eq 0) {
    throw 'DISPOSABLE_PUBLIC_WINDOWS_RUNNER_REQUIRED'
}

$evidence = [ordered]@{
    root = 'NOT_OBSERVED'
    peer_search = 'NOT_STARTED'
    root_tabs = $null
    sessions_tab = $null
    hresult = $null
}
try {
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    $evidence.root = 'UNAVAILABLE'
    $root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]::new($WindowHandle))
    if ($null -ne $root) {
        if ($root.Current.ProcessId -eq $TargetProcessId -and
            $root.Current.AutomationId -ceq 'SupraChat.MainWindow') {
            $evidence.root = 'EXACT'
            $evidence.peer_search = 'FAULT'
            $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
            $pending = [System.Collections.Generic.Queue[System.Windows.Automation.AutomationElement]]::new()
            $pending.Enqueue($root)
            $remaining = 1024
            $rootTabs = $false
            $sessionsTab = $false
            :search while ($pending.Count -gt 0) {
                $child = $walker.GetFirstChild($pending.Dequeue())
                while ($null -ne $child) {
                    if ($remaining -eq 0) {
                        $evidence.peer_search = 'NODE_LIMIT'
                        break search
                    }
                    $remaining--
                    if ($child.Current.ProcessId -eq $TargetProcessId -and $child.Current.FrameworkId -cne 'Chrome') {
                        switch -CaseSensitive ($child.Current.AutomationId) {
                            'RootTabs' { $rootTabs = $true }
                            'Tab.Sessions' { $sessionsTab = $true }
                        }
                        if ($rootTabs -and $sessionsTab) { break search }
                        $pending.Enqueue($child)
                    }
                    $child = $walker.GetNextSibling($child)
                }
            }
            if ($evidence.peer_search -ne 'NODE_LIMIT') {
                $evidence.peer_search = 'COMPLETE'
                $evidence.root_tabs = $rootTabs
                $evidence.sessions_tab = $sessionsTab
            }
        }
        else { $evidence.root = 'IDENTITY_MISMATCH' }
    }
}
catch {
    # Keep errors categorical. The caller treats incomplete traversal as an observer failure.
    $hresult = $_.Exception.GetBaseException().HResult
    if ($hresult -lt 0) { $evidence.hresult = $hresult }
}
$evidence | ConvertTo-Json -Compress
