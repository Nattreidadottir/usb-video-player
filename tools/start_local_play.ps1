param([Parameter(Mandatory=$true)][string]$File, [Parameter(Mandatory=$true)][string]$LogPath)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices; using System.Text;
public static class QuickLocalPlay {
  public delegate bool E(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(E c, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr p,E c,IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out uint p);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h,StringBuilder b,int n);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassNameW(IntPtr h,StringBuilder b,int n);
  [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr h);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h,uint m,IntPtr w,string l);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h,uint m,IntPtr w,IntPtr l);
  public static IntPtr Find(uint id,string part){IntPtr f=IntPtr.Zero;EnumWindows((h,l)=>{uint p;GetWindowThreadProcessId(h,out p);if(p==id&&IsWindowVisible(h)){var b=new StringBuilder(256);GetWindowTextW(h,b,256);if(b.ToString().Contains(part)){f=h;return false;}}return true;},IntPtr.Zero);return f;}
  public static IntPtr FindMain(uint id){IntPtr f=IntPtr.Zero;EnumWindows((h,l)=>{uint p;GetWindowThreadProcessId(h,out p);if(p==id&&IsWindowVisible(h)){bool has=false;EnumChildWindows(h,(c,x)=>{var b=new StringBuilder(32);GetClassNameW(c,b,32);if(b.ToString()=="Static"){has=true;return false;}return true;},IntPtr.Zero);if(has){f=h;return false;}}return true;},IntPtr.Zero);return f;}
  public static IntPtr Child(IntPtr parent,int id){IntPtr f=IntPtr.Zero;EnumChildWindows(parent,(h,l)=>{if(GetDlgCtrlID(h)==id){f=h;return false;}return true;},IntPtr.Zero);return f;}
}
'@
$p = Get-Process | Where-Object { $_.MainWindowTitle -like '*USB3 Video 播放器*' -and $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $p) { throw 'player window not found' }
$main = [QuickLocalPlay]::FindMain([uint32]$p.Id)
if ($main -eq [IntPtr]::Zero) { throw 'main window not found' }
[QuickLocalPlay]::PostMessage($main, 0x0205, [IntPtr]::Zero, [IntPtr]((300 -shl 16) -bor 500)) | Out-Null
Start-Sleep -Milliseconds 550
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File 'tools\uia_run.ps1' -ProcessId $p.Id -Steps 'invoke:播放本地文件…' | Select-Object -First 1
Start-Sleep -Milliseconds 750
$dlg = [QuickLocalPlay]::Find([uint32]$p.Id, '选择本地视频文件')
if ($dlg -eq [IntPtr]::Zero) { throw 'open-file dialog not found' }
$edit = [QuickLocalPlay]::Child($dlg, 1148); $open = [QuickLocalPlay]::Child($dlg, 1)
if ($edit -eq [IntPtr]::Zero -or $open -eq [IntPtr]::Zero) { throw 'dialog controls missing' }
[QuickLocalPlay]::SendMessage($edit, 0x000C, [IntPtr]::Zero, (Resolve-Path $File).Path) | Out-Null
Start-Sleep -Milliseconds 220
$sw = [System.Diagnostics.Stopwatch]::StartNew()
[QuickLocalPlay]::PostMessage($open, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
$opened = $false
for ($i = 0; $i -lt 200; $i++) {
    Start-Sleep -Milliseconds 60
    if (Test-Path $LogPath) {
        $tail = Get-Content $LogPath -Encoding UTF8 -Tail 6 -ErrorAction SilentlyContinue
        if ($tail -match '本地文件已打开|本地文件播放失败|无法启动播放引擎') { $opened = $true; break }
    }
}
Write-Output ("localOpenSeen=$opened elapsedMs=" + $sw.ElapsedMilliseconds)
Get-Content $LogPath -Encoding UTF8 -Tail 3 | ForEach-Object { if ($_.Length -gt 230) { $_.Substring(0, 230) + '...' } else { $_ } }
