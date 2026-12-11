#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$watch = Join-Path $PSScriptRoot 'Watch-SupraChatWebUiDrift.ps1'
$root = [IO.Directory]::CreateTempSubdirectory('suprachat-watch-coverage-').FullName
try {
    $driver = Join-Path $root 'driver.ps1'
    @'
$responsesFile = Join-Path $PSScriptRoot 'responses.txt'
$responses = @(Get-Content -LiteralPath $responsesFile)
$responses[0]
Set-Content -LiteralPath $responsesFile -Value @($responses | Select-Object -Skip 1)
'@ | Set-Content -LiteralPath $driver

    $hidden = '{"ok":false,"error":{"code":"WEBUI_NOT_VISIBLE","message":"PRIVATE-ERROR"}}'
    function Diagnostic([string]$composer) {
        @{
            ok = $true
            value = @{ web_ui_diagnostic = @{
                adapter = 'chatgpt-webui-composer/v1'
                layout = 'wide'
                composer = $composer
                desktop_candidates = 0
                compact_candidates = 0
                other_editable_textboxes = 1
                modal_open = $false
                ignored_private_field = 'PRIVATE-RESPONSE'
            } }
        } | ConvertTo-Json -Compress -Depth 5
    }

    foreach ($case in @(
        @{ name = 'hidden'; responses = @($hidden, $hidden); coverage = 'NONE'; hidden = 2; unavailable = 0; incidents = 0; failed = $false },
        @{ name = 'mixed'; responses = @($hidden, (Diagnostic 'unavailable'), (Diagnostic 'ready')); coverage = 'PARTIAL'; hidden = 1; unavailable = 1; incidents = 0; failed = $false },
        @{ name = 'drift'; responses = @((Diagnostic 'missing'), (Diagnostic 'missing')); coverage = 'COMPLETE'; hidden = 0; unavailable = 0; incidents = 1; failed = $false },
        @{ name = 'broken'; responses = @('PRIVATE-MALFORMED', $hidden); coverage = 'NONE'; hidden = 0; unavailable = 0; incidents = 0; failed = $true }
    )) {
        Set-Content -LiteralPath (Join-Path $root 'responses.txt') -Value $case.responses
        $output = Join-Path $root $case.name
        $failed = $false
        try {
            $null = & $watch -AutomationDll $driver -Dotnet $driver -Endpoint 'PRIVATE-ENDPOINT' `
                -Session 'PRIVATE-SESSION' -OutputDirectory $output -Samples $case.responses.Count -IntervalSeconds 2
        } catch {
            $failed = $true
            if ($_.Exception.Message -cne 'The bound Sessions diagnostic sample failed.') { throw }
        }
        $paths = @(Get-ChildItem -LiteralPath $output -Filter '*.coverage.json')
        if ($paths.Count -ne 1) { throw 'WEBUI_COVERAGE_RECEIPT_COUNT' }
        $raw = Get-Content -LiteralPath $paths[0].FullName -Raw
        $receipt = $raw | ConvertFrom-Json
        $attempts = if ($failed) { 1 } else { $case.responses.Count }
        if ($raw -match 'PRIVATE-' -or $failed -ne $case.failed -or
            $receipt.schema -cne 'suprachat-webui-drift-coverage/v1' -or
            $receipt.adapter_sha256 -cnotmatch '^[0-9a-f]{64}$' -or $receipt.coverage -cne $case.coverage -or
            $receipt.watch_completed -ne (!$failed) -or $receipt.sample_failures -ne [int]$failed -or
            $receipt.requested_samples -ne $case.responses.Count -or $receipt.attempted_samples -ne $attempts -or
            $receipt.not_visible_samples -ne $case.hidden -or $receipt.composer_samples.unavailable -ne $case.unavailable -or
            $receipt.incidents_reported -ne $case.incidents) {
            throw "WEBUI_COVERAGE_RECEIPT_INVALID $($case.name)"
        }
    }
    Write-Output 'WEBUI_DRIFT_COVERAGE_PASS full=true partial=true none=true failed=true'
} finally {
    [IO.Directory]::Delete($root, $true)
}
