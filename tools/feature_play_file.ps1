param([Parameter(Mandatory=$true)][string]$File, [int]$ShotAfterMs = 2200, [string]$Shot = 'artifacts\feature-test\local-playing.png')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices; using System.Text;
public static class FeatNative {
  public delegate bool E(IntPtr h, IntPtr l);
  [StructLayout(LayoutKind.Sequential)] public struct RECT{public int L,T,R,B;}
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
  [DllImport("user32.dll")] static extern bool EnumWindows(E c, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr p, E c, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder b, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder b, int n);
  [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, string l);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int ht, uint flags);
  public static IntPtr Find(uint id, string part) { IntPtr f=IntPtr.Zero; EnumWindows((h,l)=>{uint p;GetWindowThreadProcessId(h,out p);if(p==id&&IsWindowVisible(h)){var b=new StringBuilder(256);GetWindowTextW(h,b,256);if(b.ToString().Contains(part)){f=h;return false;}}return true;},IntPtr.Zero); return f; }
  public static IntPtr FindChild(IntPtr parent, int ctrlId) { IntPtr f=IntPtr.Zero; EnumChildWindows(parent,(h,l)=>{if(GetDlgCtrlID(h)==ctrlId){f=h;return false;}return true;},IntPtr.Zero); return f; }
  public static IntPtr FindMainByStatic(uint id){IntPtr f=IntPtr.Zero;EnumWindows((h,l)=>{uint p;GetWindowThreadProcessId(h,out p);if(p==id&&IsWindowVisible(h)){bool has=false;EnumChildWindows(h,(c,x)=>{var b=new StringBuilder(32);GetClassName(c,b,32);if(b.ToString()=="Static"){has=true;return false;}return true;},IntPtr.Zero);if(has){f=h;return false;}}return true;},IntPtr.Zero);return f;}
  public static string Tree(IntPtr parent, int depth=0) { var s=new StringBuilder(); EnumChildWindows(parent,(h,l)=>{var b=new StringBuilder(128);GetClassName(h,b,128);var t=new StringBuilder(128);GetWindowTextW(h,t,128);if(b.ToString().StartsWith("VLC")||b.ToString()=="Static"||b.ToString().Contains("VLC")) s.AppendLine(new string(' ',depth*2)+h+" | "+b+" | vis="+IsWindowVisible(h)+" | "+t);return true;},IntPtr.Zero); return s.ToString(); }
}
'@
[FeatNative]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
$p = Get-Process Usb3VideoPlayer -ErrorAction Stop | Select-Object -First 1
$pidValue = $p.Id
function VisibleCount { return @([FeatNative]::FindMainByStatic(0)).Count }
function MainHwnd { return [FeatNative]::FindMainByStatic([uint32]$pidValue) }
$main = MainHwnd
if ($main -eq [IntPtr]::Zero) { throw 'main window not found' }
# right click near centre via top-level message (client coords 500,300)
[FeatNative]::PostMessage($main, 0x0205, [IntPtr]::Zero, [IntPtr]((300 -shl 16) -bor 500)) | Out-Null
Start-Sleep -Milliseconds 650
if (Test-Path 'tools\uia_run.ps1') {
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File 'tools\uia_run.ps1' -ProcessId $pidValue -Steps 'invoke:播放本地文件…' 2>&1 | Select-Object -First 2
}
Start-Sleep -Milliseconds 1000
$dlg = [FeatNative]::Find([uint32]$pidValue, '选择本地视频文件')
if ($dlg -eq [IntPtr]::Zero) { throw 'open-file dialog not found' }
$edit = [FeatNative]::FindChild($dlg, 1148)
$open = [FeatNative]::FindChild($dlg, 1)
if ($edit -eq [IntPtr]::Zero -or $open -eq [IntPtr]::Zero) { throw "dialog controls not found edit=$edit open=$open" }
[FeatNative]::SendMessage($edit, 0x000C, [IntPtr]::Zero, (Resolve-Path $File).Path) | Out-Null
Start-Sleep -Milliseconds 220
[FeatNative]::PostMessage($open, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
Start-Sleep -Milliseconds $ShotAfterMs
$main = MainHwnd
$r = New-Object FeatNative+RECT
[FeatNative]::GetWindowRect($main, [ref]$r) | Out-Null
$w = $r.R - $r.L; $h = $r.B - $r.T
$bmp = New-Object System.Drawing.Bitmap $w, $h
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($r.L, $r.T, 0, 0, (New-Object System.Drawing.Size $w, $h))
$g.Dispose()
$shotDir = Split-Path -Parent $Shot
if ($shotDir) { New-Item -ItemType Directory -Force -Path $shotDir | Out-Null }
$bmp.Save($Shot)
Write-Output ("main rect=($($r.L),$($r.T)) $w x $h")
$static = [FeatNative]::FindChild($main, 0)
Write-Output '--- VLC children under main (recursive) ---'
Write-Output ([FeatNative]::Tree($main))
Write-Output ("--- windows ---")
Write-Output (Get-Process -Id $pidValue | Select-Object Id,Responding,MainWindowTitle | Out-String)
