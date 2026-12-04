param([Parameter(Mandatory)][string]$Donor, [Parameter(Mandatory)][ValidateSet('baseline','candidate')][string]$Arm)
$ErrorActionPreference = 'Stop'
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
git -C $Donor diff --check
exit $LASTEXITCODE
