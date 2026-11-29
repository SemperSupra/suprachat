# Explore signed MSI archive payload with the runner's maintained 7-Zip tool.
# Never install or execute the Edge browser, driver, or MSI custom actions.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows') { throw 'PUBLIC_HOSTED_WINDOWS_REQUIRED' }
$version = '157.0.4341.60'
$expectedSha = 'b86b238035c47673e1c70589a28f2e0961e8cabdd3ff25edbb1e52239d7ecd76'
$expectedBytes = [long]215552000
$tool = (Get-Command 7z.exe -ErrorAction Stop).Source
if (!(Test-Path -LiteralPath $tool)) { throw 'MAINTAINED_7ZIP_NOT_AVAILABLE' }
$root = Join-Path $env:RUNNER_TEMP ('SupraChat-Edge157-Archive-Examine-' + [guid]::NewGuid().ToString('N'))
$receiptPath = Join-Path $env:RUNNER_TEMP 'edge157-archive-analysis.json'
if (Test-Path -LiteralPath $receiptPath) { throw 'RECEIPT_PATH_NOT_FRESH' }
$installed = @((Join-Path ((Get-Item 'Env:ProgramFiles(x86)').Value) 'Microsoft/Edge/Application/msedge.exe'),
               (Join-Path $env:ProgramFiles 'Microsoft/Edge/Application/msedge.exe'))
