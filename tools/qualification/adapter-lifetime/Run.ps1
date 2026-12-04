param([Parameter(Mandatory)][string]$Output, [string]$Arm = 'package')
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or !$IsWindows) { throw 'DISPOSABLE_WINDOWS_REQUIRED' }

$project = Join-Path $PSScriptRoot 'AdapterLifetime.csproj'
dotnet build $project -c Release -p:TargetFrameworks=net10.0
if ($LASTEXITCODE) { exit $LASTEXITCODE }
$fixture = Join-Path $PSScriptRoot 'bin/Release/net10.0/AdapterLifetime.dll'
$null = New-Item -ItemType Directory -Path $Output
$arms = 'keep','early','ready', 'early','ready','keep', 'ready','keep','early'
$rows = for ($index = 0; $index -lt $arms.Count; $index++) {
    $arm = $arms[$index]
    $trial = $index + 1
    $log = Join-Path $Output "$trial.log"
    $env:WEBVIEW2_USER_DATA_FOLDER = Join-Path $Output "profile-$trial"
    $process = Start-Process -FilePath (Get-Command dotnet).Source -WindowStyle Hidden -PassThru -ArgumentList ('"{0}" {1} "{2}"' -f $fixture,$arm,$log)
    try {
        $finished = $process.WaitForExit(20000)
        if (!$finished) { $process.Kill($true); $null = $process.WaitForExit(5000) }
        $exitCode = if ($finished) { $process.ExitCode }
    } finally {
        $process.Dispose()
    }
    $markers = if (Test-Path -LiteralPath $log) { @(Get-Content -LiteralPath $log) }
    [pscustomobject]@{
        trial = $trial
        arm = $arm
        producerExit = $exitCode
        timedOut = !$finished
        markers = @($markers)
    }
}
[ordered]@{ image = $env:ImageVersion; adapterArm = $Arm; adapterSha256 = (Get-FileHash (Join-Path (Split-Path -Parent $fixture) 'Avalonia.Controls.WebView.dll')).Hash; trials = @($rows) } |
    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $Output 'summary.json')
foreach ($row in $rows) {
    $markers = $row.markers
    $treatmentSeen = switch ($row.arm) {
        keep { 'PlatformHandleReady' -cin $markers -and 'DetachBeforePlatformHandle' -cnotin $markers -and 'DetachAfterPlatformHandle' -cnotin $markers }
        early { 'DetachBeforePlatformHandle' -cin $markers -and 'VisualDetached' -cin $markers }
        ready { 'DetachAfterPlatformHandle' -cin $markers -and 'VisualDetached' -cin $markers }
    }
    $outcomeSeen = !$row.timedOut -and (
        ($row.producerExit -eq 0 -and 'ObservationComplete' -cin $markers) -or
        ($row.producerExit -eq 70 -and ('FatalAbort' -cin $markers -or 'FatalOther' -cin $markers)))
    if (!$treatmentSeen -or !$outcomeSeen -or 'EnvironmentRequested' -cnotin $markers -or
        ($row.arm -eq 'keep' -and $row.producerExit -ne 0)) { throw "INCONCLUSIVE trial $($row.trial)" }
}
Write-Host 'R122_ADAPTER_COMPARISON_COMPLETE trials=9'
exit 0
