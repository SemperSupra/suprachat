param(
    [Parameter(Mandatory)][long]$WindowHandle,
    [Parameter(Mandatory)][int]$ExpectedProcessId,
    [Parameter(Mandatory)]
    [ValidateSet('Terminal.CommandInput', 'Sessions.PaneView')]
    [string]$ExpectedAutomationId
)

$ErrorActionPreference = 'Stop'
try {
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]::new($WindowHandle))
    if ($null -eq $root -or $root.Current.ProcessId -ne $ExpectedProcessId) { exit 2 }

    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $ExpectedAutomationId)
    $expected = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if ($null -eq $expected) { exit 2 }

    for ($attempt = 0; $attempt -lt 10; $attempt++) {
        $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
        if ($null -ne $focused -and $focused.Current.ProcessId -eq $ExpectedProcessId -and
            $focused.Current.HasKeyboardFocus -and $expected.Equals($focused)) { exit 0 }
        Start-Sleep -Milliseconds 100
    }
    exit 2
} catch {
    exit 3
}
