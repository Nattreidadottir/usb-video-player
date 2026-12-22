param(
    [Parameter(Mandatory=$true)][string]$Exe,
    [Parameter(Mandatory=$true)][string]$Label,
    [int]$Runs = 3,
    [int]$PauseMs = 1200
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exePath = (Resolve-Path $Exe).Path
$workDir = Join-Path $root ("artifacts\bench-{0}" -f $Label)
for ($r = 1; $r -le $Runs; $r++) {
    Get-Process Usb3VideoPlayer -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 600
    Remove-Item -Recurse -Force $workDir -ErrorAction SilentlyContinue
    $data = Join-Path $workDir 'data'
    New-Item -ItemType Directory -Force -Path $data | Out-Null
    '{"window":{"topmost":false,"autoHideCursor":true,"rememberBounds":false},"standby":{"enabled":false}}' | Set-Content (Join-Path $data 'settings.json') -Encoding UTF8
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.WorkingDirectory = Split-Path -Parent $exePath
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables['USB3VIDEO_DATA_DIR'] = $data
    $log = Join-Path $data 'logs\player-20261217.log'
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $p = [System.Diagnostics.Process]::Start($psi)
    $marks = @{}
    $titleSeen = $false
    $lastText = ''
    while ($sw.ElapsedMilliseconds -lt 30000) {
        if (-not $marks.ContainsKey('launchLog')) {
            if (Test-Path $log) {
                try { $lastText = [IO.File]::ReadAllText($log) } catch { $lastText = '' }
                if ($lastText.Contains('USB3 Video 播放器启动')) { $marks['launchLog'] = $sw.ElapsedMilliseconds }
            }
        } else {
            try { $lastText = [IO.File]::ReadAllText($log) } catch { }
            if (-not $marks.ContainsKey('audio') -and $lastText.Contains('音频链路已启动')) { $marks['audio'] = $sw.ElapsedMilliseconds }
            if (-not $marks.ContainsKey('d3d') -and $lastText.Contains('Direct3D 11 已就绪')) { $marks['d3d'] = $sw.ElapsedMilliseconds }
            if (-not $marks.ContainsKey('firstFrame') -and $lastText.Contains('首帧已呈现')) { $marks['firstFrame'] = $sw.ElapsedMilliseconds; break }
        }
        if (-not $titleSeen -and $sw.ElapsedMilliseconds % 100 -lt 30) {
            try { $p.Refresh(); if ($p.MainWindowTitle -and $p.MainWindowTitle.Length -gt 0) { $titleSeen = $true; if (-not $marks.ContainsKey('title')) { $marks['title'] = $sw.ElapsedMilliseconds } } } catch { }
        }
        Start-Sleep -Milliseconds 15
    }
    try { $p.Refresh(); if ($p.MainWindowTitle -and -not $marks.ContainsKey('title')) { $marks['title'] = $sw.ElapsedMilliseconds } } catch { }
    try { $p.Kill() } catch { }
    $summary = @()
    foreach ($k in 'launchLog','title','audio','d3d','firstFrame') { if ($marks.ContainsKey($k)) { $summary += ("$k={0}" -f $marks[$k]) } else { $summary += "$k=NA" } }
    $logTimes = ''
    if (Test-Path $log) {
        $first = Get-Content $log -Encoding UTF8 | Select-Object -First 1
        $fr = Get-Content $log -Encoding UTF8 | Select-String -Pattern '首帧已呈现' | Select-Object -First 1
        if ($first -and $fr) {
            try {
                $t0 = [datetime]::ParseExact($first.Substring(0, 23), 'yyyy-MM-dd HH:mm:ss.fff', $null)
                $t1 = [datetime]::ParseExact($fr.Line.Substring(0, 23), 'yyyy-MM-dd HH:mm:ss.fff', $null)
                $logTimes = " logFirstToFirstFrameMs={0}" -f [int](($t1 - $t0).TotalMilliseconds)
            } catch { }
        }
    }
    Write-Output ("{0} run{1}: {2}{3}" -f $Label, $r, ($summary -join ' '), $logTimes)
    Start-Sleep -Milliseconds $PauseMs
}
Get-Process Usb3VideoPlayer -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
