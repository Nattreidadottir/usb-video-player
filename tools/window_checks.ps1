$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class WinChecks {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern IntPtr GetWindowLongPtr(IntPtr h, int idx);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
  [DllImport("user32.dll", SetLastError=true)] public static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
  [DllImport("kernel32.dll", SetLastError=true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
  [DllImport("kernel32.dll", SetLastError=true)] static extern IntPtr VirtualAllocEx(IntPtr proc, IntPtr addr, UIntPtr size, uint type, uint protect);
  [DllImport("kernel32.dll", SetLastError=true)] static extern bool WriteProcessMemory(IntPtr proc, IntPtr addr, byte[] data, UIntPtr size, out UIntPtr written);
  [DllImport("kernel32.dll", SetLastError=true)] static extern bool ReadProcessMemory(IntPtr proc, IntPtr addr, byte[] data, UIntPtr size, out UIntPtr read);
  [DllImport("kernel32.dll", SetLastError=true)] static extern bool VirtualFreeEx(IntPtr proc, IntPtr addr, UIntPtr size, uint type);
  [DllImport("kernel32.dll", SetLastError=true)] static extern bool CloseHandle(IntPtr h);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  public static IntPtr FindMain(uint pid) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h,l)=>{
      uint p; GetWindowThreadProcessId(h,out p);
      if(p==pid && IsWindowVisible(h)) {
        IntPtr child = IntPtr.Zero;
        EnumChildWindows(h,(c,x)=>{ var sb=new StringBuilder(64); GetClassName(c,sb,64); if(sb.ToString()=="Static"){child=c;return false;} return true; },IntPtr.Zero);
        if(child!=IntPtr.Zero){ found=h; return false; }
      }
      return true;
    }, IntPtr.Zero);
    return found;
  }
  public static bool SendWmSizing(IntPtr hwnd, uint pid, int edge, int l, int t, int r, int b, out string text)
  {
    text = "";
    IntPtr proc = OpenProcess(0x0008 | 0x0010 | 0x0020 | 0x0400, false, pid);
    if (proc == IntPtr.Zero) { text = "OpenProcess failed " + Marshal.GetLastWin32Error(); return false; }
    IntPtr remote = VirtualAllocEx(proc, IntPtr.Zero, (UIntPtr)16, 0x3000, 0x04);
    try {
      if (remote == IntPtr.Zero) { text = "VirtualAllocEx failed " + Marshal.GetLastWin32Error(); return false; }
      byte[] bytes = new byte[16];
      BitConverter.GetBytes(l).CopyTo(bytes,0); BitConverter.GetBytes(t).CopyTo(bytes,4);
      BitConverter.GetBytes(r).CopyTo(bytes,8); BitConverter.GetBytes(b).CopyTo(bytes,12);
      UIntPtr written;
      if (!WriteProcessMemory(proc, remote, bytes, (UIntPtr)16, out written)) { text = "WriteProcessMemory failed " + Marshal.GetLastWin32Error(); return false; }
      IntPtr res;
      res = IntPtr.Zero;
      IntPtr sendRet = SendMessageTimeout(hwnd, 0x0214, (IntPtr)edge, remote, 0x0002, 3000, out res);
      int sendErr = Marshal.GetLastWin32Error();
      byte[] outp = new byte[16]; UIntPtr read;
      ReadProcessMemory(proc, remote, outp, (UIntPtr)16, out read);
      int ol=BitConverter.ToInt32(outp,0), ot=BitConverter.ToInt32(outp,4), or=BitConverter.ToInt32(outp,8), ob=BitConverter.ToInt32(outp,12);
      int w=or-ol, h=ob-ot;
      text = string.Format("edge={0} sent={1} win32err={2} result=0x{3:X} out=({4},{5},{6},{7}) size={8}x{9} aspect={10:F5}", edge, sendRet, sendErr, res.ToInt64(), ol,ot,or,ob,w,h, w/(double)h);
      return true;
    } finally {
      if (remote != IntPtr.Zero) VirtualFreeEx(proc, remote, UIntPtr.Zero, 0x8000);
      CloseHandle(proc);
    }
  }
}
'@
[WinChecks]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
$p = Get-Process Usb3VideoPlayer -ErrorAction Stop | Select-Object -First 1
$h = [WinChecks]::FindMain([uint32]$p.Id)
if ($h -eq [IntPtr]::Zero) { throw 'main window not found' }
$style = [WinChecks]::GetWindowLongPtr($h, -16).ToInt64()
$exStyle = [WinChecks]::GetWindowLongPtr($h, -20).ToInt64()
$wr = New-Object WinChecks+RECT; $cr = New-Object WinChecks+RECT
[WinChecks]::GetWindowRect($h, [ref]$wr) | Out-Null; [WinChecks]::GetClientRect($h, [ref]$cr) | Out-Null
$ww = $wr.Right - $wr.Left; $wh = $wr.Bottom - $wr.Top; $cw = $cr.Right - $cr.Left; $ch = $cr.Bottom - $cr.Top
Write-Output ("hwnd=0x{0:X} style=0x{1:X8} exstyle=0x{2:X8} dpi={3}" -f $h.ToInt64(), $style, $exStyle, [WinChecks]::GetDpiForWindow($h))
Write-Output ("WS_CAPTION={0} WS_THICKFRAME={1} WS_POPUP={2} WS_MAXIMIZEBOX={3} WS_MINIMIZEBOX={4} WS_EX_TOPMOST={5} WS_EX_LAYERED={6}" -f (($style -band 0x00C00000) -ne 0), (($style -band 0x00040000) -ne 0), (($style -band 0x80000000) -ne 0), (($style -band 0x00010000) -ne 0), (($style -band 0x00020000) -ne 0), (($exStyle -band 0x8) -ne 0), (($exStyle -band 0x80000) -ne 0))
Write-Output ("windowRect=({0},{1})-({2},{3}) {4}x{5} client={6}x{7} clientEqualsWindow={8} aspect={9:F5}" -f $wr.Left,$wr.Top,$wr.Right,$wr.Bottom,$ww,$wh,$cw,$ch,(($cw -eq $ww) -and ($ch -eq $wh)),($cw / $ch))
Write-Output 'For aspect-lock verification see tools\top_hook_test.ps1 (deterministic top-level input path), tools\final_real_input_test.ps1 (real mouse) and tests\CoreTests (all edges).'
