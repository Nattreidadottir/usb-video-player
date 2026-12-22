# 架构说明

## 1. 设计目标

1. **默认采集优先**：启动后实时显示采集卡、摄像机、摄像头等视频输入设备的画面并播放其音频；本地文件仅在右键菜单手动选择后作为临时播放模式进入，不注册文件关联，退出或结束后回到视频输入设备。仅当画面严格全黑或无帧超过阈值时视为无信号，可由待机画面接管；右键菜单可勾选“始终显示采集画面（不进入待机）”。
2. **画面优先**：主窗口仅由视频画面构成，无边框、无标题栏、无控件、无叠层、无黑边；全部操作和状态集中在右键菜单。
3. **原生性能**：解码与呈现使用 GPU（Media Foundation + Direct3D 11），音频使用 WASAPI，不依赖 WebView / HTML / Electron。
4. **模块化与可扩展**：纯逻辑、媒体、音频、本地回放、界面分层解耦；设备探测、模式选择、色彩、比例锁、设置存储和扩展均通过接口隔离。
5. **多设备与实验性支持**：枚举全部视频采集设备，默认采集 USB 外接视频设备（优先于内置摄像头）；经实机测试的参考设备标注为“已测试”，其余采集卡、摄像机、摄像头标记为实验性输入，并在设置中提供音频输入手动选择。
6. **可构建可发布**：`dotnet build` 可编译，`publish.ps1` 一键生成单文件版、框架依赖文件夹版、安装器与 GitHub Release 资产。

## 2. 分层与项目

```text
Usb3Video.Core          模型、设置、纯逻辑、契约接口与实时分析（SignalDetector / FrameRateAnalyzer）
      ▲
      ├── Usb3Video.Media          Media Foundation 设备枚举/采集会话、D3D11 呈现器
      ├── Usb3Video.Audio          WASAPI 音频采集 → 环形缓冲 → 重采样 → 输出
      ├── Usb3Video.FilePlayback   LibVLC 本地回放（vmem 回调软件路径 / 直出硬件路径 / Hybrid）
      └── Usb3Video.App            WPF 外壳、PlaybackCoordinator、窗口/菜单/设置界面、HUD、待机画廊、扩展加载
```

- `Usb3Video.Core` 是命名空间前缀；当前软件名称为 **USB Video Player**，可执行文件为 `UsbVideoPlayer.exe`。
- `samples/SampleExtension` 为扩展接口示例；`tools/` 下为音频、本地播放、HUD 预览、VLC 启动与界面自动化等测试工具。

## 3. 视频采集与呈现

- **设备枚举（`MediaFoundationDeviceCatalog`）**：通过 `MFEnumVideoDeviceSources` 枚举全部视频输入设备；`IsUsb` 表示设备实例路径为 USB，`IsTestedDevice` 仅用于标注经实机测试的参考设备（`USB3 Video` 只是该参考设备的名称，不是品牌或默认选择条件），其余设备 `IsExperimental=true`。自动选择顺序：已保存设备 → 非内置摄像头的 USB 外接设备 → 其他 USB 设备 → 首个设备；不会因产品名称而优先选择某一款采集卡。
- **格式探测**：不启动视频流，直接向 Media Foundation 读取设备全部原生媒体类型，去重为 `CaptureMode`（宽、高、帧率有理数、像素宽高比、视频格式、色彩空间/范围元数据）。
- **模式选择（`ModeSelection`）**：自动推荐分辨率/帧率/格式，并支持分辨率、帧率、格式联动切换；用户可通过右键菜单“采集卡参数”或配置 `modeKey` 指定。
- **采集会话（`CaptureSession`）**：打开所选设备与模式，优先挂接 D3D11 感知的硬件解码 MFT（H.264 / HEVC / MJPEG 等），不可用时回退软件解码；输出 NV12 或 BGRA 帧到呈现器。
- **呈现（`D3D11VideoPresenter` + `VideoHost`）**：D3D11 交换链绘制到子窗口；MJPEG / H.264 / HEVC / NV12 由像素着色器执行 BT.601 / BT.709 / BT.2020 与有限/全范围转换；YUY2 / RGB 由 GPU 视频处理器转换。交换链支持低延迟（双缓冲）、平衡（三缓冲）、平滑（四缓冲）三档缓冲策略；设备移除时保留最后一帧重绘。
- **窗口比例**：`AspectMath` / `AspectSizing` 负责按采集模式像素比例自动适配窗口与拖拽缩放时的宽高比锁定。

## 4. 音频链路（`WasapiAudioEngine`）

- **采集端点选择**：
  1. 配置了 `audio.inputDeviceId` 时使用指定端点；若该端点不存在则告警并回退自动匹配。
  2. 自动匹配优先名称包含 `audio.preferredInputName`（默认 `USB3`）的端点，其次名称包含 `USB3 Digital Audio` 的端点。
  3. 实验性通用回退：名称包含 `HDMI / Digital Audio / 采集 / Capture / Camera / 摄像机 / 摄像头 / Video / 视频 / Cam Link / AV` 且非麦克风的端点，最后为非麦克风的 USB 采集端点；不会自动选中麦克风/耳机。
