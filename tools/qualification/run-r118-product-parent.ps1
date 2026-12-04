param(
    [Parameter(Mandatory)][string]$Observer,
    [Parameter(Mandatory)][string]$Output
)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or !$IsWindows) { throw 'DISPOSABLE_WINDOWS_REQUIRED' }

$baseline = '4c108b8e8ae7e6b4b1a40e7aafab10f74ae787f1'
$former = '9052622ae8ea21286b6350871b65d193f2ad4c05'
$formerPaths = 'SupraChat/MainWindow.axaml', 'SupraChat/MainWindow.axaml.cs'
$patchPath = Join-Path $PSScriptRoot 'r119-detach-only.patch'
$observerScript = (Resolve-Path -LiteralPath $Observer).Path
$null = New-Item -ItemType Directory -Force -Path (Join-Path $Output 'evidence')
git fetch origin $baseline $former
if ($LASTEXITCODE) { throw 'Pinned source fetch failed.' }

foreach ($layout in 'stable','detach-only','former') {
    $source = Join-Path $Output "source-$layout"
    git worktree add --detach $source $baseline
    if ($LASTEXITCODE) { throw "Worktree creation failed for $layout." }
    if ($layout -eq 'detach-only') {
        git -C $source apply $patchPath
        if ($LASTEXITCODE) { throw 'Detach-only patch failed.' }
    }
    if ($layout -eq 'former') {
        git -C $source restore --source=$former -- $formerPaths
        if ($LASTEXITCODE) { throw 'Former window overlay failed.' }
    }
    dotnet publish (Join-Path $source 'SupraChat/SupraChat.csproj') -c Release -r win-x64 --self-contained true -o (Join-Path $Output "app-$layout")
    if ($LASTEXITCODE) { throw "Publish failed for $layout." }
}

$arms = 'stable','detach-only','former', 'detach-only','former','stable', 'former','stable','detach-only'
$rows = for ($index = 0; $index -lt $arms.Count; $index++) {
    $layout = $arms[$index]
    $ordinal = $index + 1
    $trial = Join-Path $Output "trial-$ordinal"
    $env:WEBVIEW2_USER_DATA_FOLDER = Join-Path $Output "profile-$ordinal"
    $exe = Join-Path $Output "app-$layout/SupraChat.exe"
    Push-Location (Join-Path $Output "source-$layout")
    try {
        & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File $observerScript -Executable $exe -Output $trial | Out-Host
        $probeExit = $LASTEXITCODE
    } finally {
        Pop-Location
    }
    $path = Join-Path $trial 'receipt.json'
    $receipt = $null
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        try {
            $receipt = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        } catch {
            Write-Host "Unreadable receipt for trial $ordinal"
        }
    }
    [pscustomobject]@{
        trial = $ordinal
        layout = $layout
        probeExit = $probeExit
        receiptPresent = $receipt.schema -eq 'suprachat-stable-browser-mount/v1'
        initialUia = 'InitialChatSelected' -cin $receipt.observer
        selectionReturned = 'SessionsSelectReturned' -cin $receipt.observer
        observerComplete = 'ObserverComplete' -cin $receipt.observer
        detachCount = $receipt.detach_count_before_cleanup
        producerFatal = $receipt.producer_fatal
        producerCom = $receipt.producer_com
        naturalExit = $receipt.producer_natural_exit
        assemblySha256 = $receipt.assembly_sha256
        stablePassed = $receipt.passed
    }
}
[ordered]@{
    baseline = $baseline
    formerWindowFiles = $former
    treatmentPatchSha256 = (Get-FileHash -LiteralPath $patchPath).Hash
    observer = '48d5ad1411eb6bc31ee15fdb0914e66fdb3011d2'
    image = $env:ImageVersion
    trials = @($rows)
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $Output 'evidence/summary.json')

$rows | Format-Table | Out-Host
if (@($rows | Where-Object { !$_.receiptPresent -or !$_.initialUia }).Count -gt 0) {
    throw 'INCONCLUSIVE: missing receipt or UIA precondition.'
}
if (@($rows | Where-Object { $_.layout -eq 'stable' -and !$_.stablePassed }).Count -gt 0) {
    throw 'DIVERGENT: stable arm missed its predeclared oracle.'
}
if (@($rows | Where-Object { $_.layout -ne 'stable' -and $_.detachCount -lt 1 }).Count -gt 0) {
    throw 'INCONCLUSIVE: a treatment trial failed to demonstrate detachment.'
}
Write-Host 'R120_THREE_LAYOUT_COMPARISON_PASS trials=9'
exit 0
