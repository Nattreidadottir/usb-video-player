param([string]$Mode = 'info', [int]$X = 0, [int]$Y = 0, [int]$X2 = 0, [int]$Y2 = 0, [int]$SettleMs = 450)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'local_mouse_probe.ps1')
[LocalMouseProbe]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
$p = Get-Process Usb3VideoPlayer -ErrorAction Stop | Select-Object -First 1
$pidValue = [uint32]$p.Id
$main = [LocalMouseProbe]::FindMain($pidValue)
if ($main -eq [IntPtr]::Zero) { throw 'main window not found' }
function Get-RectInfo {
    $r = New-Object LocalMouseProbe+RECT
    [LocalMouseProbe]::GetWindowRect($main, [ref]$r) | Out-Null
    return $r
}
$r = Get-RectInfo
$cx = [int](($r.L + $r.R) / 2); $cy = [int](($r.T + $r.B) / 2)
switch ($Mode) {
    'escape' {
        [LocalMouseProbe]::ForceForeground($main) | Out-Null
        [LocalMouseProbe]::Escape()
    }
    'info' {
        [LocalMouseProbe]::Tree($pidValue)
        Write-Output ("rect=" + [LocalMouseProbe]::Rect($main) + " hit(center)=" + [LocalMouseProbe]::Hit($cx, $cy) + " hit(right-edge)=" + [LocalMouseProbe]::Hit($r.R - 3, $cy) + " cursor=" + [LocalMouseProbe]::Cursor() + " shown=" + [LocalMouseProbe]::CursorShown())
    }
    'rightclick' {
        [LocalMouseProbe]::BringToFront($main) | Out-Null
        [LocalMouseProbe]::ForceForeground($main) | Out-Null
        Start-Sleep -Milliseconds 250
        $visBefore = [LocalMouseProbe]::VisCount($pidValue)
        Write-Output ("foreground=" + [LocalMouseProbe]::Foreground())
        Write-Output ("hit(center)=" + [LocalMouseProbe]::Hit($cx, $cy))
        Write-Output ("REAL RIGHT CLICK: " + [LocalMouseProbe]::RightClick($cx, $cy, $SettleMs))
        Write-Output ("visible=$visBefore->" + [LocalMouseProbe]::VisCount($pidValue))
    }
    'rightclick-at' {
        [LocalMouseProbe]::BringToFront($main) | Out-Null
        [LocalMouseProbe]::ForceForeground($main) | Out-Null
        Start-Sleep -Milliseconds 200
        $visBefore = [LocalMouseProbe]::VisCount($pidValue)
        Write-Output ("hit(requested)=" + [LocalMouseProbe]::Hit($X, $Y))
        Write-Output ("REAL RIGHT CLICK: " + [LocalMouseProbe]::RightClick($X, $Y, $SettleMs))
        Write-Output ("visible=$visBefore->" + [LocalMouseProbe]::VisCount($pidValue))
    }
    'drag' {
        [LocalMouseProbe]::BringToFront($main) | Out-Null
        [LocalMouseProbe]::ForceForeground($main) | Out-Null
        Start-Sleep -Milliseconds 200
        $r0 = [LocalMouseProbe]::Rect($main)
        Write-Output ("REAL DRAG: " + [LocalMouseProbe]::Drag($cx, $cy, $cx + $X, $cy + $Y, 12, 25, $SettleMs))
        Write-Output ("rect $r0 -> " + [LocalMouseProbe]::Rect($main))
    }
    'resize' {
        [LocalMouseProbe]::BringToFront($main) | Out-Null
        [LocalMouseProbe]::ForceForeground($main) | Out-Null
        Start-Sleep -Milliseconds 200
        $r0 = [LocalMouseProbe]::Rect($main)
        Write-Output ("REAL RESIZE: " + [LocalMouseProbe]::Drag($r.R - 2, $cy, $r.R - 2 - $X, $cy, 12, 25, $SettleMs))
        Write-Output ("rect $r0 -> " + [LocalMouseProbe]::Rect($main))
    }
    'disable' {
        Write-Output ([LocalMouseProbe]::DisableVlc($pidValue))
        Write-Output ("hit(center)=" + [LocalMouseProbe]::Hit($cx, $cy) + " hit(right-edge)=" + [LocalMouseProbe]::Hit($r.R - 3, $cy))
    }
    'restore' {
        Write-Output ([LocalMouseProbe]::RestoreVlc($pidValue))
        Write-Output ("hit(center)=" + [LocalMouseProbe]::Hit($cx, $cy))
    }
    default { throw "unknown mode $Mode" }
}
