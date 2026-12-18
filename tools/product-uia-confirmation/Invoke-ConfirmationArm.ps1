param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][ValidateSet('confirm','idle')][string]$Arm,
    [Parameter(Mandatory)][string]$Output,
    [int]$ProducerId
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or -not $IsWindows) { throw 'DISPOSABLE_WINDOWS_REQUIRED' }

$startup = Join-Path $Output 'startup.log'
function Read-Startup {
    if ((Test-Path -LiteralPath $startup) -and (Get-Item -LiteralPath $startup).Length -le 65536) {
        Get-Content -LiteralPath $startup -ErrorAction SilentlyContinue
    }
}
function Mark([string]$Operation) {
    Add-Content -LiteralPath (Join-Path $Output 'observer.log') -Value $Operation
}

if ($ProducerId) {
    $operation = 'Setup'
    try {
        Add-Type -AssemblyName UIAutomationClient
        Add-Type -AssemblyName UIAutomationTypes
        $procCondition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ProcessIdProperty, $ProducerId)
        $walker = [Windows.Automation.TreeWalker]::ControlViewWalker
        function Find-Sessions {
            $root = [Windows.Automation.AutomationElement]::RootElement.FindFirst(
                [Windows.Automation.TreeScope]::Children, $procCondition)
            if (!$root -or $root.Current.AutomationId -ne 'SupraChat.MainWindow') { return }
            $queue = [Collections.Generic.Queue[Windows.Automation.AutomationElement]]::new()
            $queue.Enqueue($root)
            $visited = 0
            while ($queue.Count -and $visited -lt 256) {
                $parent = $queue.Dequeue()
                for ($child = $walker.GetFirstChild($parent); $child -and $visited -lt 256; $child = $walker.GetNextSibling($child)) {
                    $visited++
                    if ($child.Current.AutomationId -eq 'Tab.Sessions') { return $child }
                    if ($child.Current.FrameworkId -ne 'Chrome') { $queue.Enqueue($child) }
                }
            }
        }

        $operation = 'InitialLookup'
        Mark 'InitialLookupEnter'
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        do {
            $tab = Find-Sessions
            $attached = @(Read-Startup | Select-String ' chat-webview-stage=Attached mount-epoch=1 seq=\d+$').Count -gt 0
            if ($tab -and $attached) { break }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $deadline)
        if (!$tab -or !$attached) { throw 'PRECONDITION_MISSING' }
        if (@(Read-Startup | Select-String ' chat-webview-stage=Detached mount-epoch=1 seq=\d+$').Count) {
            throw 'DETACH_PRECEDES_SELECT'
        }

        $operation = 'InitialPattern'
        $pattern = $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
        if ($pattern.Current.IsSelected) { throw 'SESSIONS_ALREADY_SELECTED' }
        $operation = 'Select'
        Mark 'SelectEnter'
        $pattern.Select()
        Mark 'SelectReturn'

        # Transition witness: since #288 the product retains the native WebView
        # visual parent during tab switches, so selecting Sessions no longer
        # detaches the WebView. The matched window now starts on the product's
        # tab-transition stage marker instead, and any mount-epoch 1 detach
        # before or during the window is an unexpected regression.
        $operation = 'TransitionWitness'
        $deadline = [DateTime]::UtcNow.AddSeconds(4)
        do {
            if (@(Read-Startup | Select-String ' chat-webview-stage=Detached mount-epoch=1 seq=\d+$').Count) {
                throw 'UNEXPECTED_DETACH'
            }
            $transitioned = @(Read-Startup | Select-String ' webview-stage seq=\d+ stage=OtherTabSelected$').Count -gt 0
            if ($transitioned) { break }
            Start-Sleep -Milliseconds 25
        } while ([DateTime]::UtcNow -lt $deadline)
        if (!$transitioned) { throw 'TRANSITION_MISSING' }
        Mark 'TransitionWitnessed'
        # The controller owns the matched observation window and process lifetime.
        while (!(Test-Path -LiteralPath (Join-Path $Output 'observe'))) { Start-Sleep -Milliseconds 15 }
        if ($Arm -eq 'idle') { Mark 'IdleStarted'; exit 0 }

        do {
            $operation = 'SemanticLookup'
            Mark 'SemanticLookupEnter'
            $tab = Find-Sessions
            Mark 'SemanticLookupReturn'
            if ($tab) {
                $operation = 'SelectionPattern'
                Mark 'SelectionPatternEnter'
                $pattern = $tab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
                Mark 'SelectionPatternReturn'
                $operation = 'IsSelected'
                Mark 'IsSelectedEnter'
                $selected = $pattern.Current.IsSelected
                Mark 'IsSelectedReturn'
                if ($selected) { Mark 'Selected'; exit 0 }
            }
            Start-Sleep -Milliseconds 100
        } while (!(Test-Path -LiteralPath (Join-Path $Output 'ended')))
        exit 1
    } catch {
        $fault = $_.Exception
        [ordered]@{
            operation = $operation
            hresult = $fault.HResult
            inner_hresult = if ($fault.InnerException) { $fault.InnerException.HResult }
        } | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $Output 'observer-fault.json')
        exit 1
    }
}

