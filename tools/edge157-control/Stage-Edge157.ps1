# Isolated, non-installing administrative image extraction of exact signed Edge 157 MSI.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows') { throw 'PUBLIC_HOSTED_WINDOWS_REQUIRED' }
Add-Type -AssemblyName System.IO.Compression
$version = '157.0.4341.60'
$msiBytes = [long]215552000
$msiHash = 'b86b238035c47673e1c70589a28f2e0961e8cabdd3ff25edbb1e52239d7ecd76'
$driverBytes = [long]11707133
$driverHash = '35d49e4c388d5dca135880483c286ccd32c7bc69e80fff94fd53bd247ce0535e'
$root = Join-Path $env:RUNNER_TEMP 'SupraChat-Edge157-Verified'
$downloads = Join-Path $env:RUNNER_TEMP ('SupraChat-Edge157-DL-' + [guid]::NewGuid().ToString('N'))
$receiptPath = Join-Path $env:RUNNER_TEMP 'edge157-staging.json'
if ((Test-Path -LiteralPath $root) -or (Test-Path -LiteralPath $receiptPath)) { throw 'OWNED_ROOT_NOT_FRESH' }
$installedPaths = @(
  (Join-Path ((Get-Item 'Env:ProgramFiles(x86)').Value) 'Microsoft/Edge/Application/msedge.exe'),
  (Join-Path $env:ProgramFiles 'Microsoft/Edge/Application/msedge.exe')
)
$before = @($installedPaths | ForEach-Object { if (Test-Path -LiteralPath $_) {
  $file = Get-Item -LiteralPath $_
  @($file.VersionInfo.FileVersion, $file.Length, $file.LastWriteTimeUtc.Ticks) -join ':'
} else { 'ABSENT' } }) -join '|'
$receipt = [ordered]@{
  schema='suprachat-edge157-isolated-staging/v1'; version=$version; phase='start'; outcome='UNKNOWN';
  exact_hashes_verified=$false; microsoft_signatures_valid=$false; admin_image_extracted=$false;
  installed_managed_edge_unchanged=$false; browser_process_executed=$false; driver_process_executed=$false;
  owner_profile_used=$false; credentials_used=$false; model_invoked=$false;
  webview2_qualified=$false; production_admitted=$false
}
New-Item -ItemType Directory -Path $downloads -Force | Out-Null
try {
  $receipt.phase='resolve-msi-feed'
  $feed = Invoke-RestMethod -Uri 'https://edgeupdates.microsoft.com/api/products?view=enterprise' -TimeoutSec 120
  $stable = @($feed | Where-Object { $_.Product -ceq 'Stable' })
  if ($stable.Count -ne 1) { throw 'STABLE_FEED_AMBIGUOUS' }
  $releases = @($stable[0].Releases | Where-Object {
    $_.ProductVersion -ceq $version -and $_.Platform -ceq 'Windows' -and $_.Architecture -ceq 'x64'
  })
  if ($releases.Count -ne 1) { throw 'EXACT_RELEASE_NOT_UNIQUE' }
  $artifacts = @($releases[0].Artifacts | Where-Object { $_.ArtifactName -ceq 'msi' })
  if ($artifacts.Count -ne 1) { throw 'EXACT_MSI_NOT_UNIQUE' }
  $item = $artifacts[0]
  $uri = [uri]$item.Location
  if ($uri.Scheme -cne 'https' -or $uri.Host -cnotin @('msedge.sf.dl.delivery.mp.microsoft.com','msedge.b.tlu.dl.delivery.mp.microsoft.com') -or
      $uri.AbsolutePath -cnotmatch '/MicrosoftEdgeEnterpriseX64\.msi$' -or $item.HashAlgorithm -cne 'SHA256' -or
      [long]$item.SizeInBytes -ne $msiBytes -or $item.Hash.ToLowerInvariant() -cne $msiHash) { throw 'VENDOR_FEED_CHANGED' }
  $receipt.phase='verify-pinned-downloads'
  $msi = Join-Path $downloads 'MicrosoftEdgeEnterpriseX64.msi'
  $zipPath = Join-Path $downloads 'edgedriver_win64.zip'
  Invoke-WebRequest -Uri $uri.AbsoluteUri -OutFile $msi -TimeoutSec 180 -MaximumRetryCount 0
  Invoke-WebRequest -Uri 'https://msedgedriver.microsoft.com/157.0.4341.60/edgedriver_win64.zip' -OutFile $zipPath -TimeoutSec 180 -MaximumRetryCount 0
  if ((Get-Item -LiteralPath $msi).Length -ne $msiBytes -or
      (Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash.ToLowerInvariant() -cne $msiHash -or
      (Get-Item -LiteralPath $zipPath).Length -ne $driverBytes -or
      (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant() -cne $driverHash) { throw 'DOWNLOAD_NOT_PINNED' }
  $sign = Get-AuthenticodeSignature -LiteralPath $msi
  if ($sign.Status -ne 'Valid' -or $sign.SignerCertificate.Subject -notmatch 'Microsoft') { throw 'MSI_NOT_MICROSOFT_SIGNED' }
  $receipt.exact_hashes_verified=$true
  New-Item -ItemType Directory -Path $root -Force | Out-Null
  $driverRoot=Join-Path $root 'driver'
  New-Item -ItemType Directory -Path $driverRoot -Force | Out-Null
  $zip=[IO.Compression.ZipFile]::OpenRead($zipPath)
  try {
    if (@($zip.Entries | Where-Object { $_.FullName -ceq 'msedgedriver.exe' }).Count -ne 1 -or $zip.Entries.Count -gt 50) { throw 'DRIVER_ARCHIVE_STRUCTURE_REFUSED' }
    foreach ($entry in $zip.Entries) {
      if ($entry.FullName.Contains('..') -or $entry.FullName.Contains('\') -or $entry.FullName.Contains(':')) { throw 'DRIVER_ARCHIVE_PATH_REFUSED' }
    }
  } finally { $zip.Dispose() }
  [IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $driverRoot)
  $driver = Join-Path $driverRoot 'msedgedriver.exe'
  $drvSign=Get-AuthenticodeSignature -LiteralPath $driver
  if ($drvSign.Status -ne 'Valid' -or $drvSign.SignerCertificate.Subject -notmatch 'Microsoft') { throw 'DRIVER_NOT_MICROSOFT_SIGNED' }
  if ([Diagnostics.FileVersionInfo]::GetVersionInfo($driver).FileVersion -cne $version) { throw 'DRIVER_BINARY_VERSION_MISMATCH' }
  $receipt.microsoft_signatures_valid=$true
  $receipt.phase='msi-administrative-image-only'
  $imageRoot=Join-Path $root 'admin-image'
  New-Item -ItemType Directory -Path $imageRoot -Force | Out-Null
  $start=[Diagnostics.ProcessStartInfo]::new((Join-Path $env:WINDIR 'System32/msiexec.exe'))
  $start.UseShellExecute=$false; $start.CreateNoWindow=$true
  foreach($arg in @('/a',$msi,'/qn',('TARGETDIR='+$imageRoot),'/norestart')) { [void]$start.ArgumentList.Add($arg) }
  $proc=[Diagnostics.Process]::Start($start)
  if (!$proc) { throw 'ADMIN_IMAGE_START_FAILED' }
  try {
    if (!$proc.WaitForExit(180000)) {
      $proc.Kill($true); [void]$proc.WaitForExit(10000); throw 'ADMIN_IMAGE_TIMEOUT'
    }
    if ($proc.ExitCode -ne 0) { throw ('ADMIN_IMAGE_EXIT_'+$proc.ExitCode) }
  } finally { $proc.Dispose() }
  $receipt.admin_image_extracted=$true
  $candidates=@(Get-ChildItem -LiteralPath $imageRoot -Recurse -File -Filter 'msedge.exe')
  if ($candidates.Count -ne 1) { throw 'MSI_ADMIN_IMAGE_NOT_PORTABLE' }
  $exe=$candidates[0].FullName
  if (!$exe.StartsWith($imageRoot+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw 'EXTRACTED_BINARY_OUTSIDE_OWNED_ROOT' }
  $exeSign=Get-AuthenticodeSignature -LiteralPath $exe
  if ($exeSign.Status -ne 'Valid' -or $exeSign.SignerCertificate.Subject -notmatch 'Microsoft' -or
      [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion -cne $version) { throw 'EXTRACTED_EDGE_IDENTITY_REFUSED' }
  $after=@($installedPaths | ForEach-Object { if (Test-Path -LiteralPath $_) {
    $file=Get-Item -LiteralPath $_
    @($file.VersionInfo.FileVersion,$file.Length,$file.LastWriteTimeUtc.Ticks) -join ':'
  } else { 'ABSENT' } }) -join '|'
  if ($before -cne $after) { throw 'INSTALLED_EDGE_CHANGED' }
  $receipt.installed_managed_edge_unchanged=$true
  $receipt.phase='image-ready-no-browser-execution'
  $receipt.outcome='SIGNED_PORTABLE_ADMIN_IMAGE_STAGED'
  Write-Host ('EDGE157_STAGING_PASS version='+$version+' signed=true installed_edge_unchanged=true browser_executed=false')
}
catch {
  $receipt.outcome='STAGING_BLOCKED'
  $receipt.failure_code=($_.Exception.Message -replace '[^A-Z0-9_]', '_')
  Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
finally {
  Remove-Item -LiteralPath $downloads -Recurse -Force -ErrorAction SilentlyContinue
  $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $receiptPath -Encoding utf8
}
if ($receipt.outcome -cne 'SIGNED_PORTABLE_ADMIN_IMAGE_STAGED') {
  throw ('EDGE157_STAGING_BLOCKED phase='+$receipt.phase+' outcome='+$receipt.outcome)
}