- **处理流程**：共享模式 `WasapiCapture` → 有界帧对齐环形缓冲 → 输出混音格式不同时使用 `MediaFoundationResampler` → 软件音量 → `WasapiOut`。支持 8/16/24/32-bit PCM 与 32/64-bit float。
- **设备枚举**：`GetInputDevices()` / `GetOutputDevices()` 供“软件设置 → 音频”的输入/输出下拉使用；输出为空时使用系统默认多媒体输出设备。
- **状态与恢复**：音频状态通过后台调度线程按序上报；设备变更、静音、缓冲切换、拔出重插由协调器重新应用设置。

## 5. 窗口、输入与菜单

- 主窗口为无 `WS_CAPTION` / `WS_THICKFRAME` / `WS_MAXIMIZEBOX` 的顶层无边框窗口，客户区等于窗口矩形。
- 真实鼠标消息由顶层 `MainWindow` 注册到 `HwndSource` 的 `WndProc` 钩子统一处理：按住画面拖动、边缘/四角 8 DIP 感应区等比缩放、右键菜单、光标隐藏。
- 光标位于窗口内时立即隐藏（`Mouse.OverrideCursor=Cursors.None`），移出恢复；打开右键菜单或设置对话框时临时显示。
- 本地文件直出硬件解码时，VLC 创建的视频子窗口会吞掉真实鼠标输入；`VlcInputPassthrough` 对这些子窗口调用 `EnableWindow(..., false)` 禁用输入命中，使鼠标消息回落到 `VideoHost` 与顶层窗口，同时 VLC 继续正常渲染。
- 全部功能入口位于右键菜单：状态摘要、最小化/置顶、本地文件播放、采集卡参数（自动选择、设备、分辨率、帧率、视频格式、色彩空间、色彩范围、解码方式、缓冲策略、重新探测）、待机画面设置、始终显示采集画面、软件设置、帧率监测（测试版）、退出。
- **信号信息提示（`SignalInfoBannerWindow`）**：收到有效信号（首次接入、切换设备/模式/格式、无信号恢复）或开始播放本地文件时，右上角显示 5 秒电视风格信息卡片（淡入 0.12 s、显示后 0.35 s 淡出）。独立透明顶层窗口归属主窗口，点击穿透、不抢焦点，窗口移动/缩放时通过 `SyncGeometry()` 贴合右上角，小窗口下由 `Viewbox` 等比缩小。内容由 `SignalInfo`（Core）描述：视频源类型与名称、分辨率、帧率、格式、码率、色彩/解码方式、是否实验性设备及本地文件时长。采集码率优先采用 `CaptureMode.AverageBitrate`（驱动上报），否则使用 `MediaFoundationCaptureSession.MeasuredBitsPerSecond`（约 0.5 s 窗口的帧数据率）或按帧大小 × 帧率估算，估算值以 `≈` 标示；本地文件按文件大小与时长计算平均码率。事件由 `PlaybackCoordinator.SignalInfoChanged` 在 UI 线程派发，并对 1.2 s 内相同信息去重。

## 6. 本地视频播放与待机画面

- **本地播放（`HybridFilePlaybackEngine`）**：仅在右键菜单选择文件后进入，不关联系统文件格式。
  - `自动`：LibVLC 直出 D3D11 视频输出路径并优先真实硬件解码（D3D11VA），失败由 VLC 回退软件解码。
  - `仅软件解码`：`--avcodec-hw=none` 经 vmem 回调送出 BGRA 帧到本程序 D3D11 呈现器。
  - 支持常见容器（MP4 / MKV / WebM / AVI / MOV / WMV / FLV / TS / M2TS / MPG / 3GP / OGV / VOB）；退出、播放结束或失败后自动恢复默认视频输入。
