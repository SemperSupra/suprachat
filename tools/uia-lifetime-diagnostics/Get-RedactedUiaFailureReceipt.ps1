#requires -Version 5.1
<#
Fixed categorical observations only; never emits app logs, exception strings,
paths, identifiers, event bodies or credentials. A symptom receipt cannot
waive failed UIA/product qualification.
#>
[CmdletBinding()]
param([string]$StartupLog, [string]$StdoutLog, [string]$StderrLog, [string]$EventLog)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$maximumBytes = 1048576
function Inspect-File {
    param([string]$Path, [switch]$ReadContent)
    $result = [ordered]@{ present = $false; oversized = $false; nonempty = $false; content = '' }
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return $result
    }
    $item = Get-Item -LiteralPath $Path
    $result.present = $true
    $result.nonempty = ($item.Length -gt 0)
    if ($item.Length -gt $maximumBytes) {
        $result.oversized = $true
        return $result
    }
    if ($ReadContent) {
        # Bound the actual read even if a process is still writing.
        $buffer = New-Object byte[] ($maximumBytes + 1)
        $stream = [IO.File]::Open($item.FullName, [IO.FileMode]::Open,
            [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
        try {
            $used = 0
            while ($used -lt $buffer.Length) {
                $n = $stream.Read($buffer, $used, $buffer.Length - $used)
                if ($n -eq 0) { break }
                $used += $n
            }
            if ($used -gt $maximumBytes) {
                $result.oversized = $true
                return $result
            }
            $result.content = [Text.Encoding]::UTF8.GetString($buffer, 0, $used)
        }
        finally { $stream.Dispose() }
    }
    return $result
}
$startup = Inspect-File -Path $StartupLog -ReadContent
$stdout = Inspect-File -Path $StdoutLog
$stderr = Inspect-File -Path $StderrLog
$events = Inspect-File -Path $EventLog -ReadContent
$eventLineCount = 0
if ($events.present -and -not $events.oversized -and $events.nonempty) {
    $eventLineCount = @($events.content -split "\r?\n" |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) }).Count
    if ($eventLineCount -gt 2048) { $eventLineCount = 2048 }
}
# Program.Log uses ISO-8601 "O" timestamp followed by the message.
# Only a producer-shaped marker and adjacent exception header qualify.
$stamp = '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}(?:Z|[+-]\d{2}:\d{2}) '
$lines = @($startup.content.TrimStart([char]0xFEFF) -split "\r?\n")
$managed = $false
$returned = $false
$fatalCount = 0
$fatalIndex = -1
for ($i = 0; $i -lt $lines.Count; $i++) {
    $line = $lines[$i]
    if ($line -cmatch ($stamp + 'managed-main-entered framework=')) { $managed = $true }
    if ($line -cmatch ($stamp + 'desktop-lifetime-returned$')) { $returned = $true }
    if ($line -cmatch ($stamp + 'fatal-startup-exception$')) { $fatalCount++; $fatalIndex = $i }
}
$category = 'UNAVAILABLE'
if ($fatalCount -gt 1) { $category = 'AMBIGUOUS_MARKERS' }
elseif ($fatalCount -eq 1 -and ($fatalIndex + 1) -lt $lines.Count) {
    $next = $lines[$fatalIndex + 1]
    if ($next -cmatch ($stamp + 'fatal-exception-kind=([A-Z_]{1,40})$')) {
        # Source-derived fixed enumeration; no arbitrary exception text is emitted.
        $fixed = $Matches[1]
        if ($fixed -cin @('INVALID_OPERATION','ARGUMENT','NULL_REFERENCE',
            'OBJECT_DISPOSED','IO','ACCESS_DENIED','COM','TYPE_INITIALIZATION',
            'NATIVE_LIBRARY','OTHER_OR_UNRECOGNIZED','UNAVAILABLE')) {
            $category = $fixed
        }
    }
    elseif ($next -cmatch ($stamp + '([A-Za-z0-9_.+]{1,200})(?::|$)')) {
        # Fixed literal categories, never a matched class name or namespace prefix.
        switch -CaseSensitive ($Matches[1]) {
            'System.InvalidOperationException' { $category = 'INVALID_OPERATION' }
            'System.ArgumentException' { $category = 'ARGUMENT' }
            'System.ArgumentNullException' { $category = 'ARGUMENT' }
            'System.ArgumentOutOfRangeException' { $category = 'ARGUMENT' }
            'System.NullReferenceException' { $category = 'NULL_REFERENCE' }
            'System.ObjectDisposedException' { $category = 'OBJECT_DISPOSED' }
            'System.IO.IOException' { $category = 'IO' }
            'System.IO.FileNotFoundException' { $category = 'IO' }
            'System.IO.FileLoadException' { $category = 'IO' }
            'System.IO.DirectoryNotFoundException' { $category = 'IO' }
            'System.UnauthorizedAccessException' { $category = 'ACCESS_DENIED' }
            'System.Runtime.InteropServices.COMException' { $category = 'COM' }
            'System.TypeInitializationException' { $category = 'TYPE_INITIALIZATION' }
            'System.DllNotFoundException' { $category = 'NATIVE_LIBRARY' }
            'System.BadImageFormatException' { $category = 'NATIVE_LIBRARY' }
            default { $category = 'OTHER_OR_UNRECOGNIZED' }
        }
    }
}
# Only the bounded pre-fatal producer marker is accepted. Never infer a
# throw frame from arbitrary stack text or trust arbitrary enum-like tokens.
$lastStage = 'UNAVAILABLE'
$lastChatWebViewStage = 'UNAVAILABLE'
$lastChatWebViewMountEpoch = $null
$chatWebViewSequence = 0
$chatWebViewSequenceInvalid = $false
$chatWebViewEvents = [System.Collections.Generic.List[object]]::new()
$outerComponent = 'UNAVAILABLE'
$innerComponent = 'UNAVAILABLE'
$innerKind = 'UNAVAILABLE'
$chainTruncated = $null
$stages = @('DesktopLifetimeEntering','XamlLoading','XamlLoaded','FrameworkInitialization',
    'MainWindowCreating','MainWindowAssigned','FrameworkInitialized',
    'StartupArgumentsEntering','StartupArgumentsReturned')