New-Item -ItemType Directory -Path $Output | Out-Null
$Output = (Resolve-Path -LiteralPath $Output).Path
$startup = Join-Path $Output 'startup.log'
$exe = (Resolve-Path -LiteralPath $Executable).Path
$env:SUPRACHAT_STARTUP_LOG = $startup
$producer = $null
$observer = $null
$gate = $false
$completedWindow = $false
$exitCode = $null
try {
    $producer = Start-Process -FilePath $exe -PassThru `
        -RedirectStandardOutput (Join-Path $Output 'stdout.log') `
        -RedirectStandardError (Join-Path $Output 'stderr.log')
    $observer = Start-Process -FilePath (Join-Path $PSHOME 'pwsh.exe') -PassThru `
        -ArgumentList "-NoProfile -File `"$PSCommandPath`" -Executable `"$exe`" -Arm $Arm -Output `"$Output`" -ProducerId $($producer.Id)" `
        -RedirectStandardOutput (Join-Path $Output 'observer-stdout.log') `
        -RedirectStandardError (Join-Path $Output 'observer-stderr.log')
    $markers = Join-Path $Output 'observer.log'
    $deadline = [DateTime]::UtcNow.AddSeconds(25)
    while (!$producer.HasExited -and !$observer.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        if ((Test-Path -LiteralPath $markers) -and
            (Select-String -LiteralPath $markers -Pattern '^TransitionWitnessed$' -Quiet)) {
            $gate = $true
            break
        }
        Start-Sleep -Milliseconds 25
    }
    if ($gate) {
        Set-Content -LiteralPath (Join-Path $Output 'observe') -Value 'observe'
        $completedWindow = !$producer.WaitForExit(3000)
        Set-Content -LiteralPath (Join-Path $Output 'ended') -Value 'ended'
    }
    if ($producer.HasExited) { $exitCode = $producer.ExitCode }
    $lines = @(Read-Startup)
    $fatal = @($lines | Select-String 'fatal-startup-exception').Count -gt 0
    $com = $lines | Select-String 'fatal-com-evidence depth=\d+ hresult=([0-9A-F]{8}) ' | Select-Object -First 1
    $operations = if (Test-Path -LiteralPath $markers) {
        @(Get-Content -LiteralPath $markers | Where-Object {
            $_ -cmatch '^(InitialLookupEnter|Select(Enter|Return|ed)|TransitionWitnessed|IdleStarted|(SemanticLookup|SelectionPattern|IsSelected)(Enter|Return))$'
        })
    }
    $faultPath = Join-Path $Output 'observer-fault.json'
    $fault = if (Test-Path -LiteralPath $faultPath) { Get-Content -Raw -LiteralPath $faultPath | ConvertFrom-Json }
    $transitionWitnessed = @($lines | Select-String ' webview-stage seq=\d+ stage=OtherTabSelected$').Count -gt 0
    $producerDetached = @($lines | Select-String ' chat-webview-stage=Detached mount-epoch=1 seq=\d+$').Count -gt 0
    $passed = $gate -and $completedWindow -and !$fatal -and $null -eq $fault -and
        $transitionWitnessed -and !$producerDetached -and
        (($Arm -eq 'confirm' -and 'Selected' -cin $operations) -or
         ($Arm -eq 'idle' -and 'IdleStarted' -cin $operations -and 'SemanticLookupEnter' -cnotin $operations))
    $receipt = [ordered]@{
        schema = 'suprachat-product-uia-confirmation/v1'
        checkout = (git rev-parse HEAD)
        apphost_sha256 = (Get-FileHash -LiteralPath $exe).Hash
        assembly_sha256 = (Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $exe) 'SupraChat.dll')).Hash
        arm = $Arm
        gate = $gate
        matched_window_completed = $completedWindow
        natural_producer_exit = $exitCode
        producer_detached = $producerDetached
        producer_transition_witnessed = $transitionWitnessed
        producer_fatal = $fatal
        producer_com = if ($com) { $com.Matches[0].Groups[1].Value }
        observer = @($operations | Where-Object { $_ })
        observer_fault = $fault
        passed = $passed
    }
    $receipt | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $Output 'receipt.json')
    $receipt | ConvertTo-Json -Depth 5 -Compress | Write-Host
    if (!$passed) { exit 1 }
} finally {
    foreach ($process in @($observer, $producer)) {
        if ($process) {
            if (!$process.HasExited) { $process.Kill($true); $null = $process.WaitForExit(5000) }
            $process.Dispose()
        }
    }
}
