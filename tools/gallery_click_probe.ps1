# Real-mouse click test for the standby gallery "添加待机画面" tile.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices; using System.Text;
public static class GalleryClickNative {
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, int d, UIntPtr e);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  public delegate bool E(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(E c, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder b, int n);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder b, int n);
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
  public static string Cursor() { POINT p; GetCursorPos(out p); return p.X + "," + p.Y; }
  public static IntPtr FindFileDialog(uint pid) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h, l) => {
      uint p; GetWindowThreadProcessId(h, out p);
      if (p == pid && IsWindowVisible(h)) {
        var c = new StringBuilder(80); GetClassNameW(h, c, 80);
        if (c.ToString() == "#32770") {
          var t = new StringBuilder(200); GetWindowTextW(h, t, 200);
          if (t.ToString().Contains("添加待机画面")) { found = h; return false; }
        }
      }
      return true;
    }, IntPtr.Zero);
    return found;
  }
}
'@
[GalleryClickNative]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
$p = Get-Process | Where-Object { $_.MainWindowTitle -like '*USB3 Video 播放器*' -and $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $p) { throw 'player window not found' }
$pidValue = $p.Id
$root = [System.Windows.Automation.AutomationElement]::RootElement
$condPid = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $pidValue)
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condPid)
$button = $null
foreach ($el in $all) {
    try {
        if ($el.Current.Name -eq '添加待机画面' -and $el.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button) { $button = $el; break }
    } catch { }
}
if ($null -eq $button) { throw 'add-tile button not found via UIA' }
$rect = $button.Current.BoundingRectangle
$cx = [int]($rect.Left + $rect.Width / 2); $cy = [int]($rect.Top + $rect.Height / 2)
Write-Output ("button rect=({0},{1})-({2},{3}) center=({4},{5}) enabled={6} offscreen={7}" -f [int]$rect.Left,[int]$rect.Top,[int]$rect.Right,[int]$rect.Bottom,$cx,$cy,$button.Current.IsEnabled,$button.Current.IsOffscreen)
[GalleryClickNative]::SetCursorPos($cx, $cy) | Out-Null
Start-Sleep -Milliseconds 180
Write-Output ("cursor=" + [GalleryClickNative]::Cursor())
[GalleryClickNative]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 55
[GalleryClickNative]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 900
$dialogHwnd = [IntPtr]::Zero
for ($attempt = 0; $attempt -lt 120 -and $dialogHwnd -eq [IntPtr]::Zero; $attempt++) {
    $dialogHwnd = [GalleryClickNative]::FindFileDialog([uint32]$pidValue)
    if ($dialogHwnd -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 100 }
}
if ($dialogHwnd -eq [IntPtr]::Zero) {
    Write-Output 'REAL CLICK RESULT: file dialog NOT opened'
    exit 2
}
Write-Output ("REAL CLICK RESULT: file dialog opened: 添加待机画面 hwnd=" + $dialogHwnd + " afterMs=" + ($attempt * 100))
Start-Sleep -Milliseconds 250
[GalleryClickNative]::PostMessage($dialogHwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
Start-Sleep -Milliseconds 400
Write-Output 'dialog closed'
