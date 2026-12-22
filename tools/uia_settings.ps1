param(
    [Parameter(Mandatory=$true)][string]$Actions,
    [int]$ProcessId = 0
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @'
using System; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class UiaSettingsNative {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  public static List<IntPtr> VisibleWindows(uint target) {
    var list = new List<IntPtr>();
    EnumWindows((h,l)=>{ uint pid; GetWindowThreadProcessId(h,out pid); if(pid==target && IsWindowVisible(h)) list.Add(h); return true; }, IntPtr.Zero);
    return list;
  }
}
'@
if ($ProcessId -eq 0) { $ProcessId = (Get-Process Usb3VideoPlayer -ErrorAction Stop | Select-Object -First 1).Id }
$root = $null
foreach ($h in [UiaSettingsNative]::VisibleWindows([uint32]$ProcessId)) {
    try {
        $r = [System.Windows.Automation.AutomationElement]::FromHandle($h)
        if ($null -ne $r -and $r.Current.Name.Contains([string][char]0x2014)) { $root = $r; break }
    } catch {}
}
if ($null -eq $root) { Write-Error 'Settings window not found'; exit 2 }

function Find-ById([string]$id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}
function Find-ByName([string]$name, [string]$type = 'Button') {
    $cond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $name)),
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::$type)))
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

foreach ($action in ($Actions -split '\|')) {
    $parts = $action -split ':', 2
    $kind = $parts[0]
    $arg = $parts[1]
    try {
        switch ($kind) {
            'toggle' {
                $el = Find-ById $arg
                if ($null -eq $el) { throw "checkbox not found: $arg" }
                $p = $el.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
                $p.Toggle()
                Write-Output "OK toggle $arg -> $($p.Current.ToggleState)"
            }
            'combo' {
                $kv = $arg -split '=', 2
                $el = Find-ById $kv[0]
                if ($null -eq $el) { throw "combo not found: $($kv[0])" }
                $expand = $el.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
                $expand.Expand()
                Start-Sleep -Milliseconds 250
                $name = $kv[1]
                $items = $el.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
                $chosen = $null
                foreach ($it in $items) {
                    if ($it.Current.Name -eq $name) { $chosen = $it; break }
                }
                if ($null -eq $chosen) {
                    # WPF ComboBox popups can live in a separate visual root: search all app popups via the desktop root bounded by process id.
                    $pidCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)
                    $nameCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $name)
                    $chosen = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.AndCondition($pidCond, $nameCond)))
                }
                if ($null -eq $chosen) { throw "combo item not found: $name" }
                $chosen.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
                try { $expand.Collapse() } catch {}
                Write-Output "OK combo $($kv[0]) -> $name"
            }
            'range' {
                $kv = $arg -split '=', 2
                $el = Find-ById $kv[0]
                if ($null -eq $el) { throw "slider not found: $($kv[0])" }
                $el.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern).SetValue([double]$kv[1])
                Write-Output "OK range $($kv[0]) -> $($kv[1])"
            }
            'button' {
                $el = Find-ByName $arg 'Button'
                if ($null -eq $el) { throw "button not found: $arg" }
                $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                Write-Output "OK button $arg"
            }
            'dump' {
                $all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
                foreach ($el in $all) {
                    try {
                        $ct = $el.Current.ControlType.ProgrammaticName
                        if ($ct -match 'ComboBox|CheckBox|Slider|Button|Text') {
                            $val = ''
                            try { if ($ct -eq 'ControlType.ComboBox') { $s = $el.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection(); if ($s.Count -gt 0) { $val = $s[0].Current.Name } } } catch {}
                            try { if ($ct -eq 'ControlType.Slider') { $val = $el.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern).Current.Value } } catch {}
                            try { if ($ct -eq 'ControlType.CheckBox') { $val = $el.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState } } catch {}
                            Write-Output ("$ct | auto=" + $el.Current.AutomationId + " | name=" + $el.Current.Name + " | value=" + $val)
                        }
                    } catch {}
                }
            }
            default { throw "Unknown action: $kind" }
        }
    } catch {
        Write-Error ("Action failed: " + $action + " :: " + $_.Exception.Message)
        exit 3
    }
    Start-Sleep -Milliseconds 200
}
