param(
    [string]$Version = '0.2.2-beta',
    [switch]$SkipTests,
    [switch]$SkipHardwareTests,
    [switch]$SkipInstaller,
    [string]$InnoCompiler = ''
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

function Resolve-Dotnet {
    $local = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
    if (Test-Path $local) { return $local }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw 'dotnet SDK 8.0 was not found. Install .NET 8 SDK and run this script again.'
}

$dotnet = Resolve-Dotnet
Write-Host "Using dotnet: $dotnet" -ForegroundColor DarkGray
if (Get-Process UsbVideoPlayer, Usb3VideoPlayer -ErrorAction SilentlyContinue) {
    throw 'USB Video Player is running. Close it before publishing (build outputs would be locked).'
}

# The frame-rate monitor + HUD is always compiled in (see Directory.Build.props),
# so there is a single beta edition: USB Video Player 0.2.2-beta.
& $dotnet build (Join-Path $root 'Usb3VideoPlayer.sln') -c Release -v minimal
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (-not $SkipTests) {
    & $dotnet run --project (Join-Path $root 'tests\CoreTests\CoreTests.csproj') -c Release --no-build
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & $dotnet run --project (Join-Path $root 'tests\AnalyticsTests\AnalyticsTests.csproj') -c Release --no-build
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    if (-not $SkipHardwareTests) {
        & $dotnet run --project (Join-Path $root 'tests\MediaTests\MediaTests.csproj') -c Release --no-build
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}

$dist = Join-Path $root 'dist'
$fwRoot = Join-Path $root 'dist-framework-dependent'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
New-Item -ItemType Directory -Force -Path $fwRoot | Out-Null

$vlcSource = Join-Path $root 'third_party\libvlc'
if (-not (Test-Path (Join-Path $vlcSource 'win-x64\libvlc.dll'))) {
    throw 'Native LibVLC runtime missing under third_party\libvlc\win-x64.'
}
$readme = Join-Path $root 'README.md'
$docs = Join-Path $root 'docs'

# ---------------------------------------------------------------------------
# 1) Self-contained single-file edition + zip (extract and run)
# ---------------------------------------------------------------------------
$publishDir = Join-Path $root 'artifacts\publish\win-x64'
if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
$publishArgs = @(
    'publish', (Join-Path $root 'src\Usb3Video.App\Usb3Video.App.csproj'),
    '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:DebugType=None', '-p:DebugSymbols=false',
    ("-p:Version=" + $Version), '-o', $publishDir, '-v', 'minimal'
)
& $dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$publishedExe = Join-Path $publishDir 'UsbVideoPlayer.exe'
if (-not (Test-Path $publishedExe)) { throw 'Publish did not produce UsbVideoPlayer.exe.' }

$exeName = 'UsbVideoPlayer.exe'
$distExe = Join-Path $dist $exeName
Copy-Item -Force $publishedExe $distExe
$pubAssets = Join-Path $publishDir 'Assets'
if (Test-Path $pubAssets) {
    $destAssets = Join-Path $dist 'Assets'
    if (Test-Path $destAssets) { Remove-Item -Recurse -Force $destAssets }
    Copy-Item -Recurse -Force $pubAssets $destAssets
}
$destLibvlc = Join-Path $dist 'libvlc'
if (Test-Path $destLibvlc) { Remove-Item -Recurse -Force $destLibvlc }
Copy-Item -Recurse -Force $vlcSource $destLibvlc
if (Test-Path $readme) { Copy-Item -Force $readme (Join-Path $dist 'README.md') }
if (Test-Path $docs) {
    $destDocs = Join-Path $dist 'docs'
    if (Test-Path $destDocs) { Remove-Item -Recurse -Force $destDocs }
    New-Item -ItemType Directory -Force -Path $destDocs | Out-Null
    Copy-Item -Force (Join-Path $docs '*.md') $destDocs
}

$zip = Join-Path $dist ("UsbVideoPlayer-win-x64-v$Version.zip")
if (Test-Path $zip) { Remove-Item -Force $zip }
$stage = Join-Path $env:TEMP ("UsbVideoPlayer-publish-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $stage | Out-Null
try {
    Copy-Item -Force $distExe (Join-Path $stage $exeName)
    if (Test-Path (Join-Path $dist 'Assets')) { Copy-Item -Recurse -Force (Join-Path $dist 'Assets') (Join-Path $stage 'Assets') }
    Copy-Item -Recurse -Force $destLibvlc (Join-Path $stage 'libvlc')
    if (Test-Path $readme) { Copy-Item -Force $readme (Join-Path $stage 'README.md') }
    if (Test-Path $docs) {
        $stageDocs = Join-Path $stage 'docs'
        New-Item -ItemType Directory -Force -Path $stageDocs | Out-Null
        Copy-Item -Force (Join-Path $docs '*.md') $stageDocs
    }
    @(
        'USB Video Player — 测试版（公开测试版）',
        ('版本：' + $Version),
        '本 zip 已包含：UsbVideoPlayer.exe、Assets\、libvlc\（含预生成的 plugins.dat 插件缓存）、README.md、docs\。',
        '',
        '右键画面可打开全部功能；帧率监测与 HUD 位于“帧率监测（测试版）”。',
        '其他品牌采集卡、摄像机、摄像头为实验性支持（尚未实机验证）；软件设置 → 音频 可手动选择音频输入端点。'
    ) | Set-Content -Path (Join-Path $stage 'TEST-BUILD.txt') -Encoding UTF8
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal
} finally {
    Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
}

# ---------------------------------------------------------------------------
# 2) Framework-dependent folder edition + zip
# ---------------------------------------------------------------------------
$fwFolderName = "UsbVideoPlayer-$Version"
$fwDir = Join-Path $fwRoot $fwFolderName
if (Test-Path $fwDir) { Remove-Item -Recurse -Force $fwDir }
$fwArgs = @(
    'publish', (Join-Path $root 'src\Usb3Video.App\Usb3Video.App.csproj'),
    '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false',
    '-p:PublishSingleFile=false', '-p:DebugType=None', '-p:DebugSymbols=false',
    ("-p:Version=" + $Version), '-o', $fwDir, '-v', 'minimal'
)
& $dotnet @fwArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if (-not (Test-Path (Join-Path $fwDir 'UsbVideoPlayer.exe'))) { throw 'Framework-dependent publish did not produce UsbVideoPlayer.exe.' }

$fwAssets = Join-Path $publishDir 'Assets'
if (Test-Path $fwAssets) { Copy-Item -Recurse -Force $fwAssets (Join-Path $fwDir 'Assets') }
Copy-Item -Recurse -Force $vlcSource (Join-Path $fwDir 'libvlc')
if (Test-Path $readme) { Copy-Item -Force $readme (Join-Path $fwDir 'README.md') }
if (Test-Path $docs) {
    $fwDocs = Join-Path $fwDir 'docs'
    New-Item -ItemType Directory -Force -Path $fwDocs | Out-Null
    Copy-Item -Force (Join-Path $docs '*.md') $fwDocs
}
@(
    ('USB Video Player ' + $Version + ' — 框架依赖文件夹版'),
    '===========================================================',
    '',
    '启动：运行本目录的 UsbVideoPlayer.exe（或 Run-WithLocalDotnet.cmd）。',
    '',
    '运行前提',
    '--------',
    '目标电脑需要 64 位 .NET 8 Desktop Runtime（8.0.x，Microsoft.WindowsDesktop.App）。',
    '若系统或 %USERPROFILE%\.dotnet 中已有该运行时即可直接运行；',
    '若没有，请安装：https://dotnet.microsoft.com/download/dotnet/8.0',
    '',
    '目录内容',
    '--------',
    '- UsbVideoPlayer.exe / 程序托管与原生 DLL：应用本体',
    '- Assets\：内置待机画面',
    '- libvlc\：LibVLC 3.0.24（含预生成 plugins.dat，请勿删除）',
    '- README.md / docs\：使用说明、架构、配置与帧率监测文档',
    '- Run-WithLocalDotnet.cmd：仅在 .NET 8 安装到 %USERPROFILE%\.dotnet 时使用的便捷启动脚本',
    '',
    '功能与测试版说明',
    '----------------',
    '本版本为唯一公开测试版：包含帧率监测与可点击穿透的屏幕叠加层 HUD，',
    '支持其他品牌采集卡/摄像机（实验性）、本地视频回放、无信号待机画面与防息屏。',
    '右键画面可打开全部设置与操作入口。'
) | Set-Content -Path (Join-Path $fwDir 'README-框架依赖版.txt') -Encoding UTF8
@(
    '@echo off',
    'setlocal',
    'rem Convenience launcher for machines that only have a per-user .NET 8 runtime',
    'rem under %USERPROFILE%\.dotnet. With the official .NET 8 Desktop Runtime installed,',
    'rem you can run UsbVideoPlayer.exe directly instead of this script.',
    'if not defined DOTNET_ROOT (',
    '  if exist "%USERPROFILE%\.dotnet\shared\Microsoft.WindowsDesktop.App" (',
    '    set "DOTNET_ROOT=%USERPROFILE%\.dotnet"',
    '  )',
    ')',
    'start "" "%~dp0UsbVideoPlayer.exe"',
    'endlocal'
) | Set-Content -Path (Join-Path $fwDir 'Run-WithLocalDotnet.cmd') -Encoding ASCII

$fwPackages = Join-Path $fwRoot 'packages'
New-Item -ItemType Directory -Force -Path $fwPackages | Out-Null
$fwZip = Join-Path $fwPackages ("UsbVideoPlayer-framework-dependent-v$Version.zip")
if (Test-Path $fwZip) { Remove-Item -Force $fwZip }
$fwStage = Join-Path $env:TEMP ("UsbVideoPlayer-fw-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $fwStage | Out-Null
try {
    Copy-Item -Recurse -Force $fwDir (Join-Path $fwStage $fwFolderName)
    Compress-Archive -Path (Join-Path $fwStage $fwFolderName) -DestinationPath $fwZip -CompressionLevel Optimal
} finally {
    Remove-Item -Recurse -Force $fwStage -ErrorAction SilentlyContinue
}

# ---------------------------------------------------------------------------
# 3) Installer (Inno Setup) — optional, compiled from the folder payload
# ---------------------------------------------------------------------------
$installerPath = Join-Path $root 'installers'
New-Item -ItemType Directory -Force -Path $installerPath | Out-Null
$iss = Join-Path $root 'installer-build\install-beta.iss'
$iscc = $InnoCompiler
if (-not $iscc) {
    $localIscc = Join-Path $root 'installer-build\InnoSetup7\ISCC.exe'
    if (Test-Path $localIscc) { $iscc = $localIscc }
    else {
        $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
        if ($cmd) { $iscc = $cmd.Source }
    }
}
if (-not $SkipInstaller -and $iscc -and (Test-Path $iscc) -and (Test-Path $iss)) {
    & $iscc $iss
    if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }
    $expectedInstaller = Join-Path $installerPath ("UsbVideoPlayer-Setup-v$Version.exe")
    if (-not (Test-Path $expectedInstaller)) { throw "Installer was not produced: $expectedInstaller" }
    $installerHash = (Get-FileHash $expectedInstaller -Algorithm SHA256).Hash
    ("$installerHash  " + (Split-Path $expectedInstaller -Leaf)) | Set-Content -Path (Join-Path $installerPath 'SHA256SUMS.txt') -Encoding ASCII
} else {
    Write-Host 'Installer build skipped (Inno Setup compiler or install-beta.iss not found / -SkipInstaller).' -ForegroundColor Yellow
}

function Get-MB($path) { if (Test-Path $path) { [math]::Round((Get-Item $path).Length / 1MB, 1) } else { 0 } }
Write-Host ("Published exe: " + $distExe + " (" + (Get-MB $distExe) + " MB)") -ForegroundColor Green
Write-Host ("Single-file zip: " + $zip + " (" + (Get-MB $zip) + " MB)") -ForegroundColor Green
Write-Host ("Folder edition: " + $fwDir + " / " + $fwZip + " (" + (Get-MB $fwZip) + " MB)") -ForegroundColor Green
$builtInstaller = Join-Path $installerPath ("UsbVideoPlayer-Setup-v$Version.exe")
if (Test-Path $builtInstaller) { Write-Host ("Installer: " + $builtInstaller + " (" + (Get-MB $builtInstaller) + " MB)") -ForegroundColor Green }
