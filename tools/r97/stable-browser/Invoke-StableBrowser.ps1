param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$Output,
    [int]$ProducerId
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or -not $IsWindows) { throw 'DISPOSABLE_WINDOWS_REQUIRED' }
function Read-Startup {
    $path = Join-Path $Output 'startup.log'
    if ((Test-Path -LiteralPath $path) -and (Get-Item -LiteralPath $path).Length -le 65536) {
        Get-Content -LiteralPath $path -ErrorAction SilentlyContinue
    }
}
function Mark([string]$Stage) { Add-Content -LiteralPath (Join-Path $Output 'observer.log') -Value $Stage }
if ($ProducerId) {
    $stage = 'Setup'
    try {
        Add-Type -AssemblyName UIAutomationClient
        Add-Type -AssemblyName UIAutomationTypes
        $procCondition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ProcessIdProperty, $ProducerId)
        $walker = [Windows.Automation.TreeWalker]::ControlViewWalker
        function Find-Owned([string]$Id) {
            $root = [Windows.Automation.AutomationElement]::RootElement.FindFirst(
                [Windows.Automation.TreeScope]::Children, $procCondition)
            if (!$root -or $root.Current.AutomationId -ne 'SupraChat.MainWindow') { return }
            $q = [Collections.Generic.Queue[Windows.Automation.AutomationElement]]::new()
            $q.Enqueue($root)
            $visited = 0
            while ($q.Count -and $visited -lt 256) {
                $parent = $q.Dequeue()
                for ($child = $walker.GetFirstChild($parent); $child -and $visited -lt 256; $child = $walker.GetNextSibling($child)) {
                    $visited++
                    if ($child.Current.AutomationId -eq $Id) { return $child }
                    if ($child.Current.FrameworkId -ne 'Chrome') { $q.Enqueue($child) }
                }
            }
        }
        function Wait-Selected([string]$Id) {
            $deadline = [DateTime]::UtcNow.AddSeconds(5)
            do {
                $item = Find-Owned $Id
                if ($item) {
                    $p = $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
                    if ($p.Current.IsSelected) { return $true }
                }
                Start-Sleep -Milliseconds 100
            } while ([DateTime]::UtcNow -lt $deadline)
            return $false
        }
        $stage = 'Preflight'
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        do {
            $chat = Find-Owned 'Tab.ChatGPT'
            $sessions = Find-Owned 'Tab.Sessions'
            $attached = @(Read-Startup | Select-String ' chat-webview-stage=Attached mount-epoch=1 seq=\d+$').Count -eq 1
            if ($chat -and $sessions -and $attached) { break }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $deadline)
        if (!$chat -or !$sessions -or !$attached) { throw 'PRECONDITION_MISSING' }
        if (!(Wait-Selected 'Tab.ChatGPT')) { throw 'INITIAL_SELECTION_MISSING' }
        Mark 'InitialChatSelected'
        $stage = 'SelectSessions'
        $sessions.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Mark 'SessionsSelectReturned'
        # No additional UIA call during the matched post-selection window.
        Start-Sleep -Milliseconds 3000
        if (!(Wait-Selected 'Tab.Sessions')) { throw 'SESSIONS_SELECTION_MISSING' }
        Mark 'SessionsSelected'
        $stage = 'ReturnChat'
        $chat = Find-Owned 'Tab.ChatGPT'
        if (!$chat) { throw 'CHAT_TAB_MISSING' }
        $chat.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if (!(Wait-Selected 'Tab.ChatGPT')) { throw 'RETURN_SELECTION_MISSING' }
        Mark 'ChatReselected'
        Start-Sleep -Milliseconds 1500
        Mark 'ObserverComplete'
        exit 0
    } catch {
        [ordered]@{ stage = $stage; hresult = $_.Exception.HResult } |
            ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $Output 'fault.json')
        exit 1
    }
}
New-Item -ItemType Directory -Path $Output -ErrorAction Stop | Out-Null
$Output = (Resolve-Path -LiteralPath $Output).Path
$exe = (Resolve-Path -LiteralPath $Executable).Path
$env:SUPRACHAT_STARTUP_LOG = Join-Path $Output 'startup.log'
$producer = $null
$observer = $null
try {
    $producer = Start-Process -FilePath $exe -PassThru
    $args = '-NoProfile -File "{0}" -Executable "{1}" -Output "{2}" -ProducerId {3}' -f $PSCommandPath,$exe,$Output,$producer.Id
    $observer = Start-Process -FilePath (Join-Path $PSHOME 'pwsh.exe') -ArgumentList $args -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    while (!$producer.HasExited -and !$observer.HasExited -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
    $lines = @(Read-Startup)
    $markersPath = Join-Path $Output 'observer.log'
    $markers = if (Test-Path -LiteralPath $markersPath) {
        @(Get-Content -LiteralPath $markersPath | Where-Object { $_ -cmatch '^(InitialChatSelected|SessionsSelectReturned|SessionsSelected|ChatReselected|ObserverComplete)$' })
    }
    $faultPath = Join-Path $Output 'fault.json'
    $fault = if (Test-Path -LiteralPath $faultPath) { Get-Content -Raw -LiteralPath $faultPath | ConvertFrom-Json }
    $attached = @($lines | Select-String ' chat-webview-stage=Attached mount-epoch=\d+ seq=\d+$').Count
    $detached = @($lines | Select-String ' chat-webview-stage=Detached mount-epoch=\d+ seq=\d+$').Count
    $fatal = @($lines | Select-String 'fatal-startup-exception').Count -gt 0
    $com = $lines | Select-String 'fatal-com-evidence depth=\d+ hresult=([0-9A-F]{8}) ' | Select-Object -First 1
    $passed = !$producer.HasExited -and $observer.HasExited -and $observer.ExitCode -eq 0 -and
        !$fatal -and $attached -eq 1 -and $detached -eq 0 -and !$fault -and
        (($markers -join ',') -ceq 'InitialChatSelected,SessionsSelectReturned,SessionsSelected,ChatReselected,ObserverComplete')
    $receipt = [ordered]@{
        schema = 'suprachat-stable-browser-mount/v1'
        checkout = (git rev-parse HEAD)
        apphost_sha256 = (Get-FileHash -LiteralPath $exe).Hash
        assembly_sha256 = (Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $exe) 'SupraChat.dll')).Hash
        attach_count = $attached
        detach_count_before_cleanup = $detached
        producer_fatal = $fatal
        producer_com = if ($com) { $com.Matches[0].Groups[1].Value }
        producer_natural_exit = if ($producer.HasExited) { $producer.ExitCode }
        observer = @($markers | Where-Object { $_ })
        observer_fault = $fault
        passed = $passed
    }
    $receipt | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $Output 'receipt.json')
    $receipt | ConvertTo-Json -Depth 5 -Compress | Write-Host
    if (!$passed) { exit 1 }
} finally {
    foreach ($process in @($observer,$producer)) {
        if ($process) {
            if (!$process.HasExited) { $process.Kill($true); $null = $process.WaitForExit(5000) }
            $process.Dispose()
        }
    }
}
