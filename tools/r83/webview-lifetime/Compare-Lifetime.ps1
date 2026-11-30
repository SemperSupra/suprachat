param([Parameter(Mandatory=$true)][string]$Executable,[Parameter(Mandatory=$true)][string]$Output)
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or -not $IsWindows) { throw 'DISPOSABLE_WINDOWS_REQUIRED' }
$Executable=(Resolve-Path -LiteralPath $Executable).Path
$Output=[IO.Path]::GetFullPath($Output)
if(Test-Path -LiteralPath $Output){throw 'NEW_OUTPUT_REQUIRED'}
New-Item -ItemType Directory -Path $Output | Out-Null
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$arms=@()
foreach($mode in @('stable','cancel')){
  foreach($observe in @($false,$true)){
    $name=$mode+'-'+$(if($observe){'uia'}else{'idle'})
    $dir=Join-Path $Output $name
    New-Item -ItemType Directory -Path $dir | Out-Null
    $p=$null; $ready=$false; $timedOut=$false; $queries=0; $found=0; $observerError=$null; $exitCode=$null; $producer=$null
    try {
      $p=Start-Process -FilePath $Executable -ArgumentList @(('"{0}"' -f $dir),$mode) -PassThru
      $deadline=[DateTime]::UtcNow.AddSeconds(25)
      while([DateTime]::UtcNow -lt $deadline -and -not $p.HasExited){
        if(Test-Path -LiteralPath (Join-Path $dir 'ready')){$ready=$true;break}
        Start-Sleep -Milliseconds 50
      }
      if($ready){
        Set-Content -LiteralPath (Join-Path $dir 'go') -Value 'go'
        $deadline=[DateTime]::UtcNow.AddSeconds(24)
        while([DateTime]::UtcNow -lt $deadline -and -not $p.HasExited){
          if($observe -and $queries -lt 100){
            try{
              $p.Refresh()
              if($p.MainWindowHandle -ne [IntPtr]::Zero){
                $queries++
                $root=[Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
                $condition=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,'R83.OwnedButton')
                $peer=$root.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
                if($null -ne $peer -and $peer.Current.Name -eq 'Owned fixture control'){$found++}
              }
            }catch{
              # Only fixed HRESULT; observer evidence is not producer evidence.
              if($null -eq $observerError){$observerError=$_.Exception.HResult}
            }
          }
          Start-Sleep -Milliseconds 100
        }
      }
      if(-not $p.HasExited -and -not $p.WaitForExit(5000)){
        $timedOut=$true
        $p.Kill($true); $p.WaitForExit(5000) | Out-Null
      }
      if($p.HasExited){$exitCode=$p.ExitCode}
      $receiptPath=Join-Path $dir 'producer.json'
      if(Test-Path -LiteralPath $receiptPath){
        if((Get-Item -LiteralPath $receiptPath).Length -gt 16384){throw 'PRODUCER_RECEIPT_BOUND'}
        $producer=Get-Content -Raw -LiteralPath $receiptPath | ConvertFrom-Json
      }
    }finally{
      if($null -ne $p -and -not $p.HasExited){$p.Kill($true);$p.WaitForExit(5000)|Out-Null}
      if($null -ne $p){$p.Dispose()}
    }
    $passed=$ready -and -not $timedOut -and $exitCode -eq 0 -and $null -ne $producer -and
      $producer.schema -eq 'suprachat-r83-native-webview-lifetime/v1' -and $producer.mode -eq $mode -and
      $producer.phase -eq 'complete' -and $producer.adapter_ready -eq $true -and $producer.request_observed -eq $true -and
      $producer.navigation_observed -eq $true -and $producer.production_authority -eq $false -and
      (($mode -eq 'stable' -and $producer.navigation_succeeded -eq $true -and $producer.stop_issued -eq $false) -or
       ($mode -eq 'cancel' -and $producer.navigation_succeeded -eq $false -and $producer.stop_issued -eq $true -and $producer.navigation_status -eq 'OperationCanceled')) -and
      (($observe -and $found -gt 0 -and $null -eq $observerError) -or (-not $observe -and $queries -eq 0))
    $arms+= [ordered]@{arm=$name;observe=$observe;ready=$ready;timed_out=$timedOut;process_exit=$exitCode;observer_queries=$queries;owned_peer_reads=$found;observer_hresult=$observerError;passed=[bool]$passed;producer=$producer}
    Write-Host ('R83_ARM '+$name+' passed='+[bool]$passed+' exit='+$exitCode+' owned_reads='+$found)
  }
}
$allPass=@($arms|Where-Object{-not $_.passed}).Count -eq 0
$receipt=[ordered]@{schema='suprachat-r83-webview-differential/v1';result=$(if($allPass){'PASS'}else{'EVIDENCE_INCOMPLETE_OR_FAIL'});arms=$arms;root_cause='UNKNOWN';production_authority=$false;qualification_waived=$false;disposition=$(if($allPass){'MATCHED_SYNTHETIC_NAVIGATION_OUTCOMES_NO_FATAL_REPRODUCED'}else{'PRESERVE_FIRST_NEGATIVE_AND_CLASSIFY'})}
$receipt | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $Output 'summary.json') -Encoding utf8
Write-Host ('R83_WEBVIEW_DIFFERENTIAL '+$receipt.result)
if(-not $allPass){exit 1}
