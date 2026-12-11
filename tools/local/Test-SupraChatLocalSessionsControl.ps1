param(
    [Parameter(Mandatory)][string]$ReceiptPath,
    [string]$DotNet = 'dotnet',
    [string]$DesktopExe,
    [string]$AutomationDll
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,WindowsBase
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if (!$DesktopExe) { $DesktopExe = Join-Path $root 'SupraChat/bin/Release/net10.0/SupraChat.exe' }
if (!$AutomationDll) { $AutomationDll = Join-Path $root 'SupraChat.Automation/bin/Release/net10.0/SupraChat.Automation.dll' }
$runtime = (Get-Command $DotNet).Source
$DesktopExe = (Resolve-Path -LiteralPath $DesktopExe).Path
$AutomationDll = (Resolve-Path -LiteralPath $AutomationDll).Path
if (Test-Path -LiteralPath $ReceiptPath) { throw 'Use a fresh receipt path.' }
$profile = Join-Path ([IO.Path]::GetTempPath()) ('suprachat-local-control-' + [guid]::NewGuid().ToString('N'))
$receipt = [ordered]@{
    schema = 'suprachat-local-sessions-control-qualification/v1'
    passed = $false
    phase = 'startup'
    desktop_sha256 = (Get-FileHash (Join-Path (Split-Path -Parent $DesktopExe) 'SupraChat.dll')).Hash.ToLowerInvariant()
    automation_sha256 = (Get-FileHash $AutomationDll).Hash.ToLowerInvariant()
    checks = @()
}

function Find-DesktopControl([string]$AutomationId) {
    $script:desktop.Refresh()
    $handle = $script:desktop.MainWindowHandle
    if ($handle -eq [IntPtr]::Zero) { return $null }
    try {
        $window = [Windows.Automation.AutomationElement]::FromHandle($handle)
        if ($window.Current.ProcessId -ne $script:desktop.Id) { return $null }
        $condition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        return $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
    } catch [Windows.Automation.ElementNotAvailableException] { return $null }
}

function Wait-DesktopControl([string]$AutomationId, [switch]$Enabled) {
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($script:desktop.HasExited) { throw 'DESKTOP_EXITED' }
        $control = Find-DesktopControl $AutomationId
        if ($control -and !$control.Current.IsOffscreen -and (!$Enabled -or $control.Current.IsEnabled)) {
            return $control
        }
        Start-Sleep -Milliseconds 150
    } while ($deadline.Elapsed.TotalSeconds -lt 25)
    throw "UIA_CONTROL_MISSING:$AutomationId"
}

function Invoke-DesktopControl([string]$AutomationId) {
    $control = Wait-DesktopControl $AutomationId -Enabled
    $control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Read-ControlEndpoint {
    $field = Wait-DesktopControl 'Sessions.LocalControl.Endpoint'
    $value = $field.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($value -notmatch '^suprachat-sessions-[a-f0-9]{32}$') { throw 'ENDPOINT_UNAVAILABLE_IN_UIA' }
    return $value
}

function Invoke-Cli([string[]]$Arguments, [string]$ExpectedError) {
    $response = (& $runtime $AutomationDll @Arguments | Out-String) | ConvertFrom-Json
    if ($ExpectedError) {
        if ($LASTEXITCODE -eq 0 -or $response.error.code -ne $ExpectedError) { throw "EXPECTED_$ExpectedError" }
    } else {
        if ($LASTEXITCODE -ne 0 -or !$response.ok) {
            throw ('CLI_REFUSED:' + $response.error.code)
        }
        return $response.value
    }
}

function Invoke-Agent($Request) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $runtime
    $start.Arguments = ('"{0}" stdio' -f $AutomationDll)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $encoding = [Text.UTF8Encoding]::new($false)
    $originalEncoding = [Console]::InputEncoding
    try {
        [Console]::InputEncoding = $encoding
        $process = [Diagnostics.Process]::Start($start)
    } finally { [Console]::InputEncoding = $originalEncoding }
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $bytes = $encoding.GetBytes(($Request | ConvertTo-Json -Compress) + "`n")
        $process.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
        $process.StandardInput.Close()
        if (!$process.WaitForExit(10000) -or $process.ExitCode -ne 0) { throw 'AGENT_STDIO_FAILED' }
        if ($stderr.Result.Trim() -ne '{"suprachat":"stdio-ready","schema":"suprachat-jsonrpc/v1"}') {
            throw 'AGENT_READY_MISMATCH'
        }
        return ($stdout.Result | ConvertFrom-Json)
    } finally {
        if (!$process.HasExited) { $process.Kill(); $null = $process.WaitForExit(4000) }
        $process.Dispose()
    }
}

