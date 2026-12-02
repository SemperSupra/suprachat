param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][ValidateSet('early','settled')][string]$Arm,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -ne 'true' -or -not $IsWindows){throw 'DISPOSABLE_WINDOWS_REQUIRED'}
if(Test-Path -LiteralPath $Output){throw 'FRESH_OUTPUT_REQUIRED'}
New-Item -ItemType Directory -Path $Output|Out-Null
$Output=(Resolve-Path -LiteralPath $Output).Path
$exe=(Resolve-Path -LiteralPath $Executable).Path
$env:SUPRACHAT_STARTUP_LOG=Join-Path $Output 'startup.log'
Remove-Item Env:SUPRACHAT_INITIAL_TAB -ErrorAction SilentlyContinue
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ShutdownNative {
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint id);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd,uint msg,IntPtr wparam,IntPtr lparam);
    public static bool CloseOwned(IntPtr hwnd,uint owner) {
        uint actual;
        return IsWindow(hwnd)&&GetWindowThreadProcessId(hwnd,out actual)!=0&&actual==owner&&
            PostMessage(hwnd,0x0010,IntPtr.Zero,IntPtr.Zero);
    }
}
'@
function Read-Startup{
    $path=Join-Path $Output 'startup.log'
    if((Test-Path -LiteralPath $path) -and (Get-Item -LiteralPath $path).Length -le 65536){
        Get-Content -LiteralPath $path -ErrorAction SilentlyContinue
    }
}
function Get-NavigationBefore([object[]]$Lines,[DateTimeOffset]$Boundary){
    $count=0
    foreach($line in $Lines){
        if($line -cmatch '^(\S+) chat-webview-stage=Navigation(Succeeded|Failed) mount-epoch=\d+ seq=\d+$'){
            $time=[DateTimeOffset]::Parse($Matches[1],[Globalization.CultureInfo]::InvariantCulture)
            if($time -le $Boundary){$count++}
        }
    }
    return $count
}
$producer=$null;$stage='Launch';$closePosted=$false;$earlyWitness=$false;$settledWitness=$false
$exitCode=$null;$fault=$null;$before=$null;$after=$null;$observedWindow=$false
try{
    $producer=Start-Process -FilePath $exe -PassThru
    $stage='WaitForOwnedWindow'
    $deadline=[DateTime]::UtcNow.AddSeconds($(if($Arm -eq 'early'){15}else{45}))
    do{
        $producer.Refresh()
        if($producer.HasExited){break}
        $hwnd=$producer.MainWindowHandle
        $lines=@(Read-Startup)
        $attached=@($lines|Select-String ' chat-webview-stage=Attached mount-epoch=1 seq=\d+$').Count -eq 1
        $environment=@($lines|Select-String ' chat-webview-stage=EnvironmentRequested mount-epoch=0 seq=\d+$').Count -eq 1
        $nav=@($lines|Select-String ' chat-webview-stage=Navigation(Succeeded|Failed) mount-epoch=\d+ seq=\d+$').Count
        if($hwnd -ne [IntPtr]::Zero -and $attached -and $environment){
            $observedWindow=$true
            if($Arm -eq 'early' -or $nav -gt 0){break}
        }
        Start-Sleep -Milliseconds 20
    }while([DateTime]::UtcNow -lt $deadline)
    if($producer.HasExited){$stage='ExitedBeforeRequest'}
    elseif(!$observedWindow -or !$attached -or !$environment -or ($Arm -eq 'settled' -and $nav -eq 0)){$stage='PreconditionMissing'}
    elseif($Arm -eq 'early' -and $nav -gt 0){$stage='EarlyBoundaryMissed'}
    else{
        $stage='CloseRequest'
        $before=[DateTimeOffset]::UtcNow
        $closePosted=[ShutdownNative]::CloseOwned($hwnd,[uint32]$producer.Id)
        $after=[DateTimeOffset]::UtcNow
        if($closePosted){
            $stage='AwaitNaturalExit'
            $null=$producer.WaitForExit(15000)
            $producer.Refresh()
            if($producer.HasExited){$exitCode=$producer.ExitCode}
        }
    }
}catch{
    $fault=[ordered]@{stage=$stage;hresult=$_.Exception.HResult}
}finally{
    try{
        if($producer -and $producer.HasExited){$exitCode=$producer.ExitCode}
        $lines=@(Read-Startup)
        $navBefore=if($before){Get-NavigationBefore $lines $before}else{0}
        $navThrough=if($after){Get-NavigationBefore $lines $after}else{0}
        $earlyWitness=($closePosted -and $Arm -eq 'early' -and $navThrough -eq 0)
        $settledWitness=($closePosted -and $Arm -eq 'settled' -and $navBefore -gt 0)
        $fatal=@($lines|Select-String 'fatal-startup-exception').Count -gt 0
        $closed=@($lines|Select-String ' chat-webview-stage=WindowClosed mount-epoch=\d+ seq=\d+$').Count -eq 1
        $lifetimeReturned=@($lines|Select-String ' desktop-lifetime-returned$').Count -eq 1
        $attach=@($lines|Select-String ' chat-webview-stage=Attached mount-epoch=\d+ seq=\d+$').Count
        $detach=@($lines|Select-String ' chat-webview-stage=Detached mount-epoch=\d+ seq=\d+$').Count
        $com=$lines|Select-String 'fatal-com-evidence depth=\d+ hresult=([0-9A-F]{8}) '|Select-Object -First 1
        $passed=($closePosted -and ($earlyWitness -or $settledWitness) -and $null -ne $exitCode -and $exitCode -eq 0 -and
            $closed -and $lifetimeReturned -and !$fatal -and !$fault -and $attach -eq 1)
        $result=if($passed){'PASS'}elseif(!$closePosted -or !($earlyWitness -or $settledWitness)){'EVIDENCE_INCOMPLETE'}else{'FAIL'}
        $receipt=[ordered]@{
            schema='suprachat-native-shutdown/v1';checkout=(git rev-parse HEAD);arm=$Arm
            assembly_sha256=(Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $exe) 'SupraChat.dll')).Hash
            stage=$stage;result=$result;owned_window_observed=$observedWindow;close_posted=$closePosted
            navigation_before_dispatch=$navBefore;navigation_through_dispatch=$navThrough
            early_before_observed_navigation=$earlyWitness;settled_after_observed_navigation=$settledWitness
            pending_controller_creation='NOT_DIRECTLY_OBSERVED'
            natural_exit=$exitCode;window_closed=$closed;lifetime_returned=$lifetimeReturned
            attach_count=$attach;detach_count=$detach;producer_fatal=$fatal
            producer_com=if($com){$com.Matches[0].Groups[1].Value}
            fault=$fault;passed=$passed
        }
        $receipt|ConvertTo-Json -Depth 5|Set-Content -LiteralPath (Join-Path $Output 'receipt.json')
        $receipt|ConvertTo-Json -Depth 5 -Compress|Write-Host
    }finally{
        if($producer){if(!$producer.HasExited){$producer.Kill($true);$null=$producer.WaitForExit(5000)};$producer.Dispose()}
    }
}
if(!$passed){exit 1}
