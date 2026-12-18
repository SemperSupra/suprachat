#requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$tool = Join-Path (Split-Path -Parent $PSScriptRoot) 'Get-RedactedUiaFailureReceipt.ps1'
$temp = Join-Path ([IO.Path]::GetTempPath()) ('suprachat-r54-uia-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp -Force | Out-Null
try {
    $startup = Join-Path $temp 'startup.txt'
    $stdout = Join-Path $temp 'stdout.txt'
    $stderr = Join-Path $temp 'stderr.txt'
    $events = Join-Path $temp 'events.jsonl'
    $ts = '2026-11-28T08:00:01.0000000+00:00 '
    @(
        ($ts + 'managed-main-entered framework=10 os=synthetic'),
        ($ts + 'lifecycle-stage=MainWindowAssigned'),
        ($ts + 'chat-webview-stage=Attached mount-epoch=2 seq=1'),
        ($ts + 'chat-webview-stage=EnvironmentConfigured mount-epoch=2 seq=2'),
        ($ts + 'fatal-components outer=AVALONIA_BASE inner=WEBVIEW2 inner-kind=COM truncated=NO'),
        ($ts + 'fatal-startup-exception'),
        ($ts + 'System.InvalidOperationException: TOKEN-SECRET-DO-NOT-EMIT'),
        ($ts + 'chat-webview-stage=NavigationSucceeded mount-epoch=3 seq=3'),
        'at C:\SENSITIVE-USERNAME\private\source.cs'
    ) | Set-Content -LiteralPath $startup -Encoding UTF8
    'PRIVATE-USER-STDOUT-SECRET' | Set-Content -LiteralPath $stdout -Encoding UTF8
    'COOKIE-PRIVATE-STDERR-SECRET' | Set-Content -LiteralPath $stderr -Encoding UTF8
    @('{"private":"SECRET-EVENT-1"}','{"private":"SECRET-EVENT-2"}') |
        Set-Content -LiteralPath $events -Encoding UTF8
    $raw = & $tool -StartupLog $startup -StdoutLog $stdout -StderrLog $stderr -EventLog $events
    $d = $raw | ConvertFrom-Json
    if ($d.schema -ne 'suprachat-redacted-uia-startup-observation/v3' -or
        -not $d.startup_log_present -or -not $d.managed_main_entered_observed -or
        -not $d.fatal_startup_exception_marker_observed -or
        $d.desktop_lifetime_returned_observed -or $d.exception_category_observed -cne 'INVALID_OPERATION' -or
        $d.last_pre_fatal_lifecycle_stage -cne 'MainWindowAssigned' -or
        $d.last_pre_fatal_chat_webview_stage -cne 'EnvironmentConfigured' -or
        $d.last_pre_fatal_chat_webview_mount_epoch -ne 2 -or
        $d.pre_fatal_chat_webview_observation_count -ne 2 -or $d.pre_fatal_chat_webview_sequence_invalid -or
        $d.pre_fatal_chat_webview_observations.Count -ne 2 -or
        $d.pre_fatal_chat_webview_observations[0].stage -cne 'Attached' -or
        $d.pre_fatal_chat_webview_observations[1].stage -cne 'EnvironmentConfigured' -or
        $d.pre_fatal_chat_webview_observations[1].sequence -ne 2 -or
        $d.pre_fatal_chat_webview_observations[1].mount_epoch -ne 2 -or
        $d.outer_throw_component_observed -cne 'AVALONIA_BASE' -or
        $d.inner_throw_component_observed -cne 'WEBVIEW2' -or
        $d.inner_exception_category_observed -cne 'COM' -or $d.inner_chain_truncated -ne $false -or
        $d.diagnostic_event_count_capped -ne 2 -or $d.root_cause -ne 'UNKNOWN' -or
        $d.ui_automation_passed -or $d.failed_qualification_gate_waived -or $d.credential_or_raw_log_exported) {
        throw 'Redacted startup receipt contract failed'
    }
    foreach ($secret in @('TOKEN-SECRET','SENSITIVE-USERNAME','COOKIE-PRIVATE','PRIVATE-USER','SECRET-EVENT','source.cs','PrivatePath')) {
        if ($raw.Contains($secret)) { throw 'Raw secret leaked into receipt' }
    }
    foreach ($bad in @(
        'chat-webview-stage=NavigationFailed mount-epoch=99 seq=2',
        'chat-webview-stage=PrivatePath mount-epoch=2 seq=2',
        'chat-webview-stage=NavigationFailed mount-epoch=2 seq=3',
        'chat-webview-stage=NavigationFailed mount-epoch=2 seq=1',
        'chat-webview-stage=NavigationFailed mount-epoch=2 seq=2 secret=PRIVATE'
    )) {
        @(
            ($ts + 'chat-webview-stage=Attached mount-epoch=2 seq=1'),
            ($ts + $bad),
            ($ts + 'fatal-startup-exception'),
            ($ts + 'fatal-exception-kind=COM')
        ) | Set-Content -LiteralPath $startup -Encoding UTF8
        $d = & $tool -StartupLog $startup | ConvertFrom-Json
        if (-not $d.pre_fatal_chat_webview_sequence_invalid -or $d.pre_fatal_chat_webview_observation_count -ne 0 -or
            $d.pre_fatal_chat_webview_observations.Count -ne 0 -or
            $d.last_pre_fatal_chat_webview_stage -cne 'UNAVAILABLE' -or $null -ne $d.last_pre_fatal_chat_webview_mount_epoch) {
            throw 'INVALID_WEBVIEW_SEQUENCE_ACCEPTED'
        }
    }
    $boundedLines = @(1..64 | ForEach-Object { $ts + "chat-webview-stage=Attached mount-epoch=2 seq=$_" })
    $fatalLines = @(($ts + 'fatal-startup-exception'), ($ts + 'fatal-exception-kind=COM'))
    ($boundedLines + $fatalLines) | Set-Content -LiteralPath $startup -Encoding UTF8
    $d = & $tool -StartupLog $startup | ConvertFrom-Json
    if (-not $d.pre_fatal_chat_webview_observation_limit_reached -or $d.pre_fatal_chat_webview_observation_count -ne 64 -or
        $d.pre_fatal_chat_webview_observations.Count -ne 64 -or $d.pre_fatal_chat_webview_observations[63].sequence -ne 64) {
        throw 'WEBVIEW_SEQUENCE_LIMIT_NOT_REPORTED'
    }
    ($boundedLines + ($ts + 'chat-webview-stage=Attached mount-epoch=2 seq=65') + $fatalLines) |
        Set-Content -LiteralPath $startup -Encoding UTF8
    $d = & $tool -StartupLog $startup | ConvertFrom-Json
    if (-not $d.pre_fatal_chat_webview_sequence_invalid -or $d.pre_fatal_chat_webview_observation_count -ne 0) {
        throw 'OVER_LIMIT_WEBVIEW_SEQUENCE_ACCEPTED'
    }
    # Source-derived fixed exception kind is authoritative only when directly
    # adjacent to the fatal event, and must never leak the following raw text.
    foreach ($fixed in @(
        @{ token = 'COM'; expected = 'COM' },
        @{ token = 'TYPE_INITIALIZATION'; expected = 'TYPE_INITIALIZATION' },
        @{ token = 'OTHER_OR_UNRECOGNIZED'; expected = 'OTHER_OR_UNRECOGNIZED' },
        @{ token = 'PRIVATE_KIND'; expected = 'UNAVAILABLE' }
    )) {
        @(
            ($ts + 'fatal-startup-exception'),
            ($ts + 'fatal-exception-kind=' + $fixed.token),
            ($ts + 'PRIVATE-RAW-EXCEPTION-SECRET')
        ) | Set-Content -LiteralPath $startup -Encoding UTF8
        $rawFixed = & $tool -StartupLog $startup
        $found = $rawFixed | ConvertFrom-Json
        if ($found.exception_category_observed -cne $fixed.expected -or
            -not $found.fatal_startup_exception_marker_observed -or
            $found.root_cause -ne 'UNKNOWN' -or $found.ui_automation_passed -or
            $rawFixed -match 'PRIVATE-RAW|PRIVATE_KIND') {
            throw 'FIXED_FATAL_KIND_PRIVACY_OR_CONTRACT_FAILED'
        }
    }
    # Forged marker without producer timestamp is unavailable, not trusted.
    @('fatal-startup-exception', 'fatal-exception-kind=COM') |
        Set-Content -LiteralPath $startup -Encoding UTF8
    $unbound = (& $tool -StartupLog $startup | ConvertFrom-Json)
    if ($unbound.exception_category_observed -ne 'UNAVAILABLE' -or
        $unbound.fatal_startup_exception_marker_observed) {
        throw 'UNSTAMPED_FIXED_FATAL_KIND_ACCEPTED'
    }
    $absent = (& $tool -StartupLog (Join-Path $temp 'absent.txt') | ConvertFrom-Json)
    if ($absent.startup_log_present -or $absent.fatal_startup_exception_marker_observed -or
        $absent.exception_category_observed -ne 'UNAVAILABLE') { throw 'Missing observations were fabricated' }
    $large = Join-Path $temp 'large.txt'
    [IO.File]::WriteAllText($large,('private-payload' * 100000))
    $bounded = (& $tool -StartupLog $large | ConvertFrom-Json)
    if (-not $bounded.startup_log_oversized -or $bounded.fatal_startup_exception_marker_observed -or
        $bounded.exception_category_observed -ne 'UNAVAILABLE') { throw 'Oversized input was parsed' }
    $cases = @(
        @{ lines = @(($ts + 'fatal-startup-exception'), ($ts + 'System.SECRET_IN_NAMESPACEException: payload')); category = 'OTHER_OR_UNRECOGNIZED'; fatal = $true },
        @{ lines = @(($ts + 'fatal-startup-exception'), ($ts + 'Microsoft.SECRET_IN_NAMESPACEException: payload')); category = 'OTHER_OR_UNRECOGNIZED'; fatal = $true },
        @{ lines = @(($ts + 'fatal-startup-exception'), ($ts + 'Avalonia.SECRET_IN_NAMESPACEException: payload')); category = 'OTHER_OR_UNRECOGNIZED'; fatal = $true },
        @{ lines = @(($ts + 'message contains fatal-startup-exception'), ($ts + 'System.InvalidOperationException: payload')); category = 'UNAVAILABLE'; fatal = $false },
        @{ lines = @(($ts + 'fatal-startup-exception'), 'unstructured stack text', ($ts + 'System.InvalidOperationException: payload')); category = 'UNAVAILABLE'; fatal = $true },
        @{ lines = @(($ts + 'fatal-startup-exception'), ($ts + 'System.InvalidOperationException: payload'), ($ts + 'fatal-startup-exception')); category = 'AMBIGUOUS_MARKERS'; fatal = $true },
        @{ lines = @(($ts + 'fatal-startup-exception'), ($ts + 'System.Runtime.InteropServices.COMException: payload')); category = 'COM'; fatal = $true },
        @{ lines = @(($ts + 'desktop-lifetime-returned')); category = 'UNAVAILABLE'; fatal = $false }
    )
    foreach ($case in $cases) {
        $case.lines | Set-Content -LiteralPath $startup -Encoding UTF8
        $receipt = & $tool -StartupLog $startup
        $parsed = $receipt | ConvertFrom-Json
        if ($parsed.exception_category_observed -cne $case.category -or
            $parsed.fatal_startup_exception_marker_observed -ne $case.fatal -or
            $parsed.root_cause -ne 'UNKNOWN' -or $parsed.ui_automation_passed -or
            $receipt -match 'SECRET_IN_NAMESPACE|payload') {
            throw 'Fixed exception-category privacy/attribution contract failed'
        }
    }
    # Unknown component/stage tokens and marker-like exception messages cannot escape.
    @(
        ($ts + 'lifecycle-stage=PRIVATESTAGE'),
        ($ts + 'fatal-components outer=PRIVATE_COMPONENT inner=WEBVIEW2 inner-kind=COM truncated=NO'),
        ($ts + 'fatal-startup-exception'),
        ($ts + 'System.InvalidOperationException: payload'),
        ($ts + 'lifecycle-stage=MainWindowAssigned'),
        ($ts + 'fatal-components outer=APP inner=NONE inner-kind=NONE truncated=NO')
    ) | Set-Content -LiteralPath $startup -Encoding UTF8
    $raw = & $tool -StartupLog $startup
    $d = $raw | ConvertFrom-Json
    if ($d.last_pre_fatal_lifecycle_stage -ne 'UNAVAILABLE' -or
        $d.outer_throw_component_observed -ne 'UNAVAILABLE' -or $raw -match 'PRIVATE') {
        throw 'UNTRUSTED_COMPONENT_MARKER_ACCEPTED'
    }
    # A valid-looking marker without a matching fatal event is not evidence.
    @(
        ($ts + 'lifecycle-stage=MainWindowAssigned'),
        ($ts + 'fatal-components outer=APP inner=NONE inner-kind=NONE truncated=NO')
    ) | Set-Content -LiteralPath $startup -Encoding UTF8
    $d = (& $tool -StartupLog $startup | ConvertFrom-Json)
    if ($d.outer_throw_component_observed -ne 'UNAVAILABLE' -or
        $d.last_pre_fatal_lifecycle_stage -ne 'UNAVAILABLE') { throw 'UNBOUND_COMPONENT_MARKER' }
    foreach ($case in @(
        @{ marker='fatal-com-evidence depth=0 hresult=8001010E components=DOTNET_RUNTIME,AVALONIA_WIN32,APP'; expected='8001010E' },
        @{ marker='fatal-com-evidence depth=0 hresult=8001010E components=PRIVATE_FRAME'; expected=$null },
        @{ marker='fatal-com-evidence depth=0 hresult=PRIVATE0 components=APP'; expected=$null },
        @{ marker='fatal-com-evidence depth=1 hresult=8001010E components=APP'; expected=$null }
    )) {
        @(
            ($ts + $case.marker),
            ($ts + 'fatal-components outer=DOTNET_RUNTIME inner=NONE inner-kind=NONE truncated=NO'),
            ($ts + 'fatal-startup-exception'),
            ($ts + 'fatal-exception-kind=COM'),
            ($ts + 'PRIVATE-RAW-TRACE')
        ) | Set-Content -LiteralPath $startup -Encoding UTF8
        $raw = & $tool -StartupLog $startup
        $d = $raw | ConvertFrom-Json
        if ($d.producer_com_hresult_hex -cne $case.expected -or $raw -match 'PRIVATE' -or
            $d.root_cause -ne 'UNKNOWN' -or $d.failed_qualification_gate_waived) { throw 'PRODUCER_COM_EVIDENCE_CONTRACT' }
    }
    @(
        ($ts + 'webview-stage seq=1 stage=EnvironmentRequested'),
        ($ts + 'webview-stage seq=2 stage=EnvironmentReturned'),
        'webview-stage seq=99 stage=PRIVATE_UNSTAMPED',
        ($ts + 'webview-stage seq=3 stage=AdapterCreated'),
        ($ts + 'fatal-startup-exception'),
        ($ts + 'fatal-exception-kind=COM'),
        ($ts + 'webview-stage seq=4 stage=PRIVATE_AFTER')
    ) | Set-Content -LiteralPath $startup -Encoding UTF8
    $raw=& $tool -StartupLog $startup
    $d=$raw|ConvertFrom-Json
    if($d.producer_webview_lifetime_evidence -cne 'OBSERVED' -or
       @($d.producer_webview_lifetime_events).Count -ne 3 -or
       $d.producer_webview_last_stage -cne 'AdapterCreated' -or
       $raw -match 'PRIVATE' -or $d.failed_qualification_gate_waived) {throw 'WEBVIEW_OBSERVATION_BINDING'}
    foreach($bad in @(
        'webview-stage seq=2 stage=PRIVATE_STAGE',
        'webview-stage seq=3 stage=AdapterCreated',
        'webview-stage seq=1 stage=AdapterCreated',
        'webview-stage seq=2 stage=AdapterCreated private=SECRET'
    )){
        @(
            ($ts + 'webview-stage seq=1 stage=HookInstalled'),
            ($ts + $bad),
            ($ts + 'fatal-startup-exception'),
            ($ts + 'fatal-exception-kind=COM')
        )|Set-Content -LiteralPath $startup -Encoding UTF8
        $raw=& $tool -StartupLog $startup
        $d=$raw|ConvertFrom-Json
        if($d.producer_webview_lifetime_evidence -cne 'INVALID_SEQUENCE' -or
           @($d.producer_webview_lifetime_events).Count -ne 0 -or
           $d.producer_webview_last_stage -cne 'UNAVAILABLE' -or $raw -match 'PRIVATE|SECRET'){throw 'WEBVIEW_INVALID_SEQUENCE_ACCEPTED'}
    }
    $boundedLines=@(1..64|ForEach-Object{$ts+'webview-stage seq='+$_+' stage=VisualAttached'})
    @($boundedLines+@(($ts+'fatal-startup-exception'),($ts+'fatal-exception-kind=COM')))|Set-Content -LiteralPath $startup -Encoding UTF8
    $d=(& $tool -StartupLog $startup|ConvertFrom-Json)
    if(-not $d.producer_webview_event_limit_reached -or @($d.producer_webview_lifetime_events).Count -ne 64){throw 'WEBVIEW_LIMIT_NOT_OBSERVED'}
    @($boundedLines+@(($ts+'webview-stage seq=65 stage=VisualAttached'),($ts+'fatal-startup-exception'),($ts+'fatal-exception-kind=COM')))|Set-Content -LiteralPath $startup -Encoding UTF8
    $d=(& $tool -StartupLog $startup|ConvertFrom-Json)
    if($d.producer_webview_lifetime_evidence -cne 'INVALID_SEQUENCE' -or @($d.producer_webview_lifetime_events).Count -ne 0){throw 'WEBVIEW_LIMIT_EXCEEDED'}
    Write-Output 'R84_WEBVIEW_LIFETIME_REDACTION_PASS'
    Write-Output '{"schema":"suprachat-r55-uia-privacy-test/v3","result":"PASS","synthetic_only":true,"ui_automation_passed":false,"root_cause":"UNKNOWN"}'
}
finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
