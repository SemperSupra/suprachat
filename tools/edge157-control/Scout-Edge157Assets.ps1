# Fixed public Microsoft vendor-source probe. Neither MSI nor driver is executed.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows') { throw 'PUBLIC_HOSTED_WINDOWS_REQUIRED' }
Add-Type -AssemblyName System.IO.Compression
$version = '157.0.4341.60'
$feedUri = 'https://edgeupdates.microsoft.com/api/products?view=enterprise'
$driverUri = 'https://msedgedriver.microsoft.com/157.0.4341.60/edgedriver_win64.zip'
$dir = Join-Path $env:RUNNER_TEMP ('suprachat-edge157-scout-' + [guid]::NewGuid().ToString('N'))
$receiptPath = Join-Path $env:RUNNER_TEMP 'edge157-scout.json'
if (Test-Path -LiteralPath $receiptPath) { throw 'SCOUT_RECEIPT_PATH_NOT_FRESH' }
New-Item -ItemType Directory -Path $dir -Force | Out-Null
$receipt = [ordered]@{
  schema = 'suprachat-edge157-official-asset-scout/v1'
  version = $version
  phase = 'started'
  outcome = 'UNKNOWN'
  source = 'MICROSOFT_STABLE_ENTERPRISE_RELEASE_FEED_AND_EDGEDRIVER_CDN'
  msi = $null
  driver = $null
  host_is_disposable = $true
  asset_executed = $false
  process_launched = $false
  owner_profile_used = $false
  credentials_used = $false
  provider_used = $false
  model_invoked = $false
  webview2_qualified = $false
  production_admitted = $false
}
try {
  $receipt.phase = 'fetch-official-feed'
  $feedFile = Join-Path $dir 'enterprise.json'
  Invoke-WebRequest -Uri $feedUri -OutFile $feedFile -TimeoutSec 120 -MaximumRetryCount 0
  $feedLength = (Get-Item -LiteralPath $feedFile).Length
  if ($feedLength -lt 1024 -or $feedLength -gt 30000000) { throw 'OFFICIAL_FEED_SIZE_UNQUALIFIED' }
  $feed = Get-Content -LiteralPath $feedFile -Raw | ConvertFrom-Json -Depth 48
  $stable = @($feed | Where-Object { $_.Product -ceq 'Stable' })
  if ($stable.Count -ne 1) { throw 'STABLE_RELEASE_FEED_AMBIGUOUS' }
  $matching = @($stable[0].Releases | Where-Object {
    $_.ProductVersion -ceq $version -and $_.Architecture -ceq 'x64' -and $_.Platform -ceq 'Windows'
  })
  if ($matching.Count -ne 1) { throw 'EXACT_EDGE_RELEASE_MISSING_OR_AMBIGUOUS' }
  $msis = @($matching[0].Artifacts | Where-Object { $_.ArtifactName -ceq 'msi' })
  if ($msis.Count -ne 1) { throw 'EXACT_EDGE_MSI_MISSING_OR_AMBIGUOUS' }
  $msi = $msis[0]
  $uri = [uri]$msi.Location
  if ($uri.Scheme -cne 'https' -or $uri.Host -cnotin @('msedge.sf.dl.delivery.mp.microsoft.com', 'msedge.b.tlu.dl.delivery.mp.microsoft.com') -or $uri.AbsolutePath -cnotmatch '/MicrosoftEdgeEnterpriseX64\.msi$') {
    throw 'MSI_HOST_OR_PATH_NOT_VENDOR_ALLOWLISTED'
  }
  if ($msi.HashAlgorithm -cne 'SHA256' -or $msi.Hash -cnotmatch '^[A-Fa-f0-9]{64}$' -or [long]$msi.SizeInBytes -lt 100000000 -or [long]$msi.SizeInBytes -gt 400000000) {
    throw 'MSI_OFFICIAL_METADATA_INVALID'
  }
  $receipt.phase = 'hash-official-msi'
  $msiPath = Join-Path $dir 'MicrosoftEdgeEnterpriseX64.msi'
  Invoke-WebRequest -Uri $uri.AbsoluteUri -OutFile $msiPath -TimeoutSec 180 -MaximumRetryCount 0
  $msiSize = (Get-Item -LiteralPath $msiPath).Length
  $msiHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $msiPath).Hash.ToLowerInvariant()
  if ($msiSize -ne [long]$msi.SizeInBytes -or $msiHash -cne $msi.Hash.ToLowerInvariant()) { throw 'MSI_BYTES_DISAGREE_WITH_OFFICIAL_FEED' }
  $signature = Get-AuthenticodeSignature -LiteralPath $msiPath
  if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'Microsoft') { throw 'MSI_SIGNATURE_NOT_VALIDATED' }
  $receipt.msi = [ordered]@{
    version = $version; bytes = $msiSize; sha256 = $msiHash
    feed_matches = $true; signature_status = 'Valid'; signer_microsoft = $true; vendor_host = $uri.Host
  }
  Write-Host ('EDGE157_SCOUT_MSI version=' + $version + ' bytes=' + $msiSize + ' sha256=' + $msiHash + ' signed=true executed=false')
  $receipt.phase = 'hash-official-driver'
  $driverFile = Join-Path $dir 'edgedriver_win64.zip'
  Invoke-WebRequest -Uri $driverUri -OutFile $driverFile -TimeoutSec 180 -MaximumRetryCount 0
  $driverSize = (Get-Item -LiteralPath $driverFile).Length
  if ($driverSize -lt 1000000 -or $driverSize -gt 80000000) { throw 'DRIVER_ARCHIVE_SIZE_UNQUALIFIED' }
  $driverHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $driverFile).Hash.ToLowerInvariant()
  $zip = [IO.Compression.ZipFile]::OpenRead($driverFile)
  try {
    $entries = @($zip.Entries)
    if ($entries.Count -lt 1 -or $entries.Count -gt 50 -or @($entries | Where-Object { $_.FullName -ceq 'msedgedriver.exe' }).Count -ne 1) { throw 'DRIVER_ARCHIVE_STRUCTURE_INVALID' }
    foreach ($entry in $entries) {
      if ($entry.FullName.Contains('..') -or $entry.FullName.Contains('\') -or $entry.FullName.Contains(':')) { throw 'DRIVER_ARCHIVE_PATH_UNQUALIFIED' }
    }
  } finally { $zip.Dispose() }
  $receipt.driver = [ordered]@{
    version = $version; bytes = $driverSize; sha256 = $driverHash
    vendor_host = 'msedgedriver.microsoft.com'; expected_binary_present = $true
  }
  Write-Host ('EDGE157_SCOUT_DRIVER version=' + $version + ' bytes=' + $driverSize + ' sha256=' + $driverHash + ' executed=false')
  $receipt.phase = 'qualified-hashes-only'
  $receipt.outcome = 'OFFICIAL_HASH_ONLY_QUALIFIED'
}
catch {
  $receipt.outcome = 'OFFICIAL_ASSET_DISCOVERY_BLOCKED'
  $receipt.failure_code = ($_.Exception.Message -replace '[^A-Z0-9_]', '_')
  # No external payloads, paths or secrets cross the metadata boundary.
}
finally {
  Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction SilentlyContinue
  $receipt | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $receiptPath -Encoding utf8
}
if ($receipt.outcome -cne 'OFFICIAL_HASH_ONLY_QUALIFIED') {
  throw ('Edge157 scout blocked; phase=' + $receipt.phase + '; outcome=' + $receipt.outcome)
}
Write-Host 'EDGE157_SCOUT_HASH_ONLY_PASS no_browser_or_driver_executed=true'