$state = {
  @($installed | ForEach-Object {
    if (Test-Path -LiteralPath $_) {
      $f=Get-Item -LiteralPath $_
      @($f.Length,$f.VersionInfo.FileVersion,$f.LastWriteTimeUtc.Ticks) -join ':'
    } else { 'ABSENT' }
  }) -join '|'
}
$before = & $state
$receipt = [ordered]@{
  schema='suprachat-edge157-msi-archive-inspection/v1'
  source='MICROSOFT_OFFICIAL_PINNED_SIGNED_MSI'
  version=$version; outcome='UNKNOWN'; phase='started'
  msi_hash_verified=$false; microsoft_signature_valid=$false; seven_zip_used=$false
  extraction_complete=$false; contained_msedge_executable=$false; signed_msedge_verified=$false
  file_count=$null; extracted_bytes=$null; system_edge_unchanged=$false; owned_cleanup_done=$false
  browser_executed=$false; driver_executed=$false; installer_installed=$false
  owner_profile_used=$false; credentials_used=$false; model_invoked=$false
  webview2_qualified=$false; runtime_behavior_qualified=$false; production_admitted=$false
}
New-Item -ItemType Directory -Path $root -Force | Out-Null
try {
  $receipt.phase='resolve-exact-official-release'
  $feed = Invoke-RestMethod -Uri 'https://edgeupdates.microsoft.com/api/products?view=enterprise' -TimeoutSec 120
  $stable=@($feed | Where-Object { $_.Product -ceq 'Stable' })
  if ($stable.Count -ne 1) { throw 'VENDOR_STABLE_FEED_AMBIGUOUS' }
  $rows=@($stable[0].Releases | Where-Object {
    $_.ProductVersion -ceq $version -and $_.Architecture -ceq 'x64' -and $_.Platform -ceq 'Windows'
  })
  if ($rows.Count -ne 1) { throw 'VENDOR_RELEASE_AMBIGUOUS' }
  $items=@($rows[0].Artifacts | Where-Object { $_.ArtifactName -ceq 'msi' })
  if ($items.Count -ne 1) { throw 'OFFICIAL_MSI_MISSING' }
  $item=$items[0]
  $uri=[uri]$item.Location
  if ($uri.Scheme -cne 'https' -or $uri.Host -cnotin @(
    'msedge.sf.dl.delivery.mp.microsoft.com','msedge.b.tlu.dl.delivery.mp.microsoft.com') -or
    $uri.AbsolutePath -cnotmatch '/MicrosoftEdgeEnterpriseX64\.msi$' -or
    $item.HashAlgorithm -cne 'SHA256' -or [long]$item.SizeInBytes -ne $expectedBytes -or
    $item.Hash.ToLowerInvariant() -cne $expectedSha) { throw 'OFFICIAL_PACKAGE_CHANGED' }
  $path=Join-Path $root 'MicrosoftEdgeEnterpriseX64.msi'
  Invoke-WebRequest -Uri $uri.AbsoluteUri -OutFile $path -TimeoutSec 180 -MaximumRetryCount 0
  if ((Get-Item -LiteralPath $path).Length -ne $expectedBytes -or
      (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -cne $expectedSha) { throw 'MSI_CONTENT_NOT_PINNED' }
  $signature=Get-AuthenticodeSignature -LiteralPath $path
  if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'Microsoft') { throw 'MSI_SIGNATURE_REFUSED' }
  $receipt.msi_hash_verified=$true
  $receipt.microsoft_signature_valid=$true
  $receipt.phase='extract-to-disposable-owned-root'
  $dest=Join-Path $root 'extracted'
  New-Item -ItemType Directory -Path $dest -Force | Out-Null
  & $tool 'x' '-y' ('-o'+$dest) $path 1> $null
  if ($LASTEXITCODE -ne 0) { throw 'MAINTAINED_ARCHIVE_TOOL_FAILED' }
  $receipt.seven_zip_used=$true
  $files=@(Get-ChildItem -LiteralPath $dest -Recurse -File -ErrorAction Stop)
  $size=[long]0
  foreach($file in $files) {
    $size += $file.Length
    if ($size -gt 2000000000 -or $files.Count -gt 30000) { throw 'EXTRACTION_BUDGET_EXCEEDED' }
  }
  $receipt.file_count=$files.Count
  $receipt.extracted_bytes=$size
  $receipt.extraction_complete=$true
  $exe=@($files | Where-Object { $_.Name -ceq 'msedge.exe' })
  if ($exe.Count -gt 1) { throw 'EDGE_ARCHIVE_BINARY_AMBIGUOUS' }
  if ($exe.Count -eq 1) {
    $receipt.contained_msedge_executable=$true
    $sign=Get-AuthenticodeSignature -LiteralPath $exe[0].FullName
    if ($sign.Status -ne 'Valid' -or $sign.SignerCertificate.Subject -notmatch 'Microsoft' -or
        [Diagnostics.FileVersionInfo]::GetVersionInfo($exe[0].FullName).FileVersion -cne $version) {
      throw 'EXTRACTED_EXE_IDENTITY_UNQUALIFIED'
    }
    $receipt.signed_msedge_verified=$true
    $receipt.outcome='SIGNED_EDGE157_BINARY_IN_ARCHIVE'
  } else {
    $receipt.outcome='ARCHIVE_NO_STANDALONE_MS_EDGE_EXE'
  }
  $receipt.phase='archive-inspected-no-browser-execution'
}
catch {
  $receipt.outcome='ARCHIVE_INSPECTION_BLOCKED'
  $receipt.failure_code=($_.Exception.Message -replace '[^A-Z0-9_]','_')
}
finally {
  $receipt.system_edge_unchanged=((& $state) -ceq $before)
  Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
  $receipt.owned_cleanup_done=(!(Test-Path -LiteralPath $root))
  $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $receiptPath -Encoding utf8
}
if ($receipt.outcome -notin @('SIGNED_EDGE157_BINARY_IN_ARCHIVE','ARCHIVE_NO_STANDALONE_MS_EDGE_EXE') -or
    !$receipt.system_edge_unchanged -or !$receipt.owned_cleanup_done) {
  throw ('ARCHIVE_PROBE_UNQUALIFIED outcome='+$receipt.outcome+' phase='+$receipt.phase)
}
Write-Host ('EDGE157_MSI_ARCHIVE_OBSERVATION outcome='+$receipt.outcome+' file_count='+$receipt.file_count+
  ' extracted_bytes='+$receipt.extracted_bytes+' browser_executed=false production_admitted=false')