$chatWebViewStages = @('Attached','Detached','EnvironmentRequested','EnvironmentConfigured',
    'NavigationSucceeded','NavigationFailed','WindowClosed')
$components = @('NO_STACK','APP','AVALONIA_BASE','AVALONIA_CONTROLS','AVALONIA_WIN32',
    'AVALONIA_WEBVIEW','WEBVIEW2','DOTNET_RUNTIME','OTHER_MANAGED','UNAVAILABLE')
$kinds = @('NONE','UNAVAILABLE','COM','INVALID_OPERATION','OBJECT_DISPOSED','NULL_REFERENCE',
    'ARGUMENT','IO','TYPE_INITIALIZATION','ACCESS_DENIED','NATIVE_LIBRARY','OTHER')
if ($fatalCount -eq 1) {
    for ($i = 0; $i -lt $fatalIndex; $i++) {
        if ($lines[$i] -cmatch ($stamp + 'lifecycle-stage=([A-Za-z]{1,64})$')) {
            $candidate = $Matches[1]
            if ($candidate -cin $stages) { $lastStage = $candidate }
        }
        if ($lines[$i] -cmatch ($stamp + 'chat-webview-stage\b')) {
            if ($lines[$i] -cmatch ($stamp + 'chat-webview-stage=([A-Za-z]{1,32}) mount-epoch=(0|[1-9][0-9]?) seq=([1-9][0-9]?)$') -and
                $Matches[1] -cin $chatWebViewStages -and [int]$Matches[2] -le 64 -and
                [int]$Matches[3] -eq ($chatWebViewSequence + 1) -and [int]$Matches[3] -le 64) {
                $stage = $Matches[1]; $epoch = [int]$Matches[2]
                $lastChatWebViewStage = $stage
                $lastChatWebViewMountEpoch = $epoch
                $chatWebViewSequence = [int]$Matches[3]
                $chatWebViewEvents.Add([ordered]@{
                    sequence = $chatWebViewSequence
                    stage = $stage
                    mount_epoch = $epoch
                })
            } else {
                $chatWebViewSequenceInvalid = $true
            }
        }
    }
    # WEBVIEW2 is a known literal token; digits are parsed, then the strict enum allowlists apply.
    if ($fatalIndex -gt 0 -and $lines[$fatalIndex - 1] -cmatch
        ($stamp + 'fatal-components outer=([A-Z0-9_]{1,32}) inner=([A-Z0-9_]{1,32}) inner-kind=([A-Z0-9_]{1,32}) truncated=(YES|NO)$')) {
        $a = $Matches[1]; $b = $Matches[2]; $c = $Matches[3]; $d = $Matches[4]
        if ($a -cin $components -and ($b -eq 'NONE' -or $b -cin $components) -and
            $c -cin $kinds -and (($b -eq 'NONE') -eq ($c -eq 'NONE')) -and
            -not ($b -eq 'NONE' -and $d -eq 'YES')) {
            $outerComponent = $a; $innerComponent = $b; $innerKind = $c
            $chainTruncated = ($d -eq 'YES')
        }
    }
}
if ($chatWebViewSequenceInvalid) {
    $lastChatWebViewStage = 'UNAVAILABLE'
    $lastChatWebViewMountEpoch = $null
    $chatWebViewSequence = 0
    $chatWebViewEvents.Clear()
}
# Additive optional v3 fields, never equate the producer and observer errors.
$producerComHResult = $null
$producerComDepth = $null
$producerComComponents = @()
if ($fatalCount -eq 1 -and $fatalIndex -ge 2 -and $outerComponent -ne 'UNAVAILABLE' -and
    $lines[$fatalIndex - 2] -cmatch ($stamp + 'fatal-com-evidence depth=([0-8]) hresult=([0-9A-F]{8}) components=([A-Z0-9_,]{1,512})$')) {
    $depth = [int]$Matches[1]; $code = $Matches[2]; $frames = @($Matches[3] -split ',')
    $isCom = ($depth -eq 0 -and $category -eq 'COM') -or
             ($depth -gt 0 -and $innerKind -eq 'COM')
    if ($isCom -and $frames.Count -le 16 -and @($frames | Where-Object { $_ -cnotin $components }).Count -eq 0) {
        $producerComHResult = $code
        $producerComDepth = $depth
        $producerComComponents = $frames
    }
}
# Accept only contiguous bounded stamped pre-fatal fixed markers.
$webViewStages = @('HookInstalled','EnvironmentRequested','EnvironmentReturned','AdapterCreated',
    'VisualAttached','VisualDetached','ChatTabSelected','OtherTabSelected',
    'BackRequested','ForwardRequested','ReloadRequested','HomeRequested',
    'NavigationCompletedEntered','NavigationCompletedReturned','WindowClosed')
