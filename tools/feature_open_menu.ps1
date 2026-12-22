param([string[]]$Steps = @())
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices; using System.Text;
public static class TopMenuHelper {
  public delegate bool E(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(E c, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr p, E c, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder b, int n);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  public static IntPtr FindMain(uint id) { IntPtr f=IntPtr.Zero; EnumWindows((h,l)=>{ uint p; GetWindowThreadProcessId(h,out p); if(p==id && IsWindowVisible(h)){ bool has=false; EnumChildWindows(h,(c,x)=>{ var b=new StringBuilder(32); GetClassName(c,b,32); if(b.ToString()=="Static"){has=true; return false;} return true; },IntPtr.Zero); if(has) f=h; } return true; },IntPtr.Zero); return f; }
}
'@
$p = Get-Process Usb3VideoPlayer -ErrorAction Stop | Select-Object -First 1
$main = [TopMenuHelper]::FindMain([uint32]$p.Id)
if ($main -eq [IntPtr]::Zero) { throw 'main window not found' }
[TopMenuHelper]::PostMessage($main, 0x0205, [IntPtr]::Zero, [IntPtr]((300 -shl 16) -bor 500)) | Out-Null
Start-Sleep -Milliseconds 600
if ($Steps.Count -gt 0) {
    $argsList = @('-NoProfile','-ExecutionPolicy','Bypass','-File','tools\uia_run.ps1','-ProcessId',[string]$p.Id,'-Steps')
    $argsList += ($Steps -join '|')
    & powershell.exe @argsList
}
