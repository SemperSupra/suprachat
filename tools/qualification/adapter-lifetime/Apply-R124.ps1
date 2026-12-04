param([Parameter(Mandatory)][string]$Donor, [Parameter(Mandatory)][ValidateSet('baseline','candidate')][string]$Arm)
$ErrorActionPreference = 'Stop'
foreach ($name in 'Avalonia.Controls.WebView', 'Avalonia.Controls.WebView.Core') {
    $project = Join-Path $Donor "src/$name/$name.csproj"
    $xml = [IO.File]::ReadAllText((Resolve-Path $project))
    $frameworks = '<TargetFrameworks>net8.0;net10.0;net10.0-android;net10.0-browser</TargetFrameworks>'
    if (!$xml.Contains($frameworks)) { throw "Pinned targets changed in $name." }
    $encoding = [Text.UTF8Encoding]::new([IO.File]::ReadAllBytes((Resolve-Path $project))[0] -eq 0xEF)
    [IO.File]::WriteAllText((Resolve-Path $project), $xml.Replace($frameworks, '<TargetFramework>net10.0</TargetFramework>'), $encoding)
}
if ($Arm -eq 'baseline') { exit 0 }
$path = Join-Path $Donor 'src/Avalonia.Controls.WebView/NativeWebViewControlHost.cs'
$source = [IO.File]::ReadAllText((Resolve-Path $path))
$anchor = 'var adapter = await wrapper.AdapterInitializeTask;'
if ([regex]::Matches($source, [regex]::Escape($anchor)).Count -ne 1) { throw 'Pinned await anchor changed.' }
$replacement = @"
IWebViewAdapter adapter;
                try
                {
                    adapter = await wrapper.AdapterInitializeTask;
                }
                catch (System.Runtime.InteropServices.COMException exception)
                    when (exception.HResult == unchecked((int)0x80004004) &&
                          !ReferenceEquals(_webViewReadyCompletion, completion))
                {
                    return;
                }
"@
[IO.File]::WriteAllText((Resolve-Path $path), $source.Replace($anchor, $replacement.TrimEnd()))
git -C $Donor -c core.whitespace=cr-at-eol diff --check
exit $LASTEXITCODE
