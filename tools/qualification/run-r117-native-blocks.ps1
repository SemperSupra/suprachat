param(
    [Parameter(Mandatory)][string]$Project,
    [Parameter(Mandatory)][string]$Output
)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or !$IsWindows) {
    throw 'The native comparator requires an isolated hosted Windows runner.'
}

dotnet build $Project -c Release
if ($LASTEXITCODE -ne 0) { throw 'Comparator build failed.' }

# Each treatment occurs once at each within-sequence position.
$arms = 'keep','destroy-ready','destroy', 'destroy-ready','destroy','keep', 'destroy','keep','destroy-ready'
$rows = for ($index = 0; $index -lt $arms.Count; $index++) {
    $arm = $arms[$index]
    $directory = Join-Path $Output ('{0:d2}-{1}' -f ($index + 1), $arm)
    dotnet run --no-build -c Release --project $Project -- $arm $directory | Out-Host
    $producerExit = $LASTEXITCODE
    $receiptPath = Join-Path $directory 'receipt.json'
    $receipt = $null
    if (Test-Path -LiteralPath $receiptPath -PathType Leaf) {
        try {
            $receipt = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json
        } catch {
            Write-Host "Unreadable observation at trial $($index + 1)"
        }
    }

    $observationComplete = $receipt.schema -eq 'suprachat-native-parent-lifetime/v1' -and
        $receipt.arm -eq $arm -and $receipt.evidenceComplete -eq $true -and
        $receipt.account_auth -eq $false -and $receipt.provider_navigation -eq $false -and
        ![string]::IsNullOrWhiteSpace($receipt.runtime)
    $expectedResult = if ($arm -eq 'destroy') { 'E_ABORT_AFTER_PARENT_DESTRUCTION' } elseif ($arm -eq 'destroy-ready') { 'CREATED_BEFORE_PARENT_DESTRUCTION' } else { 'CONTROLLER_CREATED' }
    [pscustomobject]@{
        trial = $index + 1
        arm = $arm
        producerExit = $producerExit
        runtime = $receipt.runtime
        result = $receipt.result
        observationComplete = $observationComplete
        completionBeforeDecision = $receipt.completionBeforeDecision
        cleanupOk = $receipt.cleanupOk
        matches = $observationComplete -and $receipt.result -eq $expectedResult -and $producerExit -eq 0
    }
}
$null = New-Item -ItemType Directory -Force -Path $Output
$summary = [ordered]@{
    comparator = '6405454f044eafdd5b020eb9c0b103010f5d1787'
    image = $env:ImageVersion
    independentUiaObserver = $false
    trials = @($rows)
}
$summary | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $Output 'summary.json')
$rows | Format-Table | Out-Host

if (@($rows | Where-Object { !$_.observationComplete }).Count -gt 0 -or
    @($rows.runtime | Sort-Object -Unique).Count -ne 1 -or
    [string]::IsNullOrWhiteSpace($env:ImageVersion)) {
    throw 'INCONCLUSIVE: one or more observations or block identifiers are missing or inconsistent.'
}
if (@($rows | Where-Object { !$_.matches }).Count -gt 0) {
    throw 'DIVERGENT: a complete trial differed from its predeclared outcome.'
}
Write-Host 'R121_NATIVE_TIMING_PASS trials=9 independent_uia=false'