- **无信号检测（`SignalDetector`）**：独立 480×270 BGRA 采样流（约 150 ms 一次）。无视频帧持续 2.5 s，或连续“真正全黑”画面（亮度 ≤16 的像素占比 ≥99.9% 且整帧平均亮度 ≤12）持续达到 `standby.blankThresholdSeconds`（默认 2.0 s，可配 0.5–15 s）即判定无信号；非全黑画面（暗色加载画面、蓝屏、白屏、黑底可见 OSD 等）保持有信号。
- **待机画面**：无信号时显示内置 16:9 待机画面或用户选择的图片 / GIF / 循环视频；`StandbyLibrary` 将导入素材复制到数据目录 `standby\files\`、生成缩略图并在 `standby\library.json` 记录历史，加载失败回退内置画面。
- **保持唤醒（`DisplaySleepPreventer`）**：检测到有效采集信号或处于本地视频播放期间，通过专用线程调用 `SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED)`；无信号/待机、退出本地播放或退出软件后释放。

## 7. 帧率监测与屏幕 HUD

- `Usb3Video.Core.Analytics.FrameRateAnalyzer` 对逐帧 160×90 采样做亮度差与分块自适应阈值判断，区分新内容帧与重复帧，在滑动窗口（2/3/5 秒）内统计实测 FPS、帧时间统计、重复帧比例、撕裂帧与最近帧间隔；静止画面自动进入“画面静止”暂停统计。
- 信号检测使用独立的 480×270 采样流，与帧率监测的 160×90 逐帧流互不影响。
- `PerformanceOverlayWindow` 为点击穿透的透明顶层窗口：六种位置、四种布局（简约 / 紧凑 / 标准卡片 / 详细数据）、四种图表（关闭 / 帧时间 / 帧率 / 双图）；仅在采集模式、有效信号、未待机且未打开菜单/设置时显示，本地播放、待机、无信号、最小化时自动隐藏。
- **原生分辨率分析（`NativeResolutionAnalyzer`，实验性）**：`D3D11VideoPresenter` 增加独立的 512×512 采样流，输出由源帧四个象限中心各 256×256 原生像素拼成的 2×2 马赛克（`PSCropNv12` / `PSCropBgra` 以 1:1 `Load` 从采集帧纹理采样，约每 700 ms 一次；CPU 软件路径由 `SampleResolutionCpuLocked` 做对应的四区域裁剪）。采样源始终是采集帧纹理而非交换链后缓冲，因此**不受播放器窗口尺寸或缩放影响**（`MediaTests` 含 320×180 / 960×540 / 1600×900 三种窗口下裁剪逐字节一致的回归测试）。`PlaybackCoordinator` 通过单槽线程池队列异步分析（不阻塞渲染线程），仅在采集模式、信号 `Present`、未待机且帧率监测启用时工作；设备/模式切换、进入本地播放、信号丢失或关闭分析时通过 generation 机制重置。分析器对 4 个瓦片做 Hann 窗 1D 功率谱（行 + 列）并折叠为 40 个对数功率频带（归一化频率 0..1），跨瓦片与最近 8 帧平均；检测频谱最陡下降段，达到悬崖阈值后回溯到频谱首次低于低频趋势 2 dB 的频带，换算为内部分辨率高度并对齐到常见档位（360/480/540/576/720/900/1080/1440/1620/1800）；无悬崖时判为“未见明显缩放（输出分辨率）”，画面过于平滑或纯色时返回“细节不足”。结果保存在 `NativeResolutionReading`，显示在帧率 HUD 各布局与右键菜单，可由 `frameRate.nativeResolutionEnabled` 开关；诊断日志会在估计变化时记录“原生分辨率估计：…”；研究依据与局限见 `docs/NATIVE_RESOLUTION.md`。
- 详细算法、菜单项与已知限制见 `docs/FRAME_RATE.md`。

## 8. 配置、日志与扩展

- 数据目录：`%LOCALAPPDATA%\Usb3VideoPlayer\`（可用 `USB3VIDEO_DATA_DIR` 重定向），包含 `settings.json`、`logs\player-YYYYMMDD.log`、`standby\`、`extensions\`。
- `AppSettings.Normalize()` 在每次保存与加载后修复缺失对象、越界值、未定义枚举与非法窗口边界；配置字段说明见 `docs/CONFIGURATION.md`。
- 扩展契约：`IPlayerExtension` / `IPlayerHost`（`Usb3Video.Core.Contracts`），`ExtensionLoader` 从 `extensions\` 加载插件 DLL；示例见 `samples/SampleExtension`。

## 9. 构建与交付

- `Directory.Build.props` 统一版本号（当前 `0.2.5-beta`）、产品名 **USB Video Player**，并始终定义 `FRAME_RATE_BETA`，帧率监测与 HUD 为固定功能。
- `publish.ps1` 执行编译、测试（可选跳过）并生成：
  - 解压即用单文件版：`dist\UsbVideoPlayer.exe`、`dist\UsbVideoPlayer-win-x64-v<版本>.zip`（含 `Assets\`、`libvlc\`、`README.md`、`docs\`、`TEST-BUILD.txt`）；
  - 框架依赖文件夹版：`dist-framework-dependent\UsbVideoPlayer-<版本>\` 与 `dist-framework-dependent\packages\UsbVideoPlayer-framework-dependent-v<版本>.zip`；
  - 安装器：`installers\UsbVideoPlayer-Setup-v<版本>.exe`（`installer-build\install-beta.iss`，Inno Setup，自动检测并按需安装 .NET 8 Desktop Runtime）。
- `third_party\libvlc\` 为 LibVLC 3.0.24 x64 运行库（含预生成 `plugins.dat`），按 `third_party\libvlc\licenses\` 分发。
