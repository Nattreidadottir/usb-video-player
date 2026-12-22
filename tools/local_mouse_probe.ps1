# Reusable Win32 probe for diagnosing mouse input during VLC direct playback.
# ASCII-only on purpose (Windows PowerShell 5 script encoding).
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Generic;
public static class LocalMouseProbe {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L,T,R,B; }
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X,Y; }
  [StructLayout(LayoutKind.Sequential)] public struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public POINT pt; }
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc c, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr p, EnumProc c, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder b, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder b, int n);
  [DllImport("user32.dll", EntryPoint="GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, int d, UIntPtr e);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint f);
  [DllImport("user32.dll")] public static extern bool EnableWindow(IntPtr h, bool enable);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern void SwitchToThisWindow(IntPtr h, bool altTab);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CURSORINFO c);
  public static string Cls(IntPtr h) { var b=new StringBuilder(160); GetClassNameW(h,b,160); return b.ToString(); }
  public static string Txt(IntPtr h) { var b=new StringBuilder(200); GetWindowTextW(h,b,200); return b.ToString(); }
  public static IntPtr FindMain(uint id) {
    IntPtr f=IntPtr.Zero; EnumWindows((h,l)=>{ uint p; GetWindowThreadProcessId(h,out p); if(p==id && IsWindowVisible(h)){ bool has=false; EnumChildWindows(h,(c,x)=>{ var b=new StringBuilder(32); GetClassNameW(c,b,32); if(b.ToString()=="Static"){ has=true; return false; } return true; },IntPtr.Zero); if(has){ f=h; return false; } } return true; },IntPtr.Zero); return f;
  }
  public static int VisCount(uint id) { int n=0; EnumWindows((h,l)=>{ uint p; GetWindowThreadProcessId(h,out p); if(p==id && IsWindowVisible(h)) n++; return true; },IntPtr.Zero); return n; }
  public static void Dump(IntPtr h, int d) {
    RECT r; GetWindowRect(h,out r); long st=GetWindowLongPtr(h,-16).ToInt64(); long ex=GetWindowLongPtr(h,-20).ToInt64();
    Console.WriteLine(new string(' ',d*2)+string.Format("{0} cls='{1}' text='{2}' vis={3} en={4} style=0x{5:X8} ex=0x{6:X8} rect=({7},{8})-({9},{10})",h.ToInt64(),Cls(h),Txt(h),IsWindowVisible(h),IsWindowEnabled(h),st,ex,r.L,r.T,r.R,r.B));
    EnumChildWindows(h,(c,l)=>{ Dump(c,d+1); return true; },IntPtr.Zero);
  }
  public static string Tree(uint id) { var m=FindMain(id); Console.WriteLine("main="+m.ToInt64()); Dump(m,0); return ""; }
  public static string Hit(int x,int y) { var p=new POINT{X=x,Y=y}; var h=WindowFromPoint(p); return h.ToInt64()+"|"+Cls(h)+"|root="+GetAncestor(h,2).ToInt64()+"|en="+IsWindowEnabled(h); }
  public static string Cursor() { POINT p; GetCursorPos(out p); return p.X+","+p.Y; }
  public static bool BringToFront(IntPtr h) {
    // HWND_TOPMOST = -1, SWP_NOMOVE=2, SWP_NOSIZE=1, SWP_NOACTIVATE=0x10
    return SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10);
  }
  public static bool Activate(IntPtr h) { return SetForegroundWindow(h); }
  public static bool ForceForeground(IntPtr h) {
    // AllowSetForegroundWindow-like ALT tap bypasses the foreground lock for an automation test.
    keybd_event(0x12,0,0,UIntPtr.Zero); keybd_event(0x12,0,2,UIntPtr.Zero);
    SwitchToThisWindow(h,true);
    bool ok=SetForegroundWindow(h); System.Threading.Thread.Sleep(120);
    return ok && GetForegroundWindow()==h;
  }
  public static void Escape() { keybd_event(0x1B,0,0,UIntPtr.Zero); keybd_event(0x1B,0,2,UIntPtr.Zero); System.Threading.Thread.Sleep(150); }
  public static string Foreground() {
    var h=GetForegroundWindow(); uint p=0; GetWindowThreadProcessId(h,out p); return h.ToInt64()+"|"+Cls(h)+"|pid="+p;
  }
  public static bool CursorShown() { var c=new CURSORINFO(); c.cbSize=Marshal.SizeOf(typeof(CURSORINFO)); GetCursorInfo(ref c); return (c.flags&1)!=0; }
  public static bool Position(int x,int y) { for(int i=0;i<4;i++){ SetCursorPos(x,y); System.Threading.Thread.Sleep(40); } return Cursor()==(x+","+y); }
  public static string DisableVlc(uint id) {
    var m=FindMain(id); var log=new StringBuilder();
    EnumChildWindows(m,(c,l)=>{ var n=Cls(c); if(n.StartsWith("VLC video",StringComparison.OrdinalIgnoreCase)){ bool prev=EnableWindow(c,false); log.AppendLine(c.ToInt64()+" "+n+" previouslyEnabled="+prev+" nowEnabled="+IsWindowEnabled(c)); } return true; },IntPtr.Zero);
    return log.ToString();
  }
  public static string RestoreVlc(uint id) {
    var m=FindMain(id); var log=new StringBuilder();
    EnumChildWindows(m,(c,l)=>{ var n=Cls(c); if(n.StartsWith("VLC video",StringComparison.OrdinalIgnoreCase)){ bool prev=EnableWindow(c,true); log.AppendLine(c.ToInt64()+" "+n+" previouslyEnabled="+prev+" nowEnabled="+IsWindowEnabled(c)); } return true; },IntPtr.Zero);
    return log.ToString();
  }
  public static string RightClick(int x,int y,int settleMs) {
    bool positioned=Position(x,y); string before=Cursor();
    mouse_event(0x0008,0,0,0,UIntPtr.Zero); System.Threading.Thread.Sleep(45); mouse_event(0x0010,0,0,0,UIntPtr.Zero);
    System.Threading.Thread.Sleep(settleMs); return "positioned="+positioned+" before="+before+" after="+Cursor()+" hit="+Hit(x,y);
  }
  public static string LeftClick(int x,int y,int settleMs) {
    bool positioned=Position(x,y); string before=Cursor();
    mouse_event(0x0002,0,0,0,UIntPtr.Zero); System.Threading.Thread.Sleep(45); mouse_event(0x0004,0,0,0,UIntPtr.Zero);
    System.Threading.Thread.Sleep(settleMs); return "positioned="+positioned+" before="+before+" after="+Cursor();
  }
  public static string Drag(int x1,int y1,int x2,int y2,int steps,int stepMs,int settleMs) {
    bool positioned=Position(x1,y1); string before=Cursor();
    mouse_event(0x0002,0,0,0,UIntPtr.Zero); System.Threading.Thread.Sleep(80);
    for(int i=1;i<=steps;i++){ int x=x1+(x2-x1)*i/steps; int y=y1+(y2-y1)*i/steps; SetCursorPos(x,y); System.Threading.Thread.Sleep(stepMs); }
    mouse_event(0x0004,0,0,0,UIntPtr.Zero); System.Threading.Thread.Sleep(settleMs);
    return "positioned="+positioned+" before="+before+" after="+Cursor();
  }
  public static string Rect(IntPtr h) { RECT r; GetWindowRect(h,out r); return string.Format("({0},{1})-({2},{3}) {4}x{5} aspect={6:F4}",r.L,r.T,r.R,r.B,r.R-r.L,r.B-r.T,(r.R-r.L)/(double)(r.B-r.T)); }
}
'@
