$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class FinalReal {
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
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L,T,R,B; }
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X,Y; }
  public static IntPtr FindMain(uint pid){IntPtr found=IntPtr.Zero;EnumWindows((h,l)=>{uint p;GetWindowThreadProcessId(h,out p);if(p==pid&&IsWindowVisible(h)){bool has=false;EnumChildWindows(h,(c,x)=>{var b=new StringBuilder(64);GetClassName(c,b,64);if(b.ToString()=="Static"){has=true;return false;}return true;},IntPtr.Zero);if(has){found=h;return false;}}return true;},IntPtr.Zero);return found;}
  public static int VisibleCount(uint pid){int c=0;EnumWindows((h,l)=>{uint p;GetWindowThreadProcessId(h,out p);if(p==pid&&IsWindowVisible(h))c++;return true;},IntPtr.Zero);return c;}
  public static RECT Rect(IntPtr h){RECT r;GetWindowRect(h,out r);return r;}
  public static string Txt(IntPtr h){RECT r=Rect(h);return string.Format("({0},{1})-({2},{3}) {4}x{5} aspect={6:F5}",r.L,r.T,r.R,r.B,r.R-r.L,r.B-r.T,(r.R-r.L)/(double)(r.B-r.T));}
  public static string Cur(){POINT p;GetCursorPos(out p);return p.X+","+p.Y;}
}
'@
[FinalReal]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
$p = Get-Process Usb3VideoPlayer -ErrorAction Stop | Select-Object -First 1
$pidValue = $p.Id
$main = [FinalReal]::FindMain([uint32]$pidValue)
if ($main -eq [IntPtr]::Zero) { throw 'main window not found' }
$log = 'artifacts\final-input\input.log'
$dir = 'artifacts\final-input'
Add-Type -AssemblyName System.Drawing
function MoveTo([int]$x, [int]$y) { [FinalReal]::SetCursorPos($x, $y) | Out-Null; Start-Sleep -Milliseconds 130 }
function LDown { [FinalReal]::mouse_event(0x0002,0,0,0,[UIntPtr]::Zero); Start-Sleep -Milliseconds 110 }
function LUp { [FinalReal]::mouse_event(0x0004,0,0,0,[UIntPtr]::Zero); Start-Sleep -Milliseconds 120 }
function RClick([int]$x,[int]$y) { MoveTo $x $y; [FinalReal]::mouse_event(0x0008,0,0,0,[UIntPtr]::Zero); Start-Sleep -Milliseconds 70; [FinalReal]::mouse_event(0x0010,0,0,0,[UIntPtr]::Zero); Start-Sleep -Milliseconds 550 }
function Esc { [FinalReal]::keybd_event(0x1B,0,0,[UIntPtr]::Zero); Start-Sleep -Milliseconds 60; [FinalReal]::keybd_event(0x1B,0,2,[UIntPtr]::Zero); Start-Sleep -Milliseconds 450 }
function LogCount([string]$pat) { if(Test-Path $log){ return @(Select-String -Path $log -Pattern $pat).Count } return 0 }
function Shot([string]$name) {
  $r = [FinalReal]::Rect($main); $w = $r.R - $r.L; $h = $r.B - $r.T
  $bmp = New-Object System.Drawing.Bitmap $w, $h
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($r.L, $r.T, 0, 0, (New-Object System.Drawing.Size $w, $h), [System.Drawing.CopyPixelOperation]::SourceCopy)
  $g.Dispose(); $path = Join-Path $dir $name; $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png); return $path
}

# Move player topmost to a region away from the current real cursor.
$cur = New-Object FinalReal+POINT; [FinalReal]::GetCursorPos([ref]$cur) | Out-Null
$px = if ($cur.X -gt 1900) { 100 } else { 2100 }; $py = 160
[FinalReal]::SetWindowPos($main, [IntPtr](-1), $px, $py, 1120, 630, 0x0040) | Out-Null
Start-Sleep -Milliseconds 800
$r = [FinalReal]::Rect($main)
Write-Output ("START " + [FinalReal]::Txt($main))
$cx = [int](($r.L + $r.R) / 2); $cy = [int](($r.T + $r.B) / 2)

