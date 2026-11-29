param()
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted') {
    throw 'CfT157 asset extraction is restricted to disposable public GitHub-hosted CI.'
}
$root = Join-Path $env:RUNNER_TEMP 'SupraChat-CfT157-Verified'
if (Test-Path -LiteralPath $root) { throw 'The owned CfT157 directory already exists.' }
$assets = @(
    @{ Name = 'chrome-win64.zip'; Kind = 'chrome'; ExpectedBytes = 209854321; Sha256 = '5f6ec40206407112702e163bf694d07f9fdc8ccbd346c70ce61fa62f716493f9'; ExpectedEntry = 'chrome-win64/chrome.exe'; Prefix = 'chrome-win64/' },
    @{ Name = 'chromedriver-win64.zip'; Kind = 'chromedriver'; ExpectedBytes = 11537069; Sha256 = '1aef985d02c9118d0034c23bb627e380b05a46950f9e17bb060a4b171056f8f0'; ExpectedEntry = 'chromedriver-win64/chromedriver.exe'; Prefix = 'chromedriver-win64/' }
)
$uriPrefix = 'https://storage.googleapis.com/chrome-for-testing-public/157.0.8103.78/win64/'
$downloads = Join-Path $env:RUNNER_TEMP ('SupraChat-CfT157-Archives-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $downloads -Force | Out-Null
try {
    New-Item -ItemType Directory -Path $root -Force | Out-Null
    foreach ($asset in $assets) {
        $file = Join-Path $downloads $asset.Name
        Invoke-WebRequest -Uri ($uriPrefix + $asset.Name) -OutFile $file -TimeoutSec 180 -MaximumRetryCount 0
        $length = (Get-Item -LiteralPath $file).Length
        if ($length -ne $asset.ExpectedBytes) { throw ('CfT157 asset length mismatch: ' + $asset.Kind) }
        if ((Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash.ToLowerInvariant() -cne $asset.Sha256) {
            throw ('CfT157 asset digest mismatch: ' + $asset.Kind)
        }
        $archive = [IO.Compression.ZipFile]::OpenRead($file)
        try {
            $entries = $archive.Entries
            if ($entries.Count -lt 1 -or $entries.Count -gt 10000) { throw ('CfT157 ZIP entry count invalid: ' + $asset.Kind) }
            if (@($entries | Where-Object FullName -CEQ $asset.ExpectedEntry).Count -ne 1) { throw ('CfT157 executable entry absent: ' + $asset.Kind) }
            [long]$uncompressed = 0
            foreach ($entry in $entries) {
                if (!$entry.FullName.StartsWith($asset.Prefix, [StringComparison]::Ordinal) -or
                    $entry.FullName.Contains('..', [StringComparison]::Ordinal) -or
                    $entry.FullName.Contains('\\', [StringComparison]::Ordinal) -or
                    $entry.FullName.Contains(':', [StringComparison]::Ordinal)) {
                    throw ('CfT157 ZIP entry outside expected root: ' + $asset.Kind)
                }
                $uncompressed += $entry.Length
                if ($uncompressed -gt 1600000000) { throw ('CfT157 expansion budget exceeded: ' + $asset.Kind) }
            }
        }
        finally { $archive.Dispose() }
        [IO.Compression.ZipFile]::ExtractToDirectory($file, $root)
        if (!(Test-Path -LiteralPath (Join-Path $root $asset.ExpectedEntry))) {
            throw ('CfT157 executable missing after verified expansion: ' + $asset.Kind)
        }
        Write-Host ('CFT157_PINNED_ASSET kind=' + $asset.Kind + ' bytes=' + $asset.ExpectedBytes + ' sha256=' + $asset.Sha256 + ' executed=false')
    }
    Write-Host 'CFT157_PINNED_PAIR_READY owner_profile_used=false model_invoked=false'
}
catch {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    throw
}
finally { Remove-Item -LiteralPath $downloads -Recurse -Force -ErrorAction SilentlyContinue }
