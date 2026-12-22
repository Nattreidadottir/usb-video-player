param([int]$ProcessId = 0)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @'
using System; using System.Text; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class WinLister {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  public static List<IntPtr> Windows(uint target) {
    var list = new List<IntPtr>();
    EnumWindows((h,l)=>{ uint pid; GetWindowThreadProcessId(h,out pid); if(pid==target) list.Add(h); return true; }, IntPtr.Zero);
    return list;
  }
  public static string Info(IntPtr h) {
    var t=new StringBuilder(256); GetWindowText(h,t,256); var c=new StringBuilder(256); GetClassName(h,c,256);
    return string.Format("0x{0:X} visible={1} class={2} title={3}", h.ToInt64(), IsWindowVisible(h), c, t);
  }
}
'@
if ($ProcessId -eq 0) { $ProcessId = (Get-Process Usb3VideoPlayer -ErrorAction Stop | Select-Object -First 1).Id }
$windows = [WinLister]::Windows([uint32]$ProcessId)
Write-Output "=== top-level windows for pid $ProcessId ==="
foreach ($h in $windows) { Write-Output ([WinLister]::Info($h)) }
$walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
foreach ($h in $windows) {
  if (-not [WinLister]::Info($h).Contains('visible=True')) { continue }
  try {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
    if ($null -eq $root) { continue }
    Write-Output ("--- UIA tree for " + [WinLister]::Info($h) + " ---")
    $all = $root.FindAll([System.Windows.Automation.TreeScope]::Subtree, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($el in $all) {
      try {
        $ct = $el.Current.ControlType.ProgrammaticName
        if ($ct -match 'MenuItem|Window|Edit|ComboBox|CheckBox|Button|Slider|Text') {
          $patterns = ($el.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName -replace 'PatternIdentifiers.Pattern','' }) -join ','
          Write-Output ("{0} | {1} | name={2} | auto={3} | enabled={4} | offscreen={5} | patterns={6}" -f $ct, $el.Current.AutomationId, $el.Current.Name, $el.Current.AutomationId, $el.Current.IsEnabled, $el.Current.IsOffscreen, $patterns)
        }
      } catch {}
    }
  } catch { Write-Output ("UIA error for " + $h + ": " + $_.Exception.Message) }
}
