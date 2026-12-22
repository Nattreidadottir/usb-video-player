param(
    [switch]$OpenMenu,
    [string[]]$Steps = @(),
    [switch]$List,
    [switch]$ListInfo,
    [int]$ProcessId = 0
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @'
using System; using System.Collections.Generic; using System.Runtime.InteropServices;
using System.Text;
public static class UiaRunNative {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  public static IntPtr FindChild(IntPtr parent) {
    IntPtr found = IntPtr.Zero;
    EnumChildWindows(parent, (h,l)=>{ var sb=new StringBuilder(64); GetClassName(h,sb,64); if(sb.ToString()=="Static"){ found=h; return false; } return true; }, IntPtr.Zero);
    return found;
  }
  public static List<IntPtr> VisibleWindows(uint target) {
    var list = new List<IntPtr>();
    EnumWindows((h,l)=>{ uint pid; GetWindowThreadProcessId(h,out pid); if(pid==target && IsWindowVisible(h)) list.Add(h); return true; }, IntPtr.Zero);
    return list;
  }
}
'@
if ($ProcessId -eq 0) { $ProcessId = (Get-Process Usb3VideoPlayer -ErrorAction Stop | Select-Object -First 1).Id }
if ($Steps.Count -eq 1 -and $Steps[0].Contains('|')) { $Steps = $Steps[0] -split '\|' }
if ($OpenMenu) {
    $main = [IntPtr]::Zero
    foreach ($h in [UiaRunNative]::VisibleWindows([uint32]$ProcessId)) {
        $candidate = [UiaRunNative]::FindChild($h)
        if ($candidate -ne [IntPtr]::Zero) { $main = $h; break }
    }
    if ($main -eq [IntPtr]::Zero) { throw 'Player main window not found' }
    $child = [UiaRunNative]::FindChild($main)
    if ($child -eq [IntPtr]::Zero) { throw 'Video child window not found' }
    [UiaRunNative]::PostMessage($child, 0x0205, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
    Start-Sleep -Milliseconds 450
}

function Get-AppElements([int]$procId) {
    $result = @()
    foreach ($h in [UiaRunNative]::VisibleWindows([uint32]$procId)) {
        try {
            $root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
            if ($null -eq $root) { continue }
            $all = $root.FindAll([System.Windows.Automation.TreeScope]::Subtree, [System.Windows.Automation.Condition]::TrueCondition)
            foreach ($el in $all) { $result += $el }
        } catch {}
    }
    return $result
}

function Find-Named([int]$procId, [string]$name, [string]$type = 'MenuItem') {
    $elements = Get-AppElements $procId
    foreach ($el in $elements) {
        try {
            if ($el.Current.ControlType.ProgrammaticName -eq ("ControlType." + $type) -and $el.Current.Name -eq $name -and $el.Current.IsEnabled) { return $el }
        } catch {}
    }
    return $null
}

foreach ($step in $Steps) {
    $parts = $step -split ':', 2
    $action = $parts[0]
    $name = $parts[1]
    $type = 'MenuItem'
    if ($action -eq 'clickbutton') { $type = 'Button'; $action = 'invoke' }
    $el = $null
    for ($try = 0; $try -lt 12 -and $null -eq $el; $try++) {
        $el = Find-Named $ProcessId $name $type
        if ($null -eq $el) { Start-Sleep -Milliseconds 180 }
    }
    if ($null -eq $el) { Write-Error "Element not found: $type '$name'"; exit 2 }
    try {
        switch ($action) {
            'invoke' { $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
            'expand' { $el.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand() }
            'collapse' { $el.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse() }
            'toggle' { $el.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle() }
            'select' { $el.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select() }
            default { throw "Unknown action $action" }
        }
        Write-Output "OK: $action $type '$name'"
    } catch {
        Write-Error ("Action failed: " + $step + " :: " + $_.Exception.Message)
        exit 3
    }
    Start-Sleep -Milliseconds 350
}

if ($List) {
    foreach ($el in (Get-AppElements $ProcessId)) {
        try {
            $ct = $el.Current.ControlType.ProgrammaticName
            if ($ct -match 'MenuItem') {
                $patterns = ($el.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName -replace 'PatternIdentifiers.Pattern','' }) -join ','
                Write-Output ("{0} | enabled={1} | patterns={2}" -f $el.Current.Name, $el.Current.IsEnabled, $patterns)
            }
        } catch {}
    }
}
if ($ListInfo) {
    foreach ($el in (Get-AppElements $ProcessId)) {
        try {
            $ct = $el.Current.ControlType.ProgrammaticName
            if ($ct -eq 'ControlType.Text' -and $el.Current.Name.Length -gt 0) {
                Write-Output ("TEXT: " + $el.Current.Name)
            }
        } catch {}
    }
}
