#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Checkout,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{32}$')][string]$Attempt,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{64}$')][string]$AppHostHash,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{64}$')][string]$ManagedHash
)

$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath (Join-Path $Directory 'receipt.json')
if ($file.Length -gt 16384) { throw 'CONPTY_RECEIPT_OVERSIZED' }
$receipt = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
$identity = $receipt.qualification_identity
if ($receipt.schema -cne 'suprachat-r84-native-conpty-product/v1' -or
    $receipt.result -cne 'PASS' -or $receipt.production_authority -isnot [bool] -or $receipt.production_authority -or
    $identity.schema -cne 'suprachat-conpty-qualification-identity/v1') {
    throw 'CONPTY_RECEIPT_SCHEMA_OR_SCOPE'
}
if ($receipt.attempt_id -cne $Attempt -or $identity.checkout_sha -cne $Checkout -or
    $identity.apphost_sha256 -cne $AppHostHash -or $identity.managed_sha256 -cne $ManagedHash) {
    throw 'CONPTY_RECEIPT_WRONG_IDENTITY'
}
if ($identity.runtime_version -cnotmatch '^10\.0\.[0-9]+(?:\.[0-9]+)?$' -or
    ($identity.windows_build -isnot [int] -and $identity.windows_build -isnot [long]) -or
    $identity.windows_build -lt 17763 -or $identity.windows_build -gt 99999) {
    throw 'CONPTY_RECEIPT_RUNTIME_UNAVAILABLE'
}
$result = Get-Item -LiteralPath (Join-Path $Directory 'result.csv')
if ($result.Length -gt 16384 -or
    $receipt.result_sha256 -cne (Get-FileHash -LiteralPath $result.FullName).Hash.ToLowerInvariant()) {
    throw 'CONPTY_RECEIPT_WRONG_PRODUCT'
}
