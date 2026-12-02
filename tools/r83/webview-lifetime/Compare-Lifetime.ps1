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
function Read-OwnedPeer([IntPtr]$ownerHandle,[int]$producerId,[string]$stage){
  $operation='FromHandle'
  try{
    $root=[Windows.Automation.AutomationElement]::FromHandle($ownerHandle)
    $operation='VerifyOwner'
    if($root.Current.ProcessId -ne $producerId){throw 'UIA_ROOT_PROCESS_MISMATCH'}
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
foreach($mode in @('attached','detach')){
  foreach($observe in @($false,$true)){
    $name=$mode+'-'+$(if($observe){'uia'}else{'idle'})
    $dir=Join-Path $Output $name
    New-Item -ItemType Directory -Path $dir | Out-Null
    $p=$null; $ready=$false; $decision=$false; $timedOut=$false; $queries=0; $found=0; $observerError=$null; $observerFault=$null; $exitCode=$null; $producer=$null
    try {
      $p=Start-Process -FilePath $Executable -ArgumentList @(('"{0}"' -f $dir),$mode) -PassThru
      $deadline=[DateTime]::UtcNow.AddSeconds(25)
      while([DateTime]::UtcNow -lt $deadline -and -not $p.HasExited){
        if(Test-Path -LiteralPath (Join-Path $dir 'ready')){$ready=$true;break}
        Start-Sleep -Milliseconds 50
      }
      if($ready){
        $ownerHandle=[IntPtr]::new([long]::Parse(
          (Get-Content -Raw -LiteralPath (Join-Path $dir 'owner-hwnd')),
          [Globalization.CultureInfo]::InvariantCulture))
        if($ownerHandle -eq [IntPtr]::Zero){throw 'OWNER_WINDOW_HANDLE_REQUIRED'}
        # Match the pre-decision delay. Neither arm makes UIA calls before it.
        Start-Sleep -Milliseconds 1000
        Set-Content -LiteralPath (Join-Path $dir 'go') -Value 'go'
        $deadline=[DateTime]::UtcNow.AddSeconds(24)
        while([DateTime]::UtcNow -lt $deadline -and -not $p.HasExited){
          if(-not $decision){$decision=Test-Path -LiteralPath (Join-Path $dir 'decision')}
          if($decision -and $observe -and $queries -lt 16 -and
             -not (Test-Path -LiteralPath (Join-Path $dir 'observation-ended'))){
            $read=Read-OwnedPeer $ownerHandle $p.Id 'post_decision'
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
    $passed=$ready -and $decision -and -not $timedOut -and $exitCode -eq 0 -and $null -ne $producer -and
      $producer.schema -eq 'suprachat-r94-webview-tab-detach/v1' -and $producer.mode -eq $mode -and
      $producer.phase -eq 'complete' -and $producer.adapter_ready -eq $true -and $producer.request_observed -eq $true -and
      $producer.attached -eq $true -and $producer.response_held_at_decision -eq $true -and
      $producer.decision_observed -eq $true -and $producer.production_authority -eq $false -and
      (($mode -eq 'attached' -and $producer.navigation_succeeded -eq $true -and $producer.detached_before_shutdown -eq $false -and $producer.selection_issued -eq $false) -or
       ($mode -eq 'detach' -and $producer.detached_before_shutdown -eq $true -and $producer.selection_issued -eq $true)) -and
      (($observe -and $found -gt 0 -and $null -eq $observerError) -or (-not $observe -and $queries -eq 0))
    $arms+= [ordered]@{arm=$name;observe=$observe;ready=$ready;decision=$decision;timed_out=$timedOut;process_exit=$exitCode;observer_queries=$queries;owned_peer_reads=$found;observer_hresult=$observerError;first_observer_fault=$observerFault;passed=[bool]$passed;producer=$producer}
    Write-Host ('R94_ARM '+$name+' passed='+[bool]$passed+' exit='+$exitCode+' owned_reads='+$found)
  }
}
$allPass=@($arms|Where-Object{-not $_.passed}).Count -eq 0
$receipt=[ordered]@{schema='suprachat-r94-webview-detach-differential/v1';result=$(if($allPass){'PASS'}else{'EVIDENCE_INCOMPLETE_OR_FAIL'});arms=$arms;root_cause='UNKNOWN';production_authority=$false;qualification_waived=$false;disposition=$(if($allPass){'MATCHED_SYNTHETIC_TAB_OUTCOMES_NO_FATAL_REPRODUCED'}else{'PRESERVE_FIRST_NEGATIVE_AND_CLASSIFY'})}
$receipt | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $Output 'summary.json') -Encoding utf8
Write-Host ('R94_WEBVIEW_DETACH_DIFFERENTIAL '+$receipt.result)
if(-not $allPass){exit 1}