$desktop = $null
try {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $DesktopExe
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['DOTNET_ROOT'] = (Split-Path -Parent $runtime)
    $start.EnvironmentVariables['SUPRACHAT_INITIAL_TAB'] = 'Sessions'
    $start.EnvironmentVariables['WEBVIEW2_USER_DATA_FOLDER'] = $profile
    $start.EnvironmentVariables['WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS'] = '--disable-background-networking --host-resolver-rules="MAP * ~NOTFOUND"'
    $desktop = [Diagnostics.Process]::Start($start)

    $receipt.phase = 'ui-consent'
    $title = Wait-DesktopControl 'Sessions.NewTitle'
    $title.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('Disposable local control')
    Invoke-DesktopControl 'Sessions.Create'
    $enable = Wait-DesktopControl 'Sessions.LocalControl' -Enabled
    $initialEndpoint = Find-DesktopControl 'Sessions.LocalControl.Endpoint'
    if ($enable.Current.Name -ne 'Enable local controls' -or ($initialEndpoint -and !$initialEndpoint.Current.IsOffscreen)) {
        throw 'CONTROL_ENABLED_WITHOUT_CONSENT'
    }
    Invoke-DesktopControl 'Sessions.LocalControl'
    $endpoint = Read-ControlEndpoint
    $read = @('sessions-local-read', '--endpoint', $endpoint)
    $first = Invoke-Cli $read
    if ($first.status -ne 'OBSERVED' -or !$first.state.session -or $first.state.pane -ne 'ledger') {
        throw 'INITIAL_PROJECTION_MISMATCH'
    }
    $receipt.checks += 'disabled_by_default','explicit_enable','cli_live_session'
    $session = $first.state.session
    Invoke-Cli @('sessions-local-terminal-read','--endpoint',$endpoint,'--session',$session) 'TEXT_ACCESS_REQUIRED'
    Invoke-Cli @('sessions-local-panes-read','--endpoint',$endpoint,'--session',$session) 'TEXT_ACCESS_REQUIRED'
    Invoke-Cli @('sessions-local-terminal-output','--endpoint',$endpoint,'--session',$session,
        '--command',[guid]::NewGuid().ToString('N'),'--cursor','0') 'TEXT_ACCESS_REQUIRED'
    Invoke-DesktopControl 'Sessions.LocalControl'
    $consent = Wait-DesktopControl 'Sessions.LocalControl.TextAccess' -Enabled
    $consent.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Invoke-DesktopControl 'Sessions.LocalControl'
    $endpoint = Read-ControlEndpoint
    $read = @('sessions-local-read', '--endpoint', $endpoint)
    if (!(Invoke-Cli $read).state.text_access) { throw 'TEXT_CONSENT_NOT_PROJECTED' }
    $receipt.checks += 'pane_text_requires_separate_opt_in'

    $receipt.phase = 'cli-terminal'
    $show = @('sessions-local-show', '--endpoint', $endpoint, '--session')
    Invoke-Cli ($show + @([guid]::NewGuid().ToString('N'), '--pane', 'webui')) 'SESSION_MISMATCH'
    $terminal = Invoke-Cli ($show + @($session, '--pane', 'terminal'))
    $null = Wait-DesktopControl 'Terminal.CommandInput'
    if ($terminal.status -ne 'APPLIED' -or $terminal.state.pane -ne 'terminal' -or
        !$terminal.state.terminal_visible -or $terminal.state.web_ui_visible) { throw 'TERMINAL_PROJECTION_MISMATCH' }
    $receipt.checks += 'foreign_session_refused','cli_terminal_visible'

    $receipt.phase = 'json-rpc-webui'
    $request = @{jsonrpc='2.0'; id=7; method='sessions/local/show'; params=@{endpoint=$endpoint; session=$session; pane='webui'}}
    $agentResult = Invoke-Agent $request
    if ($agentResult.id -ne 7 -or $agentResult.result.status -ne 'APPLIED' -or
        $agentResult.result.state.session -ne $session -or $agentResult.result.state.pane -ne 'webui') {
        throw 'AGENT_PROJECTION_MISMATCH'
    }
    $null = Wait-DesktopControl 'Sessions.FocusChat'
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        $web = Invoke-Cli $read
        if ($web.state.web_ui_ready -and $web.state.web_ui_visible) { break }
        Start-Sleep -Milliseconds 200
    } while ($deadline.Elapsed.TotalSeconds -lt 20)
    if (!$web.state.web_ui_ready -or !$web.state.web_ui_visible -or $web.state.terminal_visible) {
        throw 'NATIVE_WEBUI_PROJECTION_MISMATCH'
    }
    Invoke-Cli @('sessions-local-webui-read','--endpoint',$endpoint,'--session',$session) 'CONVERSATION_BINDING_REQUIRED'
    $null = Invoke-Cli ($show + @($session, '--pane', 'split'))
    $input = Wait-DesktopControl 'Terminal.CommandInput'
    $split = Invoke-Cli $read
    if ($split.state.pane -ne 'split' -or !$split.state.web_ui_visible -or !$split.state.terminal_visible) {
        throw 'SPLIT_PROJECTION_MISMATCH'
    }
    $snapshot = Invoke-Agent @{jsonrpc='2.0'; id=9; method='sessions/local/panes/read'; params=@{
        endpoint=$endpoint; session=$session
    }}
    if ($snapshot.result.status -ne 'OBSERVED' -or $snapshot.result.state.session -ne $session -or
        $snapshot.result.state.pane -ne 'split' -or $snapshot.result.web_ui_status -ne 'CONVERSATION_BINDING_REQUIRED' -or
        $snapshot.result.web_ui -or !$snapshot.result.terminal.draft.can_stage) {
        throw 'PAIRED_PARTIAL_PROJECTION_MISMATCH'
    }
    $receipt.checks += 'rpc_webui_visible','native_webview_attached','webui_requires_bound_conversation','both_panes_visible'
    $receipt.checks += 'paired_snapshot_returns_terminal_and_webui_status'

    $receipt.phase = 'terminal-observation'
    $textRead = @('sessions-local-terminal-read','--endpoint',$endpoint,'--session',$session)
    $before = Invoke-Cli $textRead
    if (!$before.terminal.draft.can_stage -or $before.state.terminal_phase -ne 'Ready' -or $before.terminal.last_output) {
        throw 'TERMINAL_DRAFT_PRECONDITION_FAILED'
    }
    $command = 'Write-Output LOCAL_CONTROL_FIXTURE'
    $stage = @{jsonrpc='2.0'; id=8; method='sessions/local/terminal/stage'; params=@{
        endpoint=$endpoint; session=$session; revision=$before.terminal.draft.revision; text=$command
    }}
    $staged = ([string][char]0xFEFF + $command) | & $runtime $AutomationDll sessions-local-terminal-stage `
        --endpoint $endpoint --session $session --revision $before.terminal.draft.revision | ConvertFrom-Json
    if (!$staged.ok -or $staged.value.status -ne 'STAGED' -or $staged.value.terminal.draft.content.text -cne $command -or
        $staged.value.state.terminal_phase -ne 'Ready' -or $staged.value.terminal.last_output) {
        throw 'TERMINAL_DRAFT_STAGING_MISMATCH'
    }
    $replay = Invoke-Agent $stage
    if ($replay.error.data.type -ne 'STALE_DRAFT') { throw 'TERMINAL_DRAFT_REPLAY_NOT_REFUSED' }
    $receipt.checks += 'cli_terminal_stages_without_running_or_bom','rpc_stale_draft_refused'
    Invoke-DesktopControl 'Terminal.PasteDraft'
    $input = Wait-DesktopControl 'Terminal.CommandInput'
    if ($input.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -ne $command) {
        throw 'TERMINAL_DRAFT_NOT_VISIBLE_AFTER_PASTE'
    }
    Invoke-DesktopControl 'Terminal.Run'
    $deadline.Restart()
    do {
        $status = Invoke-Cli $read
        if ($status.state.terminal_phase -eq 'Exited') { break }
        Start-Sleep -Milliseconds 150
    } while ($deadline.Elapsed.TotalSeconds -lt 20)
    if ($status.state.terminal_phase -ne 'Exited' -or $status.state.terminal_exit_code -ne 0 -or
        $status.state.terminal_command_id -notmatch '^[a-f0-9]{32}$') {
        throw 'REMOTE_TERMINAL_EXIT_UNVERIFIED'
    }
    $output = Invoke-Cli $textRead
    if ($output.state.terminal_command_id -ne $status.state.terminal_command_id -or
        $output.terminal.last_output.text.Trim() -ne 'LOCAL_CONTROL_FIXTURE') {
        throw 'TERMINAL_OUTPUT_MISMATCH'
    }
    $receipt.checks += 'human_terminal_exit_observed_by_cli','terminal_output_available_to_client'

    $receipt.phase = 'terminal-cursor'
    $previousCommand = $status.state.terminal_command_id
    $input = Wait-DesktopControl 'Terminal.CommandInput' -Enabled
    $input.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue("Write-Output ('A' * 9000)")
    Invoke-DesktopControl 'Terminal.Run'
    $deadline.Restart()
    do {
        $status = Invoke-Cli $read
        if ($status.state.terminal_command_id -ne $previousCommand -and $status.state.terminal_phase -eq 'Exited') { break }
        Start-Sleep -Milliseconds 150
    } while ($deadline.Elapsed.TotalSeconds -lt 20)
    if ($status.state.terminal_command_id -eq $previousCommand -or $status.state.terminal_phase -ne 'Exited' -or
        $status.state.terminal_exit_code -ne 0) { throw 'CURSOR_COMMAND_EXIT_UNVERIFIED' }
    $commandId = $status.state.terminal_command_id
    $outputArgs = @('sessions-local-terminal-output','--endpoint',$endpoint,'--session',$session,'--command')
    Invoke-Cli ($outputArgs + @($previousCommand,'--cursor','0')) 'COMMAND_MISMATCH'
    $firstPage = Invoke-Cli ($outputArgs + @($commandId,'--cursor','0'))
    $next = $firstPage.terminal_output.next_cursor
    $secondPage = Invoke-Agent @{jsonrpc='2.0'; id=10; method='sessions/local/terminal/output'; params=@{
        endpoint=$endpoint; session=$session; command_id=$commandId; cursor=$next
    }}
    $chunk = $secondPage.result.terminal_output
    if ($firstPage.state.terminal_phase -ne 'Exited' -or $firstPage.terminal_output.from_cursor -ne 0 -or
        !$firstPage.terminal_output.more -or $firstPage.terminal_output.gap -or $next -ne 8192 -or
        $secondPage.result.state.terminal_command_id -ne $commandId -or $chunk.from_cursor -ne $next -or
        $chunk.more -or $chunk.gap -or
        ($firstPage.terminal_output.text + $chunk.text) -cne (('A' * 9000) + [Environment]::NewLine)) {
        throw 'COMMAND_OUTPUT_PAGING_MISMATCH'
    }
    Invoke-Cli ($outputArgs + @($commandId,'--cursor',($chunk.next_cursor + 1).ToString())) 'INVALID_OUTPUT_CURSOR'
    Invoke-DesktopControl 'Terminal.Clear'
    $cleared = Invoke-Cli ($outputArgs + @($commandId,'--cursor','0'))
    if (!$cleared.terminal_output.gap -or $cleared.terminal_output.from_cursor -ne $chunk.next_cursor -or
        $cleared.terminal_output.next_cursor -ne $chunk.next_cursor -or $cleared.terminal_output.text) {
        throw 'CLEARED_OUTPUT_GAP_NOT_REPORTED'
    }
    $receipt.checks += 'cli_rpc_command_output_pages','old_command_and_future_cursor_refused','clear_reports_cursor_gap'

    $receipt.phase = 'revocation'
    Invoke-DesktopControl 'Sessions.LocalControl'
    Invoke-Cli $read 'ENDPOINT_UNAVAILABLE'
    Invoke-DesktopControl 'Sessions.LocalControl'
    $replacement = Read-ControlEndpoint
    if ($replacement -eq $endpoint) { throw 'ENDPOINT_REUSED' }
    $null = Invoke-Cli @('sessions-local-show','--endpoint',$replacement,'--session',$session,'--pane','ledger')
    $secondTitle = Wait-DesktopControl 'Sessions.NewTitle'
    $secondTitle.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('Second disposable session')
    Invoke-DesktopControl 'Sessions.Create'
    Invoke-Cli @('sessions-local-read','--endpoint',$replacement) 'ENDPOINT_UNAVAILABLE'
    Invoke-DesktopControl 'Sessions.LocalControl'
    $replacement = Read-ControlEndpoint
    $other = Invoke-Cli @('sessions-local-read','--endpoint',$replacement)
    if ($other.state.session -eq $session) { throw 'OTHER_SESSION_NOT_SELECTED' }
    $chatTab = Wait-DesktopControl 'Tab.ChatGPT'
    $chatTab.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Cli @('sessions-local-read','--endpoint',$replacement) 'ENDPOINT_UNAVAILABLE'
    $receipt.checks += 'disable_revokes','reenable_rotates','selection_change_revokes','tab_exit_revokes'
    $receipt.passed = $true
    $receipt.phase = 'verified'
} finally {
    try {
        if ($desktop) {
            try {
                if (!$desktop.HasExited) {
                    $null = $desktop.CloseMainWindow()
                    if (!$desktop.WaitForExit(6000)) {
                        if (!$desktop.HasExited) { $desktop.Kill() }
                        if (!$desktop.WaitForExit(4000)) { throw 'DESKTOP_CLEANUP_UNVERIFIED' }
                    }
                }
            } finally { $desktop.Dispose() }
        }
    } catch {
        if ($receipt.passed) {
            $receipt.passed = $false
            $receipt.phase = 'cleanup'
        }
        throw
    } finally {
        $receipt | ConvertTo-Json | Set-Content -LiteralPath $ReceiptPath -Encoding utf8
    }
}

# The final CLI refusal is intentional. Return the test outcome to the runner.
exit 0
