$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System; using System.Text; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class HookTest {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int ht, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left,Top,Right,Bottom; }
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X,Y; }
  public static IntPtr FindMain(uint targetPid) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h,l)=>{
      uint p; GetWindowThreadProcessId(h,out p);
      if(p==targetPid && IsWindowVisible(h)) {
        bool hasChild=false;
        EnumChildWindows(h,(c,x)=>{ var b=new StringBuilder(64); GetClassName(c,b,64); if(b.ToString()=="Static"){hasChild=true;return false;} return true; },IntPtr.Zero);
        if(hasChild){found=h;return false;}
      }
      return true;
    }, IntPtr.Zero);
    return found;
  }
  public static int VisibleCount(uint targetPid) { int count=0; EnumWindows((h,l)=>{ uint p; GetWindowThreadProcessId(h,out p); if(p==targetPid && IsWindowVisible(h)) count++; return true; }, IntPtr.Zero); return count; }
  public static IntPtr LP(int x, int y) { long v = ((long)(ushort)(short)y << 16) | (uint)(ushort)(short)x; return new IntPtr(v); }
  public static RECT Rect(IntPtr h) { RECT r; GetWindowRect(h,out r); return r; }
  public static string RectText(IntPtr h) { RECT r=Rect(h); return string.Format("({0},{1})-({2},{3}) {4}x{5} aspect={6:F5}",r.Left,r.Top,r.Right,r.Bottom,r.Right-r.Left,r.Bottom-r.Top,(r.Right-r.Left)/(double)(r.Bottom-r.Top)); }
}
'@
[HookTest]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
$p = Get-Process Usb3VideoPlayer -ErrorAction Stop | Select-Object -First 1
$pidValue = $p.Id
$main = [HookTest]::FindMain([uint32]$pidValue)
if ($main -eq [IntPtr]::Zero) { throw 'main window not found' }
$log = 'artifacts\input-debug3\input.log'
function GetR { $r = New-Object HookTest+RECT; [HookTest]::GetWindowRect($main, [ref]$r) | Out-Null; return $r }
function PostMove([int]$targetScreenX, [int]$targetScreenY, [int]$wParam = 0) {
    $r = GetR
    $cx = $targetScreenX - $r.Left; $cy = $targetScreenY - $r.Top
    [HookTest]::PostMessage($main, 0x0200, [IntPtr]$wParam, [HookTest]::LP($cx, $cy)) | Out-Null
    Start-Sleep -Milliseconds 90
}
function LogRecent([int]$n = 6) { if (Test-Path $log) { return (Get-Content $log -Encoding UTF8 -Tail $n) -join ' || ' } return '' }

# Position the player away from the real cursor (user desktop may be active).
$cur = New-Object HookTest+POINT; [HookTest]::GetCursorPos([ref]$cur) | Out-Null
$posX = if ($cur.X -gt 1920) { 120 } else { 2000 }
$posY = 180
[HookTest]::SetWindowPos($main, [IntPtr](-1), $posX, $posY, 1120, 630, 0x0040) | Out-Null
Start-Sleep -Milliseconds 800
$r0 = GetR
Write-Output ("START rect=" + [HookTest]::RectText($main) + " cursor=(" + $cur.X + "," + $cur.Y + ")")
Add-Type -AssemblyName System.Drawing

# 1) hover right edge through top-level WM_MOUSEMOVE -> WPF PreviewMouseMove -> handle overlay
[HookTest]::PostMessage($main, 0x0200, [IntPtr]0, [HookTest]::LP(500, 300)) | Out-Null
Start-Sleep -Milliseconds 200
PostMove ($r0.Right - 4) ([int](($r0.Top + $r0.Bottom) / 2))
Start-Sleep -Milliseconds 400
Write-Output ("HOVER_RIGHT_LOG " + (LogRecent 3))
$bmp = New-Object System.Drawing.Bitmap 1120, 630
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($r0.Left, $r0.Top, 0, 0, (New-Object System.Drawing.Size 1120, 630), [System.Drawing.CopyPixelOperation]::SourceCopy)
$g.Dispose()
$bmp.Save('artifacts\input-debug3\hover_right.png', [System.Drawing.Imaging.ImageFormat]::Png)
$edgePx = $bmp.GetPixel(1117, 315); $nearPx = $bmp.GetPixel(1112, 315); $midPx = $bmp.GetPixel(900, 200); $topPx = $bmp.GetPixel(500, 0)
Write-Output ("HOVER_RIGHT_PIXELS edge=$($edgePx.R),$($edgePx.G),$($edgePx.B) near=$($nearPx.R),$($nearPx.G),$($nearPx.B) mid=$($midPx.R),$($midPx.G),$($midPx.B) top=$($topPx.R),$($topPx.G),$($topPx.B)")
$bmp.Dispose()

# 2) hover top-left corner
PostMove ($r0.Left + 4) ($r0.Top + 4)
Start-Sleep -Milliseconds 350
Write-Output ("HOVER_TOPLEFT_LOG " + (LogRecent 2))

