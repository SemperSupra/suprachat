param(
    [Parameter(Mandatory)][string]$ReceiptPath,
    [string]$DotNet = 'dotnet',
    [string]$DesktopExe,
    [string]$AutomationDll,
    [switch]$SharedArchiveProbe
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

function Read-InteractionValue([string]$AutomationId) {
    $control = Wait-DesktopControl $AutomationId -Enabled
    return $control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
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

function Assert-LostMutationReply([switch]$Rpc) {
    $endpoint = 'suprachat-sessions-' + [guid]::NewGuid().ToString('N')
    $session = [guid]::NewGuid().ToString('N')
    $server = [IO.Pipes.NamedPipeServerStream]::new($endpoint, [IO.Pipes.PipeDirection]::InOut, 1,
        [IO.Pipes.PipeTransmissionMode]::Byte,
        ([IO.Pipes.PipeOptions]::Asynchronous -bor [IO.Pipes.PipeOptions]::CurrentUserOnly))
    $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(5))
    $probe = $null
    try {
        $start = [Diagnostics.ProcessStartInfo]::new($runtime)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
        $start.ArgumentList.Add($AutomationDll)
        if ($Rpc) {
            $start.ArgumentList.Add('stdio')
            $operation = 'terminal/stage'
            $expected = 'DRAFT_STATE_UNKNOWN'
        } else {
            foreach ($argument in @('sessions-local-show', '--endpoint', $endpoint, '--session', $session, '--pane', 'split')) {
                $start.ArgumentList.Add($argument)
            }
            $operation = 'show'
            $expected = 'PANE_STATE_UNKNOWN'
        }
        $probe = [Diagnostics.Process]::Start($start)
        $stdout = $probe.StandardOutput.ReadToEndAsync()
        $stderr = $probe.StandardError.ReadToEndAsync()
        if ($Rpc) {
            $request = @{jsonrpc='2.0'; id=42; method='sessions/local/terminal/stage'; params=@{
                endpoint=$endpoint; session=$session; revision=[guid]::NewGuid().ToString('N'); text='disposable fixture'
            }}
            $probe.StandardInput.WriteLine(($request | ConvertTo-Json -Compress))
        }
        $probe.StandardInput.Close()
        $server.WaitForConnectionAsync($deadline.Token).GetAwaiter().GetResult()
        $header = [byte[]]::new(4)
        $server.ReadExactlyAsync($header, 0, $header.Length, $deadline.Token).AsTask().GetAwaiter().GetResult()
        $length = [BitConverter]::ToInt32($header, 0)
        if ($length -lt 1 -or $length -gt 1024) { throw 'LOST_REPLY_INVALID_FRAME' }
        $frame = [byte[]]::new($length)
        $server.ReadExactlyAsync($frame, 0, $frame.Length, $deadline.Token).AsTask().GetAwaiter().GetResult()
        $received = [Text.Encoding]::UTF8.GetString($frame) | ConvertFrom-Json
        if ($received.operation -ne $operation -or $received.session -ne $session) { throw 'LOST_REPLY_WRONG_REQUEST' }
        $server.Disconnect()
        if (!$probe.WaitForExit(6000)) { throw 'LOST_REPLY_CLIENT_TIMEOUT' }
        $reply = $stdout.GetAwaiter().GetResult() | ConvertFrom-Json
        $null = $stderr.GetAwaiter().GetResult()
        if ($Rpc) {
            if ($probe.ExitCode -ne 0 -or $reply.id -ne 42 -or $reply.error.data.type -ne $expected) {
                throw 'LOST_REPLY_RPC_CLASSIFICATION'
            }
        } elseif ($probe.ExitCode -ne 4 -or $reply.ok -or $reply.error.code -ne $expected) {
            throw 'LOST_REPLY_CLI_CLASSIFICATION'
        }
        if ($reply.error.message -notmatch 'may have changed' -or $reply.error.message -notmatch 'Read the affected surface') {
            throw 'LOST_REPLY_UNSAFE_OUTCOME_MESSAGE'
        }
    } finally {
        $server.Dispose()
        $deadline.Dispose()
        if ($probe) {
            if (!$probe.HasExited) { $probe.Kill(); $null = $probe.WaitForExit(4000) }
            $probe.Dispose()
        }
    }
}

$desktop = $null
$ledger = $null
try {
    if (!$SharedArchiveProbe) {
        $receipt.phase = 'lost-reply-outcome'
        Assert-LostMutationReply
        Assert-LostMutationReply -Rpc
        $receipt.checks += 'lost_mutation_reply_preserves_unknown_cli_and_rpc'
    }
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $DesktopExe
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['DOTNET_ROOT'] = (Split-Path -Parent $runtime)
    $start.EnvironmentVariables['SUPRACHAT_INITIAL_TAB'] = 'Sessions'
    $start.EnvironmentVariables['WEBVIEW2_USER_DATA_FOLDER'] = $profile
    $start.EnvironmentVariables['WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS'] = '--disable-background-networking --host-resolver-rules="MAP * ~NOTFOUND"'
    if ($SharedArchiveProbe) {
        $receipt.phase = 'shared-authority-start'
        $reservation = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
        $reservation.Start()
        try { $port = $reservation.LocalEndpoint.Port } finally { $reservation.Stop() }
        $ledgerBase = "http://127.0.0.1:$port"
        $token = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
        $headers = @{ Authorization = "Bearer $token" }
        $owner = [Diagnostics.ProcessStartInfo]::new()
        $owner.FileName = $runtime
        $owner.Arguments = ('"{0}" session-ledger-host --port {1}' -f $AutomationDll, $port)
        $owner.UseShellExecute = $false
        $owner.CreateNoWindow = $true
        foreach ($process in $owner, $start) {
            $process.EnvironmentVariables['SUPRACHAT_W6_DISPOSABLE_ONLY'] = 'yes'
            $process.EnvironmentVariables['SUPRACHAT_LEDGER_TOKEN'] = $token
            $process.EnvironmentVariables.Remove('SUPRACHAT_LEDGER_STORE')
            $process.EnvironmentVariables.Remove('SUPRACHAT_W12_SCOPED_WRITES')
        }
        $start.EnvironmentVariables['SUPRACHAT_W6_GUI_PORT'] = [string]$port
        $ledger = [Diagnostics.Process]::Start($owner)
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        $health = $null
        do {
            if ($ledger.HasExited) { throw 'SHARED_AUTHORITY_EXITED' }
            try { $health = Invoke-RestMethod "$ledgerBase/v1/health" -Headers $headers -TimeoutSec 2 }
            catch { Start-Sleep -Milliseconds 150 }
        } while (!$health -and $deadline.Elapsed.TotalSeconds -lt 15)
        if ($health.schema -ne 'suprachat-w6-loopback-session-host/v1') { throw 'SHARED_AUTHORITY_UNAVAILABLE' }
    }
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

    if ($SharedArchiveProbe) {
        $receipt.phase = 'external-archive'
        $draftRead = @('sessions-local-terminal-read', '--endpoint', $endpoint, '--session', $session)
        $draft = (Invoke-Cli $draftRead).terminal.draft
        if (!$draft.can_stage) { throw 'ARCHIVE_PROBE_DRAFT_NOT_EMPTY' }
        $snapshot = Invoke-RestMethod "$ledgerBase/v1/sessions/$session" -Headers $headers -TimeoutSec 2
        $change = @{
            idempotencyKey = 'external-archive'; audience = 'automation'; sessionId = $session
            operation = 'archive'; expectedVersion = $snapshot.version
        }
        $post = @{
            Uri = "$ledgerBase/v1/sessions/change"; Method = 'Post'; Headers = $headers
            ContentType = 'application/json'; TimeoutSec = 2
        }
        $archived = Invoke-RestMethod @post -Body ($change | ConvertTo-Json -Compress)
        if (!$archived.applied -or !$archived.session.isArchived -or (Read-ControlEndpoint) -ne $endpoint) {
            throw 'EXTERNAL_ARCHIVE_DID_NOT_LEAVE_CACHED_ENDPOINT'
        }
        $result = Invoke-Agent @{jsonrpc='2.0'; id=20; method='sessions/local/terminal/stage'; params=@{
            endpoint=$endpoint; session=$session; revision=$draft.revision; text='disposable archived draft'
        }}
        if ($result.id -ne 20 -or $result.error.data.type -ne 'SESSION_REVOKED') {
            throw 'ARCHIVED_SESSION_STAGE_NOT_REFUSED'
        }
        Invoke-Cli $read 'ENDPOINT_UNAVAILABLE'
        $change.idempotencyKey = 'external-restore'
        $change.operation = 'restore'
        $change.expectedVersion = $archived.session.version
        $restored = Invoke-RestMethod @post -Body ($change | ConvertTo-Json -Compress)
        if (!$restored.applied -or $restored.session.isArchived) { throw 'EXTERNAL_RESTORE_FAILED' }
        Invoke-Cli $read 'ENDPOINT_UNAVAILABLE'
        $consent = Wait-DesktopControl 'Sessions.LocalControl.TextAccess' -Enabled
        $consent.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        Invoke-DesktopControl 'Sessions.LocalControl'
        $fresh = Read-ControlEndpoint
        $restoredDraft = (Invoke-Cli @('sessions-local-terminal-read', '--endpoint', $fresh, '--session', $session)).terminal.draft
        if ($fresh -eq $endpoint -or !$restoredDraft.can_stage -or $restoredDraft.content.text) {
            throw 'RESTORE_PRESERVED_STALE_CONSENT_OR_MUTATED_DRAFT'
        }
        $receipt.checks += 'shared_authority_archive', 'rpc_rejects_archived_mutation', 'cli_old_endpoint_retired',
            'restore_requires_new_consent', 'refused_draft_remains_empty'

        $receipt.phase = 'archive-and-restore-between-requests'
        $change.idempotencyKey = 'external-rename'
        $change.operation = 'set-title'
        $change.value = 'Renamed by the shared authority'
        $change.expectedVersion = $restored.session.version
        $renamed = Invoke-RestMethod @post -Body ($change | ConvertTo-Json -Compress)
        $freshRead = @('sessions-local-read', '--endpoint', $fresh)
        if (!$renamed.applied -or $renamed.session.lifecycleVersion -ne $restored.session.lifecycleVersion -or
            !(Invoke-Cli $freshRead).state.text_access) { throw 'RENAME_REVOKED_EXISTING_CONSENT' }
        $change.Remove('value')
        $change.idempotencyKey = 'unseen-archive'
        $change.operation = 'archive'
        $change.expectedVersion = $renamed.session.version
        $unseenArchive = Invoke-RestMethod @post -Body ($change | ConvertTo-Json -Compress)
        $change.idempotencyKey = 'unseen-restore'
        $change.operation = 'restore'
        $change.expectedVersion = $unseenArchive.session.version
        $unseenRestore = Invoke-RestMethod @post -Body ($change | ConvertTo-Json -Compress)
        if (!$unseenArchive.session.isArchived -or !$unseenRestore.applied -or $unseenRestore.session.isArchived -or
            $unseenRestore.session.lifecycleVersion -le $renamed.session.lifecycleVersion -or (Read-ControlEndpoint) -ne $fresh) {
            throw 'UNSEEN_LIFECYCLE_ROUNDTRIP_INVALID'
        }
        $result = Invoke-Agent @{jsonrpc='2.0'; id=21; method='sessions/local/terminal/stage'; params=@{
            endpoint=$fresh; session=$session; revision=$restoredDraft.revision; text='disposable lifecycle draft'
        }}
        if ($result.id -ne 21 -or $result.error.data.type -ne 'SESSION_REVOKED') {
            throw 'OLD_CONSENT_REUSED_AFTER_UNSEEN_RESTORE'
        }
        Invoke-Cli $freshRead 'ENDPOINT_UNAVAILABLE'
        $consent = Wait-DesktopControl 'Sessions.LocalControl.TextAccess' -Enabled
        $consent.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        Invoke-DesktopControl 'Sessions.LocalControl'
        $reopened = Read-ControlEndpoint
        $empty = (Invoke-Cli @('sessions-local-terminal-read', '--endpoint', $reopened, '--session', $session)).terminal.draft
        if ($reopened -eq $fresh -or !$empty.can_stage -or $empty.content.text) {
            throw 'UNSEEN_RESTORE_MUTATED_DRAFT'
        }
        $receipt.checks += 'metadata_rename_keeps_consent', 'unseen_archive_restore_fences_staging', 'fresh_consent_after_lifecycle_change'
        $receipt.passed = $true
        $receipt.phase = 'verified'
        exit 0
    }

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
    if (!$before.terminal.draft.can_stage -or $before.state.terminal_phase -ne 'Ready' -or
        $before.state.terminal_observation -or $before.terminal.last_output) {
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
    $observation = $output.state.terminal_observation
    if ($output.state.terminal_command_id -ne $status.state.terminal_command_id -or
        !$observation.process_exit_observed -or !$observation.stdout_eof_observed -or !$observation.stderr_eof_observed -or
        $output.terminal.last_output.text.Trim() -ne 'LOCAL_CONTROL_FIXTURE') {
        throw 'TERMINAL_OUTPUT_MISMATCH'
    }
    $receipt.checks += 'human_terminal_exit_observed_by_cli','terminal_output_available_to_client'

    $receipt.phase = 'interaction-log'
    Invoke-DesktopControl 'Sessions.InteractionLog'
    Invoke-DesktopControl 'InteractionLog.ShowEditor'
    Invoke-DesktopControl 'InteractionLog.LoadTerminal'
    if ((Read-InteractionValue 'InteractionLog.Prompt') -cne $command -or
        (Read-InteractionValue 'InteractionLog.Response').Trim() -cne 'LOCAL_CONTROL_FIXTURE') {
        throw 'INTERACTION_LOG_TERMINAL_PREVIEW_MISMATCH'
    }
    Invoke-DesktopControl 'InteractionLog.Save'
    if ((Read-InteractionValue 'InteractionLog.SavedPrompt') -cne $command -or
        (Read-InteractionValue 'InteractionLog.SavedResponse').Trim() -cne 'LOCAL_CONTROL_FIXTURE') {
        throw 'INTERACTION_LOG_TERMINAL_SAVE_MISMATCH'
    }
    Invoke-DesktopControl 'InteractionLog.ShowEditor'
    $prompt = Wait-DesktopControl 'InteractionLog.Prompt' -Enabled
    $prompt.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('Synthetic WebUI prompt')
    $response = Wait-DesktopControl 'InteractionLog.Response' -Enabled
    $response.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('Synthetic WebUI response')
    $work = Wait-DesktopControl 'InteractionLog.WorkItem' -Enabled
    $work.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('fixture#1')
    Invoke-DesktopControl 'InteractionLog.Save'
    if ((Read-InteractionValue 'InteractionLog.SavedPrompt') -cne 'Synthetic WebUI prompt' -or
        (Read-InteractionValue 'InteractionLog.SavedResponse') -cne 'Synthetic WebUI response') {
        throw 'INTERACTION_LOG_WEBUI_SAVE_MISMATCH'
    }
    Invoke-DesktopControl 'InteractionLog.Close'
    $receipt.checks += 'uia_local_webui_terminal_log_saved'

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
    $pageObservation = $secondPage.result.state.terminal_observation
    if ($firstPage.state.terminal_phase -ne 'Exited' -or $firstPage.terminal_output.from_cursor -ne 0 -or
        !$firstPage.terminal_output.more -or $firstPage.terminal_output.gap -or $next -ne 8192 -or
        $secondPage.result.state.terminal_command_id -ne $commandId -or $chunk.from_cursor -ne $next -or
        !$pageObservation.process_exit_observed -or !$pageObservation.stdout_eof_observed -or !$pageObservation.stderr_eof_observed -or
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
    $receipt.checks += 'cli_rpc_shell_exit_separate_from_stdout_and_stderr'

    $receipt.phase = 'uia-terminal-job-stop'
    $input = Wait-DesktopControl 'Terminal.CommandInput' -Enabled
    $input.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue(
        "Write-Output 'LOCAL_CONTROL_STOP_READY'; Start-Sleep -Seconds 40")
    Invoke-DesktopControl 'Terminal.Run'
    $deadline.Restart()
    do {
        $running = Invoke-Cli $textRead
        $stopMarker = ([string]$running.terminal.last_output.text).Trim()
        if ($running.state.terminal_phase -eq 'Running' -and
            $stopMarker -eq 'LOCAL_CONTROL_STOP_READY') { break }
        Start-Sleep -Milliseconds 150
    } while ($deadline.Elapsed.TotalSeconds -lt 15)
    if ($running.state.terminal_phase -ne 'Running' -or
        $running.state.terminal_command_id -eq $commandId -or
        $stopMarker -ne 'LOCAL_CONTROL_STOP_READY') {
        throw 'UIA_STOP_COMMAND_NOT_RUNNING'
    }
    Invoke-DesktopControl 'Terminal.Stop'
    $deadline.Restart()
    do {
        $stopped = Invoke-Cli $read
        $pill = Find-DesktopControl 'Terminal.StatusPill'
        if ($stopped.state.terminal_phase -eq 'ScopeStopped' -and $pill -and
            $pill.Current.Name -eq 'Terminal job stopped') { break }
        Start-Sleep -Milliseconds 150
    } while ($deadline.Elapsed.TotalSeconds -lt 15)
    $stoppedObservation = $stopped.state.terminal_observation
    if ($stopped.state.terminal_phase -ne 'ScopeStopped' -or
        $stopped.state.terminal_command_id -ne $running.state.terminal_command_id -or
        !$stoppedObservation.process_exit_observed -or !$stoppedObservation.stdout_eof_observed -or
        !$stoppedObservation.stderr_eof_observed -or !$stoppedObservation.scope_empty_observed -or
        !$pill -or $pill.Current.IsOffscreen -or $pill.Current.Name -ne 'Terminal job stopped' -or
        $pill.Current.HelpText -notlike '*terminal job is empty*') {
        throw 'UIA_AND_CLI_TERMINAL_STOP_UNVERIFIED'
    }
    $receipt.checks += 'uia_stop_matches_cli_job_and_stream_observation'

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
        try {
            if ($ledger) {
                try {
                    if (!$ledger.HasExited) { $ledger.Kill() }
                    if (!$ledger.WaitForExit(4000)) { throw 'SHARED_AUTHORITY_CLEANUP_UNVERIFIED' }
                } finally { $ledger.Dispose() }
            }
        } catch {
            $receipt.passed = $false
            $receipt.phase = 'shared-authority-cleanup'
            throw
        } finally {
            $receipt | ConvertTo-Json | Set-Content -LiteralPath $ReceiptPath -Encoding utf8
        }
    }
}

# The final CLI refusal is intentional. Return the test outcome to the runner.
exit 0
