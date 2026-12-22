$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class CurHide {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int ht, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, int data, UIntPtr extra);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L,T,R,B; }
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X,Y; }
  [StructLayout(LayoutKind.Sequential)] public struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public POINT ptScreenPos; }
  [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CURSORINFO info);
  public static IntPtr FindMain(uint pid){IntPtr found=IntPtr.Zero;EnumWindows((h,l)=>{uint p;GetWindowThreadProcessId(h,out p);if(p==pid&&IsWindowVisible(h)){bool has=false;EnumChildWindows(h,(c,x)=>{var b=new StringBuilder(64);GetClassName(c,b,64);if(b.ToString()=="Static"){has=true;return false;}return true;},IntPtr.Zero);if(has){found=h;return false;}}return true;},IntPtr.Zero);return found;}
  public static RECT Rect(IntPtr h){RECT r;GetWindowRect(h,out r);return r;}
  public static int VisibleCount(uint pid){int c=0;EnumWindows((h,l)=>{uint p;GetWindowThreadProcessId(h,out p);if(p==pid&&IsWindowVisible(h))c++;return true;},IntPtr.Zero);return c;}
  public static string State(string label) {
    var ci=new CURSORINFO(); ci.cbSize=Marshal.SizeOf(typeof(CURSORINFO));
    bool ok=GetCursorInfo(ref ci); POINT p; GetCursorPos(out p);
    return string.Format("{0}: cursorInfoOk={1} showing={2} handle=0x{3:X} at=({4},{5})", label, ok, (ci.flags & 1) != 0, ci.hCursor.ToInt64(), p.X, p.Y);
  }
  public static int ScreenW(){return GetSystemMetrics(0);} public static int ScreenH(){return GetSystemMetrics(1);}
}
'@
[CurHide]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
$p = Get-Process Usb3VideoPlayer -ErrorAction Stop | Select-Object -First 1
$pidValue = $p.Id
$main = [CurHide]::FindMain([uint32]$pidValue)
if ($main -eq [IntPtr]::Zero) { throw 'main window not found' }
$log = 'artifacts\cursor-test\input.log'
function SetMouse([int]$x, [int]$y, [int]$wait = 420) {
    [CurHide]::SetCursorPos($x, $y) | Out-Null
    Start-Sleep -Milliseconds 40
    # A tiny real relative move makes Windows deliver WM_MOUSEMOVE even when the window is not yet active.
    [CurHide]::mouse_event(0x0001, 1, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds $wait
}
function State([string]$label) { Write-Output ([CurHide]::State($label)) }
function CountLog([string]$pat) { if(Test-Path $log){ return @(Select-String -Path $log -Pattern $pat).Count } return 0 }
function RClick([int]$x,[int]$y) { SetMouse $x $y 250; [CurHide]::mouse_event(0x0008,0,0,0,[UIntPtr]::Zero); Start-Sleep -Milliseconds 80; [CurHide]::mouse_event(0x0010,0,0,0,[UIntPtr]::Zero); Start-Sleep -Milliseconds 700 }
function Esc { [CurHide]::keybd_event(0x1B,0,0,[UIntPtr]::Zero); Start-Sleep -Milliseconds 60; [CurHide]::keybd_event(0x1B,0,2,[UIntPtr]::Zero); Start-Sleep -Milliseconds 600 }

$cur = New-Object CurHide+POINT; [CurHide]::GetCursorPos([ref]$cur) | Out-Null
$sw = [CurHide]::ScreenW(); $sh = [CurHide]::ScreenH()
$px = if ($cur.X -gt 1900) { 120 } else { 2100 }; $py = 160
[CurHide]::SetWindowPos($main, [IntPtr](-1), $px, $py, 1120, 630, 0x0040) | Out-Null
Start-Sleep -Milliseconds 800
$r = New-Object CurHide+RECT; [CurHide]::GetWindowRect($main, [ref]$r) | Out-Null
$cx = [int](($r.L + $r.R) / 2); $cy = [int](($r.T + $r.B) / 2)
State 'WINDOW_PLACED'
SetMouse $cx $cy 650
State 'INTERIOR_CENTER'
SetMouse ($cx + 120) ($cy + 40) 350
State 'INTERIOR_MOVING'
$h2Before = CountLog 'HoverEdge=2'
SetMouse ($r.R - 4) $cy 600
State 'RIGHT_EDGE_HOVER'
Write-Output ("  hoverEdge=2 delta=" + ((CountLog 'HoverEdge=2') - $h2Before))
SetMouse ($r.L + 4) ($r.T + 4) 500
State 'TOPLEFT_HOVER'
SetMouse $cx $cy 450
State 'INTERIOR_AGAIN'
RClick $cx $cy
Write-Output ("  menuVisibleWindows=" + [CurHide]::VisibleCount([uint32]$pidValue))
State 'CONTEXT_MENU_OPEN'
Esc
Write-Output ("  afterEscVisibleWindows=" + [CurHide]::VisibleCount([uint32]$pidValue))
State 'AFTER_MENU_CLOSED'
$outX = if ($r.R + 70 -lt $sw) { $r.R + 70 } else { [Math]::Max(5, $r.L - 70) }
SetMouse $outX ($r.T + 200) 650
State 'OUTSIDE_WINDOW'
SetMouse $cx $cy 650
State 'BACK_INSIDE'