# 3) Move by left-dragging an interior point with deterministic top-level messages
PostMove ([int](($r0.Left + $r0.Right) / 2)) ([int](($r0.Top + $r0.Bottom) / 2))
Start-Sleep -Milliseconds 150
$rBefore = GetR
$startX = [int](($rBefore.Left + $rBefore.Right) / 2); $startY = [int](($rBefore.Top + $rBefore.Bottom) / 2)
[HookTest]::PostMessage($main, 0x0201, [IntPtr]1, [HookTest]::LP($startX - $rBefore.Left, $startY - $rBefore.Top)) | Out-Null
Start-Sleep -Milliseconds 150
for ($i = 1; $i -le 5; $i++) { PostMove ($startX + [int](120 * $i / 5)) ($startY + [int](80 * $i / 5)) 1 }
[HookTest]::PostMessage($main, 0x0202, [IntPtr]0, [IntPtr]::Zero) | Out-Null
Start-Sleep -Milliseconds 400
$rAfterMove = GetR
Write-Output ("MOVE result=" + [HookTest]::RectText($main) + " delta=" + ($rAfterMove.Left - $rBefore.Left) + "," + ($rAfterMove.Top - $rBefore.Top) + " sizeSame=" + (($rAfterMove.Right - $rAfterMove.Left) -eq ($rBefore.Right - $rBefore.Left) -and ($rAfterMove.Bottom - $rAfterMove.Top) -eq ($rBefore.Bottom - $rBefore.Top)))

# 4) Resize from right edge (-160 px horizontal drag)
$r1 = GetR
$sx = $r1.Right - 4; $sy = [int](($r1.Top + $r1.Bottom) / 2)
PostMove $sx $sy
Start-Sleep -Milliseconds 150
[HookTest]::PostMessage($main, 0x0201, [IntPtr]1, [HookTest]::LP($sx - $r1.Left, $sy - $r1.Top)) | Out-Null
Start-Sleep -Milliseconds 150
for ($i = 1; $i -le 5; $i++) { PostMove ($sx - [int](160 * $i / 5)) $sy 1 }
[HookTest]::PostMessage($main, 0x0202, [IntPtr]0, [IntPtr]::Zero) | Out-Null
Start-Sleep -Milliseconds 400
$r2 = GetR
$w0 = $r1.Right - $r1.Left; $h0 = $r1.Bottom - $r1.Top; $w1 = $r2.Right - $r2.Left; $h1 = $r2.Bottom - $r2.Top
Write-Output ("RESIZE_RIGHT result=" + [HookTest]::RectText($main) + " widthDelta=" + ($w1 - $w0) + " leftTopSame=" + ($r2.Left -eq $r1.Left -and $r2.Top -eq $r1.Top) + " aspectOK=" + ([math]::Abs($w1 / [double]$h1 - $w0 / [double]$h0) -lt 0.002))

# 5) Resize from top-left corner (-100,-50)
$r3 = GetR
$cx0 = $r3.Left + 4; $cy0 = $r3.Top + 4
PostMove $cx0 $cy0
Start-Sleep -Milliseconds 150
[HookTest]::PostMessage($main, 0x0201, [IntPtr]1, [HookTest]::LP(4, 4)) | Out-Null
Start-Sleep -Milliseconds 150
for ($i = 1; $i -le 5; $i++) { PostMove ($cx0 - [int](100 * $i / 5)) ($cy0 - [int](50 * $i / 5)) 1 }
[HookTest]::PostMessage($main, 0x0202, [IntPtr]0, [IntPtr]::Zero) | Out-Null
Start-Sleep -Milliseconds 400
$r4 = GetR
$w2 = $r4.Right - $r4.Left; $h2 = $r4.Bottom - $r4.Top
Write-Output ("RESIZE_TOPLEFT result=" + [HookTest]::RectText($main) + " bottomRightSame=" + ($r4.Right -eq $r3.Right -and $r4.Bottom -eq $r3.Bottom) + " aspectOK=" + ([math]::Abs($w2 / [double]$h2 - ($r3.Right - $r3.Left) / [double]($r3.Bottom - $r3.Top)) -lt 0.002))

# 6) hover interior again, verify overlay clears (HoverEdge=0) and screenshot no blue strip
PostMove ([int](($r4.Left + $r4.Right) / 2)) ([int](($r4.Top + $r4.Bottom) / 2))
Start-Sleep -Milliseconds 350
$w3 = $r4.Right - $r4.Left; $h3 = $r4.Bottom - $r4.Top
$bmp2 = New-Object System.Drawing.Bitmap $w3, $h3
$g2 = [System.Drawing.Graphics]::FromImage($bmp2)
$g2.CopyFromScreen($r4.Left, $r4.Top, 0, 0, (New-Object System.Drawing.Size $w3, $h3), [System.Drawing.CopyPixelOperation]::SourceCopy)
$g2.Dispose(); $bmp2.Save('artifacts\input-debug3\hover_interior.png', [System.Drawing.Imaging.ImageFormat]::Png); $bmp2.Dispose()
Write-Output ("HOVER_INTERIOR_LOG " + (LogRecent 2))

# 7) right click via top-level messages opens the WPF context menu
PostMove ([int](($r4.Left + $r4.Right) / 2)) ([int](($r4.Top + $r4.Bottom) / 2))
[HookTest]::PostMessage($main, 0x0204, [IntPtr]2, [HookTest]::LP(300, 300)) | Out-Null
Start-Sleep -Milliseconds 80
[HookTest]::PostMessage($main, 0x0205, [IntPtr]0, [HookTest]::LP(300, 300)) | Out-Null
Start-Sleep -Milliseconds 650
Write-Output ("RIGHT_CLICK visibleWindows=" + [HookTest]::VisibleCount([uint32]$pidValue))
Write-Output '--- input log markers ---'
Select-String -Path $log -Pattern 'BeginWindowDrag|EndWindowDrag|HoverEdge|msg=0x0204|msg=0x0205|msg=0x007B' | ForEach-Object { $_.Line } | Select-Object -Last 18