$webViewEvents = @()
$webViewEvidence = 'UNAVAILABLE'
if ($fatalCount -eq 1 -and -not $startup.oversized) {
    $expectedSequence = 1
    $invalidSequence = $false
    for ($i=0; $i -lt $fatalIndex; $i++) {
        if ($lines[$i] -cnotmatch ($stamp + 'webview-stage(?: |$)')) { continue }
        if ($lines[$i] -cnotmatch ($stamp + 'webview-stage seq=([1-9][0-9]?) stage=([A-Za-z]{1,48})$')) {
            $invalidSequence=$true; break
        }
        $ordinal=[int]$Matches[1]; $stage=$Matches[2]
        if ($ordinal -ne $expectedSequence -or $ordinal -gt 64 -or $stage -cnotin $webViewStages) {
            $invalidSequence=$true; break
        }
        $webViewEvents+= [ordered]@{sequence=$ordinal;stage=$stage}
        $expectedSequence++
    }
    if ($invalidSequence) { $webViewEvidence='INVALID_SEQUENCE'; $webViewEvents=@() }
    elseif ($webViewEvents.Count -gt 0) { $webViewEvidence='OBSERVED' }
}
$lastWebViewStage='UNAVAILABLE'
if ($webViewEvents.Count -gt 0) { $lastWebViewStage=$webViewEvents[-1].stage }
$receipt = [ordered]@{
    schema = 'suprachat-redacted-uia-startup-observation/v3'
    evidence_class = 'PUBLIC_RUNNER_SYMPTOM_ONLY'
    startup_log_present = [bool]$startup.present
    startup_log_oversized = [bool]$startup.oversized
    managed_main_entered_observed = [bool]$managed
    desktop_lifetime_returned_observed = [bool]$returned
    fatal_startup_exception_marker_observed = [bool]($fatalCount -gt 0)
    exception_category_observed = $category
    last_pre_fatal_lifecycle_stage = $lastStage
    last_pre_fatal_chat_webview_stage = $lastChatWebViewStage
    last_pre_fatal_chat_webview_mount_epoch = $lastChatWebViewMountEpoch
    pre_fatal_chat_webview_observation_count = $chatWebViewSequence
    pre_fatal_chat_webview_observations = $chatWebViewEvents.ToArray()
    pre_fatal_chat_webview_sequence_invalid = $chatWebViewSequenceInvalid
    pre_fatal_chat_webview_observation_limit_reached = ($chatWebViewSequence -eq 64)
    outer_throw_component_observed = $outerComponent
    inner_throw_component_observed = $innerComponent
    inner_exception_category_observed = $innerKind
    inner_chain_truncated = $chainTruncated
    producer_com_hresult_hex = $producerComHResult
    producer_com_inner_depth = $producerComDepth
    producer_com_frame_components = $producerComComponents
    producer_webview_lifetime_evidence = $webViewEvidence
    producer_webview_lifetime_events = @($webViewEvents)
    producer_webview_last_stage = $lastWebViewStage
    producer_webview_event_limit_reached = ($webViewEvents.Count -eq 64)
    stdout_present = [bool]$stdout.present
    stdout_nonempty = [bool]$stdout.nonempty
    stdout_oversized = [bool]$stdout.oversized
    stderr_present = [bool]$stderr.present
    stderr_nonempty = [bool]$stderr.nonempty
    stderr_oversized = [bool]$stderr.oversized
    diagnostic_event_file_present = [bool]$events.present
    diagnostic_event_file_oversized = [bool]$events.oversized
    diagnostic_event_count_capped = [int]$eventLineCount
    root_cause = 'UNKNOWN'
    ui_automation_passed = $false
    privileged_capture_performed = $false
    credential_or_raw_log_exported = $false
    failed_qualification_gate_waived = $false
    external_tool_action_authorized = $false
}
$receipt | ConvertTo-Json -Depth 4 -Compress