# 1) real right click -> menu
RClick $cx $cy
$afterRight = [FinalReal]::VisibleCount([uint32]$pidValue)
Esc
$afterEsc = [FinalReal]::VisibleCount([uint32]$pidValue)
Write-Output ("RIGHT_CLICK menuOpen=" + ($afterRight -gt 1) + " closedAfterEsc=" + ($afterEsc -eq 1))

# 2) real hover right edge -> highlight overlay + cursor
$r = [FinalReal]::Rect($main)
$h2Before = LogCount 'HoverEdge=2'
MoveTo ($r.R - 4) ([int](($r.T + $r.B) / 2))
Start-Sleep -Milliseconds 550
$path = Shot 'hover_right.png'
$bmp = [System.Drawing.Bitmap]::FromFile($path)
$w = $bmp.Width; $h = $bmp.Height
$edgePx = $bmp.GetPixel($w - 3, [int]($h / 2)); $midPx = $bmp.GetPixel([int]($w * 0.8), [int]($h * 0.3)); $bmp.Dispose()
Write-Output ("HOVER_RIGHT hover2delta=" + ((LogCount 'HoverEdge=2') - $h2Before) + " edgeRGB=$($edgePx.R),$($edgePx.G),$($edgePx.B) midRGB=$($midPx.R),$($midPx.G),$($midPx.B)")

# 3) move cursor to interior -> highlight cleared (pixel sample should not be blue tinted)
MoveTo $cx $cy
Start-Sleep -Milliseconds 550
$path2 = Shot 'interior.png'
$bmp2 = [System.Drawing.Bitmap]::FromFile($path2)
$edge2 = $bmp2.GetPixel($bmp2.Width - 3, [int]($bmp2.Height / 2)); $bmp2.Dispose()
Write-Output ("HOVER_INTERIOR edgeRGB=$($edge2.R),$($edge2.G),$($edge2.B) hover0count=" + (LogCount 'HoverEdge=0'))

# 4) real left drag anywhere in picture -> move window
$r = [FinalReal]::Rect($main)
$cx = [int](($r.L + $r.R) / 2); $cy = [int](($r.T + $r.B) / 2)
MoveTo $cx $cy
LDown
for ($i = 1; $i -le 8; $i++) { MoveTo ([int]($cx + 100 * $i / 8)) ([int]($cy + 60 * $i / 8)); Start-Sleep -Milliseconds 30 }
LUp
Start-Sleep -Milliseconds 500
$rAfterMove = [FinalReal]::Rect($main)
Write-Output ("MOVE delta=" + ($rAfterMove.L - $r.L) + "," + ($rAfterMove.T - $r.T) + " sizeSame=" + (($rAfterMove.R - $rAfterMove.L) -eq ($r.R - $r.L) -and ($rAfterMove.B - $rAfterMove.T) -eq ($r.B - $r.T)) + " rect=" + [FinalReal]::Txt($main))

# 5) real left drag on right edge -> proportional resize
$r1 = [FinalReal]::Rect($main)
$sx = $r1.R - 4; $sy = [int](($r1.T + $r1.B) / 2)
MoveTo $sx $sy
Start-Sleep -Milliseconds 350
LDown
for ($i = 1; $i -le 8; $i++) { MoveTo ([int]($sx - 120 * $i / 8)) $sy; Start-Sleep -Milliseconds 30 }
LUp
Start-Sleep -Milliseconds 600
$r2 = [FinalReal]::Rect($main)
$w0 = $r1.R - $r1.L; $h0 = $r1.B - $r1.T; $w1 = $r2.R - $r2.L; $h1 = $r2.B - $r2.T
Write-Output ("RESIZE_RIGHT widthDelta=" + ($w1 - $w0) + " aspectBefore=" + [math]::Round($w0 / [double]$h0, 5) + " aspectAfter=" + [math]::Round($w1 / [double]$h1, 5) + " leftTopSame=" + ($r2.L -eq $r1.L -and $r2.T -eq $r1.T) + " rect=" + [FinalReal]::Txt($main))

Write-Output '--- input log markers ---'
if (Test-Path $log) { Select-String -Path $log -Pattern 'BeginWindowDrag|EndWindowDrag|HoverEdge|msg=0x0204|msg=0x0205|msg=0x007B' | ForEach-Object { $_.Line } | Select-Object -Last 16 }
