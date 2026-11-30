param([Parameter(Mandatory=$true)][string]$Executable,[Parameter(Mandatory=$true)][string]$Output)
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or -not $IsWindows) { throw 'DISPOSABLE_WINDOWS_REQUIRED' }
$Executable=(Resolve-Path -LiteralPath $Executable).Path
$Output=[IO.Path]::GetFullPath($Output)
if(Test-Path -LiteralPath $Output){throw 'NEW_OUTPUT_REQUIRED'}
New-Item -ItemType Directory -Path $Output | Out-Null
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
function Get-ObserverKind([Exception]$e) {
  if($null -eq $e){return 'NONE'}
  switch($e.GetType().FullName){
    'System.Runtime.InteropServices.COMException' {'COM'}
    'System.Windows.Automation.ElementNotAvailableException' {'ELEMENT_NOT_AVAILABLE'}
    'System.Reflection.TargetInvocationException' {'TARGET_INVOCATION'}
    'System.Management.Automation.MethodInvocationException' {'METHOD_INVOCATION'}
    default {'OTHER'}
  }
}
function Read-OwnedPeer($process,[string]$stage){
  $operation='Handle'
  try{
    $process.Refresh()
    if($process.MainWindowHandle -eq [IntPtr]::Zero){return [pscustomobject]@{attempted=$false;found=$false;fault=$null}}
    $operation='FromHandle'
    $root=[Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
    $operation='FindOwnedPeer'
    $condition=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,'R83.OwnedButton')
    $peer=$root.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
    $operation='ReadOwnedName'
    return [pscustomobject]@{attempted=$true;found=($null -ne $peer -and $peer.Current.Name -eq 'Owned fixture control');fault=$null}
  }catch{
    $ex=$_.Exception
    return [pscustomobject]@{attempted=$true;found=$false;fault=[ordered]@{
      stage=$stage;operation=$operation;hresult=$ex.HResult;kind=(Get-ObserverKind $ex);
      inner_hresult=$(if($null -ne $ex.InnerException){$ex.InnerException.HResult}else{$null});
      inner_kind=(Get-ObserverKind $ex.InnerException)}}
  }
}
$arms=@()
foreach($mode in @('stable','cancel')){
  foreach($observe in @($false,$true)){
    $name=$mode+'-'+$(if($observe){'uia'}else{'idle'})
    $dir=Join-Path $Output $name
    New-Item -ItemType Directory -Path $dir | Out-Null
    $p=$null; $ready=$false; $timedOut=$false; $queries=0; $found=0; $observerError=$null; $observerFault=$null; $preflight=$null; $preflightMs=0; $exitCode=$null; $producer=$null
    try {
      $p=Start-Process -FilePath $Executable -ArgumentList @(('"{0}"' -f $dir),$mode) -PassThru
      $deadline=[DateTime]::UtcNow.AddSeconds(25)
      while([DateTime]::UtcNow -lt $deadline -and -not $p.HasExited){
        if(Test-Path -LiteralPath (Join-Path $dir 'ready')){$ready=$true;break}
        Start-Sleep -Milliseconds 50
      }
      if($ready){
        # Establish whether a real owned peer can be read before navigation;
        # do not confuse lack of an exposed peer with an actual producer abort.
        $preflightWatch=[Diagnostics.Stopwatch]::StartNew()
        if($observe){
          $preflight=Read-OwnedPeer $p 'pre_navigation'
          if($preflight.fault){$observerFault=$preflight.fault;$observerError=$observerFault.hresult}
        }
        if($preflightWatch.ElapsedMilliseconds -lt 1000){Start-Sleep -Milliseconds (1000-[int]$preflightWatch.ElapsedMilliseconds)}
        $preflightMs=$preflightWatch.ElapsedMilliseconds
        Set-Content -LiteralPath (Join-Path $dir 'go') -Value 'go'
        $deadline=[DateTime]::UtcNow.AddSeconds(24)
        while([DateTime]::UtcNow -lt $deadline -and -not $p.HasExited){
          if($observe -and $queries -lt 100){
            $read=Read-OwnedPeer $p 'navigation_or_lifetime'
            if($read.attempted){$queries++}
            if($read.found){$found++}
            if($read.fault -and $null -eq $observerFault){$observerFault=$read.fault;$observerError=$observerFault.hresult}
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
       ($mode -eq 'cancel' -and $producer.navigation_succeeded -eq $false -and $producer.stop_issued -eq $true -and $producer.response_held_at_stop -eq $true -and $producer.navigation_status -in @('OperationCanceled','ConnectionAborted'))) -and
      (($observe -and $null -ne $preflight -and $preflight.found -and $found -gt 0 -and $null -eq $observerError) -or (-not $observe -and $queries -eq 0))
    $arms+= [ordered]@{arm=$name;observe=$observe;ready=$ready;timed_out=$timedOut;process_exit=$exitCode;observer_queries=$queries;owned_peer_reads=$found;observer_hresult=$observerError;first_observer_fault=$observerFault;preflight=$preflight;preflight_ms=$preflightMs;passed=[bool]$passed;producer=$producer}
    Write-Host ('R83_ARM '+$name+' passed='+[bool]$passed+' exit='+$exitCode+' owned_reads='+$found)
  }
}
$allPass=@($arms|Where-Object{-not $_.passed}).Count -eq 0
$receipt=[ordered]@{schema='suprachat-r83-webview-differential/v1';result=$(if($allPass){'PASS'}else{'EVIDENCE_INCOMPLETE_OR_FAIL'});arms=$arms;root_cause='UNKNOWN';production_authority=$false;qualification_waived=$false;disposition=$(if($allPass){'MATCHED_SYNTHETIC_NAVIGATION_OUTCOMES_NO_FATAL_REPRODUCED'}else{'PRESERVE_FIRST_NEGATIVE_AND_CLASSIFY'})}
$receipt | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $Output 'summary.json') -Encoding utf8
Write-Host ('R83_WEBVIEW_DIFFERENTIAL '+$receipt.result)
if(-not $allPass){exit 1}
