param(
    [Parameter(Mandatory)][string]$Donor,
    [Parameter(Mandatory)][string]$Output,
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$Donor = (Resolve-Path $Donor).Path
$relativeHost = 'src/Avalonia.Controls.WebView/NativeWebViewControlHost.cs'
$hostPath = Join-Path $Donor $relativeHost

function Get-Continuation([string]$Name) {
    $source = [IO.File]::ReadAllText($hostPath)
    $pattern = '(?ms)^ {12}async void CompleteAdapter\(WebViewAdapter\.AdapterWrapper wrapper\)\r?\n(?<body> {12}\{.*?^ {12}\})'
    $matches = [regex]::Matches($source, $pattern)
    if ($matches.Count -ne 1) { throw 'Pinned continuation boundary changed.' }
    return "async Task $Name(AdapterWrapper wrapper)`n" + $matches[0].Groups['body'].Value + "`n"
}

$baseline = Get-Continuation 'CompleteBaseline'
$apply = Join-Path $PSScriptRoot '../adapter-lifetime/Apply-R124.ps1'
pwsh -NoProfile -File $apply -Donor $Donor -Arm candidate
if ($LASTEXITCODE) { exit $LASTEXITCODE }
$candidate = Get-Continuation 'CompleteCandidate'
$null = New-Item -ItemType Directory -Path $Output
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'CompletionPolicy.csproj') -Destination $Output
$template = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Program.template') -Raw
$template.Replace('/* BASELINE */', $baseline).Replace('/* CANDIDATE */', $candidate) |
    Set-Content -LiteralPath (Join-Path $Output 'Program.cs')
& $Dotnet run --project (Join-Path $Output 'CompletionPolicy.csproj') -c Release
exit $LASTEXITCODE
