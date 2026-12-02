param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][ValidateSet('normal','startup-sessions')][string]$Arm,
    [Parameter(Mandatory)][string]$Output,
    [int]$ProducerId
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or -not $IsWindows) { throw 'DISPOSABLE_WINDOWS_REQUIRED' }
function Read-Startup {
    $path = Join-Path $Output 'startup.log'
    if ((Test-Path -LiteralPath $path) -and (Get-Item -LiteralPath $path).Length -le 65536) {
        Get-Content -LiteralPath $path -ErrorAction SilentlyContinue
    }
}
if ($ProducerId) {
    $stage = 'Setup'
    $checks = [ordered]@{}
    $dimensions = [ordered]@{}
    $fault = $null
    $script:inputPhase = 'None'
    $inputMarkers = [Collections.Generic.List[string]]::new()
    try {
        Add-Type -AssemblyName UIAutomationClient
        Add-Type -AssemblyName UIAutomationTypes
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class ViewportNative {
    [StructLayout(LayoutKind.Sequential)] public struct Rect {
        public int Left, Top, Right, Bottom;
        public int Width { get { return Right-Left; } }
        public int Height { get { return Bottom-Top; } }
    }
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct GuiInfo {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Rect CaretRect;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr Extra;
    }
    // A mouse-only INPUT uses MOUSEINPUT, the largest member of the native union.
    [StructLayout(LayoutKind.Sequential)] private struct Input {
        public uint Type;
        public MouseInput Mouse;
    }
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] input, int size);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);

    public static bool ClickOwnedRoot(IntPtr root, int x, int y) {
        var point = new Point { X = x, Y = y };
        if (GetForegroundWindow() != root || WindowFromPoint(point) != root ||
            !SetCursorPos(x, y) || !GetCursorPos(out point) ||
            point.X != x || point.Y != y || WindowFromPoint(point) != root ||
            GetForegroundWindow() != root) return false;
        var down = new Input { Mouse = new MouseInput { Flags = 0x0002 } };
        var up = new Input { Mouse = new MouseInput { Flags = 0x0004 } };
        uint sent = SendInput(2, new[] { down, up }, Marshal.SizeOf(typeof(Input)));
        if (sent == 1) SendInput(1, new[] { up }, Marshal.SizeOf(typeof(Input)));
        return sent == 2;
    }
    private delegate bool EnumProc(IntPtr h, IntPtr param);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr param);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr h,StringBuilder name,int size);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h,out Rect r);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h,out Rect r);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr h,ref Point p);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h,out uint id);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread,ref GuiInfo info);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h,int command);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
    public static void Restore(IntPtr h) { ShowWindow(h,9); }
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsChild(IntPtr parent,IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int cx,int cy,uint flags);
    public static bool UsePhysicalCoordinates() { return SetThreadDpiAwarenessContext(new IntPtr(-4)) != IntPtr.Zero; }
    public static uint Owner(IntPtr h) { uint id; GetWindowThreadProcessId(h,out id); return id; }
    public static Rect Bounds(IntPtr h) { Rect r; if (!GetWindowRect(h,out r)) throw new InvalidOperationException(); return r; }
    public static Rect ClientBounds(IntPtr h) {
        Rect r; Point a=new Point(),b=new Point();
        if (!GetClientRect(h,out r)) throw new InvalidOperationException();
        b.X=r.Right; b.Y=r.Bottom;
        if(!ClientToScreen(h,ref a)||!ClientToScreen(h,ref b)) throw new InvalidOperationException();
        return new Rect {Left=a.X,Top=a.Y,Right=b.X,Bottom=b.Y};
    }
    public static IntPtr FocusWindow() {
        var g=new GuiInfo(); g.Size=(uint)Marshal.SizeOf(typeof(GuiInfo));
        return GetGUIThreadInfo(0,ref g)?g.Focus:IntPtr.Zero;
    }
    public static bool Within(IntPtr root, IntPtr child) {
        return root!=IntPtr.Zero && child!=IntPtr.Zero && (root==child || IsChild(root,child));
    }
    public static IntPtr[] VisibleBrowserChildren(IntPtr root) {
        var result=new List<IntPtr>(); int count=0;
        EnumChildWindows(root, delegate(IntPtr h,IntPtr ignored) {
            if (++count>1024) return false;
            if(!IsWindowVisible(h)) return true;
            var name=new StringBuilder(128); GetClassName(h,name,name.Capacity);
            string s=name.ToString();
            if(s!="Chrome_WidgetWin_0" && s!="Chrome_WidgetWin_1" && s!="Chrome_RenderWidgetHostHWND") return true;
            Rect r;
            if(GetWindowRect(h,out r)&&r.Width>=100&&r.Height>=100) result.Add(h);
            return true;
        },IntPtr.Zero);
        if(count>1024) throw new InvalidOperationException();
        return result.ToArray();
    }
    public static bool Resize(IntPtr h,int w,int height) {
        return SetWindowPos(h,IntPtr.Zero,0,0,w,height,0x0002|0x0004|0x0010);
    }
}
'@
        if (![ViewportNative]::UsePhysicalCoordinates()) { throw 'DPI_CONTEXT' }
        $proc = Get-Process -Id $ProducerId
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        $root = [IntPtr]::Zero
        do {
            $proc.Refresh()
            if ($proc.HasExited) { throw 'PRODUCER_EXITED' }
            $root = $proc.MainWindowHandle
            if ($root -ne [IntPtr]::Zero -and [ViewportNative]::Owner($root) -eq $ProducerId) { break }
            Start-Sleep -Milliseconds 50
        } while ([DateTime]::UtcNow -lt $deadline)
        if ($root -eq [IntPtr]::Zero -or [ViewportNative]::Owner($root) -ne $ProducerId) { throw 'OWNED_ROOT_MISSING' }
        $rootPeer = [Windows.Automation.AutomationElement]::FromHandle($root)
        if ($rootPeer.Current.AutomationId -ne 'SupraChat.MainWindow' -or $rootPeer.Current.ProcessId -ne $ProducerId) {
            throw 'OWNED_PEER_MISSING'
        }
        $walker = [Windows.Automation.TreeWalker]::ControlViewWalker
        function Find-Owned([string]$Id) {
            $peer = [Windows.Automation.AutomationElement]::FromHandle($root)
            if ($peer.Current.ProcessId -ne $ProducerId) { throw 'OWNER_CHANGED' }
            $q = [Collections.Generic.Queue[Windows.Automation.AutomationElement]]::new()
            $q.Enqueue($peer)
            $visited = 0
            while ($q.Count -and $visited -lt 256) {
                $parent = $q.Dequeue()
                for ($child = $walker.GetFirstChild($parent); $child -and $visited -lt 256; $child = $walker.GetNextSibling($child)) {
                    $visited++
                    if ($child.Current.AutomationId -eq $Id -and $child.Current.ProcessId -eq $ProducerId) { return $child }
                    if ($child.Current.FrameworkId -ne 'Chrome' -and $child.Current.AutomationId -ne 'ChatGPT.WebView') { $q.Enqueue($child) }
                }
            }
        }
        function Wait-Selected([string]$Id) {
            $until = [DateTime]::UtcNow.AddSeconds(7)
            do {
                $item = Find-Owned $Id
                if ($item) {
                    $p = $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
                    if ($p.Current.IsSelected) { return $true }
                }
                Start-Sleep -Milliseconds 100
            } while ([DateTime]::UtcNow -lt $until)
            return $false
        }
        function Mark-Input([string]$Label,[string]$Phase) {
            $script:inputPhase = "$Label.$Phase"
            $inputMarkers.Add($script:inputPhase)
        }
        function Send-Shortcut([string]$Key,[ValidateSet('StartupReturn','Sessions','Return')][string]$Label) {
            Mark-Input $Label 'OwnerCheck'
            if (![ViewportNative]::IsWindow($root) -or [ViewportNative]::Owner($root) -ne $ProducerId) { throw 'OWNER_LOST' }
            $null = [ViewportNative]::SetForegroundWindow($root)
            Mark-Input $Label 'FindFocusPeer'
            $focusId = 'Nav.Home'
            if ($Arm -eq 'startup-sessions' -and $Label -eq 'Sessions') {
                # Use the selected tab header as a native input target without switching tabs.
                $focusId = 'Tab.ChatGPT'
                $focusPeer = Find-Owned $focusId
                if (!$focusPeer -or $focusPeer.Current.IsOffscreen) { throw 'FOCUS_PEER_MISSING' }
                $tabPattern = $focusPeer.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
                if (!$tabPattern.Current.IsSelected) { throw 'FOCUS_TARGET_NOT_SELECTED' }
                $bounds = $focusPeer.Current.BoundingRectangle
                if ($bounds.IsEmpty -or $bounds.Width -lt 4 -or $bounds.Height -lt 4) {
                    throw 'FOCUS_TARGET_BOUNDS_MISSING'
                }
                $x = [int]($bounds.Left + $bounds.Width / 2)
                $y = [int]($bounds.Top + $bounds.Height / 2)
                Mark-Input $Label 'ClickEnter'
                if (![ViewportNative]::ClickOwnedRoot($root,$x,$y)) { throw 'FOCUS_CLICK_UNCONFIRMED' }
                Mark-Input $Label 'ClickReturn'
            } else {
                $focusPeer = Find-Owned $focusId
                if (!$focusPeer) { throw 'FOCUS_PEER_MISSING' }
                Mark-Input $Label 'SetFocusEnter'
                $focusPeer.SetFocus()
                Mark-Input $Label 'SetFocusReturn'
            }
            $until = [DateTime]::UtcNow.AddSeconds(3)
            $verified = $false
            Mark-Input $Label 'FocusWitnessEnter'
            do {
                $focus = [Windows.Automation.AutomationElement]::FocusedElement
                $verified = ([ViewportNative]::GetForegroundWindow() -eq $root -and $focus -and
                    $focus.Current.ProcessId -eq $ProducerId -and $focus.Current.AutomationId -eq $focusId)
                if ($verified) { break }
                Start-Sleep -Milliseconds 50
            } while ([DateTime]::UtcNow -lt $until)
            if (!$verified) { throw 'INPUT_OWNER_UNCONFIRMED' }
            Mark-Input $Label 'FocusWitnessReturn'
            if ([ViewportNative]::GetForegroundWindow() -ne $root -or [ViewportNative]::Owner($root) -ne $ProducerId) {
                throw 'FOREGROUND_LOST_BEFORE_KEY'
            }
            Mark-Input $Label 'KeyEnter'
            [Windows.Forms.SendKeys]::SendWait($Key)
            Mark-Input $Label 'KeyReturn'
        }
        function Wait-Browser {
            $until = [DateTime]::UtcNow.AddSeconds(25)
            do {
                $best = [IntPtr]::Zero; $area = 0
                foreach ($child in [ViewportNative]::VisibleBrowserChildren($root)) {
                    $r = [ViewportNative]::Bounds($child)
                    if ($r.Width*$r.Height -gt $area) { $best=$child; $area=$r.Width*$r.Height }
                }
                if ($best -ne [IntPtr]::Zero) { return $best }
                Start-Sleep -Milliseconds 100
            } while ([DateTime]::UtcNow -lt $until)
            throw 'BROWSER_CHILD_UNOBSERVED'
        }
        function Test-Geometry([IntPtr]$Browser) {
            if (![ViewportNative]::IsChild($root,$Browser) -or ![ViewportNative]::IsWindowVisible($Browser)) { return $false }
            $r = [ViewportNative]::Bounds($Browser)
            $c = [ViewportNative]::ClientBounds($root)
            $tab = Find-Owned 'Tab.ChatGPT'
            if (!$tab) { return $false }
            $header = $tab.Current.BoundingRectangle
            return ($r.Width -ge 100 -and $r.Height -ge 100 -and $r.Left -ge ($c.Left-8) -and
                $r.Top -ge ($c.Top-8) -and $r.Top -ge ($header.Bottom-8) -and
                $r.Right -le ($c.Right+8) -and $r.Bottom -le ($c.Bottom+8))
        }
        $stage = 'InitialSelection'
        $expected = if ($Arm -eq 'startup-sessions') {'Tab.Sessions'} else {'Tab.ChatGPT'}
        $checks.initial_tab = Wait-Selected $expected
        if (!$checks.initial_tab) { throw 'INITIAL_SELECTION_WRONG' }
        if ($Arm -eq 'startup-sessions') {
            $checks.startup_browser_hidden = ([ViewportNative]::VisibleBrowserChildren($root).Count -eq 0)
            if (!$checks.startup_browser_hidden) { throw 'STARTUP_BROWSER_VISIBLE' }
            $stage = 'StartupReturnShortcut'
            Send-Shortcut '^1' 'StartupReturn'
            Mark-Input 'StartupReturn' 'SelectionEnter'
            if (!(Wait-Selected 'Tab.ChatGPT')) { throw 'STARTUP_RETURN_MISSING' }
            Mark-Input 'StartupReturn' 'SelectionReturn'
        }
        $stage = 'InitialGeometry'
        $browser = Wait-Browser
        $checks.initial_geometry = Test-Geometry $browser
        if (!$checks.initial_geometry) { throw 'INITIAL_GEOMETRY_INVALID' }
        $initial = [ViewportNative]::Bounds($browser)
        $dimensions.initial_width = $initial.Width
        $dimensions.initial_height = $initial.Height
        $stage = 'Resize'
        $checks.restored_from_maximized = [ViewportNative]::IsZoomed($root)
        if ($checks.restored_from_maximized) {
            [ViewportNative]::Restore($root)
            $until = [DateTime]::UtcNow.AddSeconds(3)
            while ([ViewportNative]::IsZoomed($root) -and [DateTime]::UtcNow -lt $until) { Start-Sleep -Milliseconds 100 }
        }
        $outer = [ViewportNative]::Bounds($root)
        $initial = [ViewportNative]::Bounds($browser)
        $dpi = [ViewportNative]::GetDpiForWindow($root)
        if ($dpi -eq 0) { throw 'WINDOW_DPI_UNOBSERVED' }
        $minWidth = [int][Math]::Ceiling(900.0*$dpi/96.0)+16
        $minHeight = [int][Math]::Ceiling(650.0*$dpi/96.0)+16
        $targetWidth = $outer.Width
        $targetHeight = $outer.Height
        # Prefer an inward resize. An outward request at the desktop edge
        # may be clamped without the browser receiving a changed viewport.
        if ($outer.Width-$minWidth -ge 60) {
            $targetWidth = [Math]::Max($minWidth,$outer.Width-120)
        } elseif ($outer.Height-$minHeight -ge 60) {
            $targetHeight = [Math]::Max($minHeight,$outer.Height-120)
        }
        $dimensions.root_before_width = $outer.Width
        $dimensions.root_before_height = $outer.Height
        $dimensions.browser_before_width = $initial.Width
        $dimensions.browser_before_height = $initial.Height
        $dimensions.target_width = $targetWidth
        $dimensions.target_height = $targetHeight
        $checks.resize_request = ($targetWidth -ne $outer.Width -or $targetHeight -ne $outer.Height) -and
            [ViewportNative]::Resize($root,$targetWidth,$targetHeight)
        $checks.root_resize_observed = $false
        $checks.browser_resize_observed = $false
        $checks.resize_geometry = $false
        $newOuter = [ViewportNative]::Bounds($root)
        $current = [ViewportNative]::Bounds($browser)
        if ($checks.resize_request) {
            $until = [DateTime]::UtcNow.AddSeconds(7)
            do {
                $current = [ViewportNative]::Bounds($browser)
                $newOuter = [ViewportNative]::Bounds($root)
                $rootDelta = if ($targetWidth -ne $outer.Width) {$outer.Width-$newOuter.Width} else {$outer.Height-$newOuter.Height}
                $browserDelta = if ($targetWidth -ne $outer.Width) {$initial.Width-$current.Width} else {$initial.Height-$current.Height}
                $checks.root_resize_observed = ($rootDelta -ge 50)
                $checks.browser_resize_observed = ($browserDelta -ge 40 -and [Math]::Abs($rootDelta-$browserDelta) -le 24)
                $checks.resize_geometry = ($checks.root_resize_observed -and $checks.browser_resize_observed -and (Test-Geometry $browser))
                if ($checks.resize_geometry) { break }
                Start-Sleep -Milliseconds 100
            } while ([DateTime]::UtcNow -lt $until)
        }
        $dimensions.root_after_width = $newOuter.Width
        $dimensions.root_after_height = $newOuter.Height
        $dimensions.resized_width = $current.Width
        $dimensions.resized_height = $current.Height
        # Do not waive failed resize evidence. Continue independent
        # keyboard/visibility/focus assertions to avoid hiding further defects.
        $stage = 'SessionsShortcut'
        Send-Shortcut '^4' 'Sessions'
        Mark-Input 'Sessions' 'SelectionEnter'
        $checks.sessions_shortcut = Wait-Selected 'Tab.Sessions'
        if (!$checks.sessions_shortcut) { throw 'SESSIONS_SHORTCUT_WRONG' }
        Mark-Input 'Sessions' 'SelectionReturn'
        $until = [DateTime]::UtcNow.AddSeconds(5)
        $checks.hidden_same_window = $false
        do {
            if ([ViewportNative]::IsWindow($browser) -and [ViewportNative]::IsChild($root,$browser) -and
                ![ViewportNative]::IsWindowVisible($browser) -and [ViewportNative]::VisibleBrowserChildren($root).Count -eq 0) {
                $checks.hidden_same_window = $true
                break
            }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $until)
        if (!$checks.hidden_same_window) { throw 'HIDDEN_NATIVE_WINDOW_UNPROVEN' }
        $focusHandle = [ViewportNative]::FocusWindow()
        $checks.hidden_focus_outside_browser = ([ViewportNative]::GetForegroundWindow() -eq $root -and
            [ViewportNative]::Within($root,$focusHandle) -and ![ViewportNative]::Within($browser,$focusHandle))
        if (!$checks.hidden_focus_outside_browser) { throw 'HIDDEN_FOCUS_UNPROVEN' }
        $stage = 'ReturnShortcut'
        Send-Shortcut '^1' 'Return'
        Mark-Input 'Return' 'SelectionEnter'
        $checks.return_shortcut = Wait-Selected 'Tab.ChatGPT'
        if (!$checks.return_shortcut) { throw 'RETURN_SHORTCUT_WRONG' }
        Mark-Input 'Return' 'SelectionReturn'
        $until = [DateTime]::UtcNow.AddSeconds(7)
        $checks.return_same_window = $false
        do {
            if ([ViewportNative]::IsWindow($browser) -and (Test-Geometry $browser)) {
                $checks.return_same_window = $true
                break
            }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $until)
        if (!$checks.return_same_window) { throw 'RETURN_GEOMETRY_UNPROVEN' }
        $stage = 'ReturnFocus'
        $until = [DateTime]::UtcNow.AddSeconds(5)
        $checks.return_focus = $false
        do {
            $focusHandle = [ViewportNative]::FocusWindow()
            $focus = [Windows.Automation.AutomationElement]::FocusedElement
            $checks.return_focus = ([ViewportNative]::GetForegroundWindow() -eq $root -and
                ([ViewportNative]::Within($browser,$focusHandle) -or
                ($focus -and $focus.Current.ProcessId -eq $ProducerId -and $focus.Current.AutomationId -eq 'ChatGPT.WebView')))
            if ($checks.return_focus) { break }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $until)
        if (!$checks.return_focus) { throw 'RETURN_FOCUS_UNPROVEN' }
        $stage = 'Complete'
    } catch {
        $allowedReasons = @('OWNER_LOST','FOCUS_PEER_MISSING','FOCUS_TARGET_NOT_SELECTED','FOCUS_TARGET_BOUNDS_MISSING',
            'FOCUS_CLICK_UNCONFIRMED','INPUT_OWNER_UNCONFIRMED','FOREGROUND_LOST_BEFORE_KEY',
            'STARTUP_RETURN_MISSING','SESSIONS_SHORTCUT_WRONG','RETURN_SHORTCUT_WRONG','HIDDEN_NATIVE_WINDOW_UNPROVEN',
            'HIDDEN_FOCUS_UNPROVEN','RETURN_GEOMETRY_UNPROVEN','RETURN_FOCUS_UNPROVEN')
        $reason = if ($_.Exception.Message -cin $allowedReasons) { $_.Exception.Message } else { 'OTHER_OR_UNCLASSIFIED' }
        $fault = [ordered]@{stage=$stage;input_phase=$script:inputPhase;reason=$reason;hresult=$_.Exception.HResult}
    }
    $observerPassed = ($stage -eq 'Complete' -and !$fault -and $checks.resize_geometry)
    [ordered]@{stage=$stage;checks=$checks;dimensions=$dimensions;input_markers=@($inputMarkers.ToArray());fault=$fault;passed=$observerPassed} |
        ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Output 'observer.json')
    if (!$observerPassed) { exit 1 }
    exit 0
}
if (Test-Path -LiteralPath $Output) { throw 'FRESH_OUTPUT_REQUIRED' }
New-Item -ItemType Directory -Path $Output | Out-Null
$Output = (Resolve-Path -LiteralPath $Output).Path
$exe = (Resolve-Path -LiteralPath $Executable).Path
$env:SUPRACHAT_STARTUP_LOG = Join-Path $Output 'startup.log'
if ($Arm -eq 'startup-sessions') { $env:SUPRACHAT_INITIAL_TAB = 'Sessions' }
else { Remove-Item Env:SUPRACHAT_INITIAL_TAB -ErrorAction SilentlyContinue }
$producer=$null; $observer=$null
try {
    $producer=Start-Process -FilePath $exe -PassThru
    $argsLine='-NoProfile -File "{0}" -Executable "{1}" -Arm {2} -Output "{3}" -ProducerId {4}' -f $PSCommandPath,$exe,$Arm,$Output,$producer.Id
    $observer=Start-Process -FilePath (Join-Path $PSHOME 'pwsh.exe') -ArgumentList $argsLine -PassThru
    $deadline=[DateTime]::UtcNow.AddSeconds(80)
    while (!$producer.HasExited -and !$observer.HasExited -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
    $lines=@(Read-Startup)
    $observerPath=Join-Path $Output 'observer.json'
    $observed=if(Test-Path -LiteralPath $observerPath){Get-Content -Raw -LiteralPath $observerPath | ConvertFrom-Json}
    $attach=@($lines|Select-String ' chat-webview-stage=Attached mount-epoch=\d+ seq=\d+$').Count
    $detach=@($lines|Select-String ' chat-webview-stage=Detached mount-epoch=\d+ seq=\d+$').Count
    $fatal=@($lines|Select-String 'fatal-startup-exception').Count -gt 0
    $com=$lines|Select-String 'fatal-com-evidence depth=\d+ hresult=([0-9A-F]{8}) '|Select-Object -First 1
    $passed=(!$producer.HasExited -and $observer.HasExited -and $observer.ExitCode -eq 0 -and
        $observed.passed -and $attach -eq 1 -and $detach -eq 0 -and !$fatal)
    $receipt=[ordered]@{
        schema='suprachat-native-viewport/v1'; checkout=(git rev-parse HEAD); arm=$Arm
        assembly_sha256=(Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $exe) 'SupraChat.dll')).Hash
        attach_count=$attach;detach_count_before_cleanup=$detach;producer_fatal=$fatal
        producer_com=if($com){$com.Matches[0].Groups[1].Value}
        producer_natural_exit=if($producer.HasExited){$producer.ExitCode}
        observer=$observed;passed=$passed
    }
    $receipt|ConvertTo-Json -Depth 8|Set-Content -LiteralPath (Join-Path $Output 'receipt.json')
    $receipt|ConvertTo-Json -Depth 8 -Compress|Write-Host
    if(!$passed){exit 1}
}finally{
    foreach($process in @($observer,$producer)){
        if($process){if(!$process.HasExited){$process.Kill($true);$null=$process.WaitForExit(5000)};$process.Dispose()}
    }
}
