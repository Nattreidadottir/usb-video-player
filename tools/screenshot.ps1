param(
    [string]$Out = "artifacts\testdata\screen.png",
    [int]$PreviewWidth = 1600,
    [switch]$CropForeground
)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class ScreenDpiUtil {
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
  [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
}
public static class ScreenRectUtil {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
}
'@
[ScreenDpiUtil]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
Add-Type -AssemblyName System.Drawing
$screenW = [ScreenDpiUtil]::GetSystemMetrics(0)
$screenH = [ScreenDpiUtil]::GetSystemMetrics(1)
$x = 0; $y = 0; $w = $screenW; $h = $screenH
if ($CropForeground) {
    $hwnd = [ScreenDpiUtil]::GetForegroundWindow()
    $rect = New-Object ScreenRectUtil+RECT
    if ([ScreenRectUtil]::GetWindowRect($hwnd, [ref]$rect)) {
        $x = [Math]::Max(0, $rect.Left); $y = [Math]::Max(0, $rect.Top)
        $w = [Math]::Min($screenW - $x, $rect.Right - $rect.Left); $h = [Math]::Min($screenH - $y, $rect.Bottom - $rect.Top)
    }
}
$full = New-Object System.Drawing.Bitmap $w, $h
$g = [System.Drawing.Graphics]::FromImage($full)
$g.CopyFromScreen($x, $y, 0, 0, (New-Object System.Drawing.Size $w, $h), [System.Drawing.CopyPixelOperation]::SourceCopy)
$g.Dispose()
$dir = Split-Path -Parent $Out
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
$full.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
if ($PreviewWidth -gt 0 -and $PreviewWidth -lt $w) {
    $preview = New-Object System.Drawing.Bitmap $PreviewWidth, ([int]($PreviewWidth * $h / $w))
    $g2 = [System.Drawing.Graphics]::FromImage($preview)
    $g2.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g2.DrawImage($full, 0, 0, $preview.Width, $preview.Height)
    $g2.Dispose()
    $previewPath = [System.IO.Path]::ChangeExtension($Out, '.preview.png')
    $preview.Save($previewPath, [System.Drawing.Imaging.ImageFormat]::Png)
    $preview.Dispose()
    Write-Output $previewPath
}
$full.Dispose()
Write-Output $Out
Write-Output "screen=${screenW}x${screenH} capture=$x,$y ${w}x${h}"
