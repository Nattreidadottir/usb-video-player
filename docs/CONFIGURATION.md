# 配置说明

配置文件：`%LOCALAPPDATA%\Usb3VideoPlayer\settings.json`

- 环境变量 `USB3VIDEO_DATA_DIR` 可覆盖数据根目录（此时 `settings.json`、`logs\`、`extensions\` 都在该目录下）。设置窗口里的“打开配置文件夹/打开日志文件夹”按钮会跟随实际目录。
- JSON 采用 camelCase 字段名；枚举写为可读字符串（`"Auto"`、`"Mjpeg"` 等）；UTF-8 无 BOM；写文件采用“临时文件 + 原子替换”。
- 解析允许 `//` 注释与尾随逗号（`JsonCommentHandling.Skip`、`AllowTrailingCommas=true`），便于手工编辑；程序保存时会写回规范 JSON（不带注释）。
- 首次运行没有文件时使用默认值。文件无权限/损坏时：复制为 `settings.json.corrupt-yyyyMMdd-HHmmss`，使用默认值启动，并在右键菜单状态区提示原因。
- 每次保存前都会执行 `AppSettings.Normalize()`：缺失对象补默认、超界音量限制到 `[0,1]`、未定义枚举回退默认、不完整或非法的窗口边界整组清空。

## 完整默认配置

```json
{
  "schemaVersion": 1,
  "video": {
    "deviceSymbolicLink": "",
    "deviceName": "",
    "modeKey": "",
    "colorSpace": "Auto",
    "colorRange": "Auto",
    "decoder": "Auto",
    "buffering": "Balanced"
  },
  "audio": {
    "enabled": true,
    "preferredInputName": "USB3",
    "inputDeviceId": "",
    "outputDeviceId": "",
    "volume": 1,
    "buffering": "Balanced"
  },
  "window": {
    "topmost": false,
    "autoHideCursor": true,
    "rememberBounds": true,
    "left": null,
    "top": null,
    "width": null,
    "height": null
  },
  "standby": {
    "enabled": true,
    "activeItemId": "",
    "blankThresholdSeconds": 2
  },
  "frameRate": {
    "enabled": true,
    "windowSeconds": 3,
    "sensitivity": "Normal",
    "overlayEnabled": true,
    "nativeResolutionEnabled": true,
    "overlayPosition": "TopLeft",
    "overlayLayout": "Standard",
    "overlayChart": "FrameTime"
  }
}
```

## video

| 字段 | 类型 / 取值 | 默认 | 说明 |
| --- | --- | --- | --- |
| `deviceSymbolicLink` | string | `""` | 采集设备实例符号链接。空 = 自动（默认采集 USB 外接视频设备，优先排除内置摄像头；无 USB 外接设备时取首个设备）。来自“采集卡参数 → 设备”选择；重新插拔后路径变化时会回退按 `deviceName` 匹配 |
| `deviceName` | string | `""` | 可读设备名；符号链接失效后的回退匹配 |
| `modeKey` | string | `""` | 采集模式稳定键：`<宽>x<高>@<帧率>:<VideoFormatKind>`，例：`3840x2160@60:Mjpeg`。空 = 自动推荐；若保存的模式在重新探测后不存在，自动回退到推荐模式但不改文件 |
| `colorSpace` | `"Auto"` / `"Bt709"` / `"Bt601"` / `"Bt2020"` | `"Auto"` | NV12 着色器的色彩矩阵。Auto 使用模式元数据里驱动上报的 `MF_MT_YUV_MATRIX`；未知时回退 BT.709。仅对 MJPEG/H.264/HEVC/原生 NV12 生效 |
| `colorRange` | `"Auto"` / `"Limited"` / `"Full"` | `"Auto"` | 同上，使用 `MF_MT_VIDEO_NOMINAL_RANGE`；未知时回退有限范围。仅 NV12 着色器路径生效 |
| `decoder` | `"Auto"` / `"SoftwareOnly"` | `"Auto"` | 采集卡：`Auto` = 优先 GPU/硬件解码，失败自动回退；`SoftwareOnly` = 不挂 D3D 管理器，强制软件解码后 CPU 上传。本地文件：`Auto` = VLC D3D11 直出并优先真实硬件解码（实测 D3D11VA），失败回退；`SoftwareOnly` = vmem 回调强制软件解码。两个场景共享该字段 |
| `buffering` | `"LowLatency"` / `"Balanced"` / `"Smooth"` | `"Balanced"` | 交换链缓冲策略：2 缓冲+立即呈现+最大帧延迟 1 / 3 缓冲+垂直同步+延迟 2 / 4 缓冲+垂直同步+延迟 3。修改即时生效，不重启采集 |

`modeKey` 中的 `<VideoFormatKind>` 取值：`Mjpeg`、`Nv12`、`Yuy2`、`Rgb24`、`Rgb32`、`H264`、`Hevc`、`Other`。帧率四舍五入到小数点后三位（`0.###`），即 `1920x1080@240.004:Mjpeg` 或 `3840x2160@60:Mjpeg`。

## audio

| 字段 | 类型 / 取值 | 默认 | 说明 |
| --- | --- | --- | --- |
| `enabled` | bool | `true` | 是否播放采集卡音频；关闭后释放 WASAPI 链路，菜单摘要显示“音频 已关闭” |
| `preferredInputName` | string | `"USB3"` | 自动匹配采集端点的名称片段（忽略大小写）；优先“包含该片段且包含 `USB3 Digital Audio`”的端点，其次包含该片段，再回退包含 `USB3 Digital Audio` 的端点。找不到时（实验性）匹配非麦克风的 HDMI / Digital Audio / 采集 / 摄像机 / Video 类端点，最后匹配非麦克风 USB 端点 |
| `inputDeviceId` | string | `""` | 显式指定的 WASAPI 采集端点 `MMDevice.ID`（软件设置 → 音频 → 输入设备）；空 = 按 `preferredInputName` 自动匹配。保存的 ID 不存在时记录告警并回退自动匹配。用于其他品牌采集卡、摄像机等实验性设备 |
| `outputDeviceId` | string | `""` | WASAPI 渲染端点的 `MMDevice.ID`（如 `{0.0.0.00000000}.{…}`）。空 = 系统默认多媒体输出；保存的 ID 不存在时自动回退默认并记录告警 |
| `volume` | number `0..1` | `1` | 软件音量（在 `OutputWaveProvider` 中作用于输出 PCM；支持 8/16/24/32-bit PCM、32/64-bit float） |
| `buffering` | `"LowLatency"` / `"Balanced"` / `"Smooth"` | `"Balanced"` | 音频缓冲档位：约 60 / 120 / 250 ms（`WasapiOut` 共享模式请求延迟，实际受系统引擎周期取整影响） |

## window

| 字段 | 类型 | 默认 | 说明 |
| --- | --- | --- | --- |
| `topmost` | bool | `false` | 始终置顶；切换后立即更新窗口 `WS_EX_TOPMOST` 并保存 |
| `autoHideCursor` | bool | `true` | `true`：鼠标位于播放器窗口内任意位置时**立即且持续隐藏系统光标**（移动、边缘悬停、拖动/缩放期间均隐藏；边缘拉柄高亮不受影响），移出窗口即恢复；右键菜单或软件设置窗口打开时临时显示光标，关闭后若光标仍在窗口内立即再次隐藏。`false`：保留普通可见光标，边缘悬停时显示对应方向的缩放光标与拉柄 |
| `rememberBounds` | bool | `true` | 是否保存并恢复窗口位置与大小 |
| `left` / `top` / `width` / `height` | number 或 null | `null` | WPF 设备无关像素（DIP，1/96 英寸）下的窗口边界。四个值必须同时存在且在合法范围内才会恢复；恢复时会校验宽高比是否合理并限制在虚拟屏幕内。用户通过菜单切换导致宽高比变化时窗口会等比调整并居中。关闭设置中的“记住窗口位置与大小”并保存会把这四项清空 |

> 注意：即使保存的窗口边界不符合当前采集模式的比例，程序也只会在比例差异大于 0.4% 时重新等比适配；不会把画面拉伸到错误比例。DPI 缩放变化时 Windows 会保持 DIP 尺寸，实际物理像素按当前显示器 DPI 换算。

## standby

| 字段 | 类型 / 取值 | 默认 | 说明 |
| --- | --- | --- | --- |
| `enabled` | bool | `true` | 无信号时是否显示待机画面。`false` = 右键菜单“始终显示采集画面（不进入待机）”勾选状态，完全关闭自动待机；即使采集卡无信号/全黑/无帧也继续直接显示采集输出 |
| `activeItemId` | string | `""` | 当前选中的待机画面历史项 ID（`standby\library.json` 中 `StandbyItem.Id`）。空字符串 = 使用内置 16:9 深色“等待采集卡信号输入”画面；历史文件缺失/加载失败时运行时回退内置画面 |
| `blankThresholdSeconds` | number `0.5..15` | `2.0` | 连续**真正全黑**画面持续多久判定为无信号并进入待机。全黑需在 480×270 信号采样中同时满足 ≥99.9% 像素亮度≤16 且整帧亮度均值≤12；蓝屏/白屏/灰屏/暗色加载画面/黑底可见 OSD 不算全黑。无帧超时固定为 2.5s；修改后保存时归一化并重建检测器 |

待机画面历史不是写在 `settings.json` 中，而是 `standby\library.json`（`StandbyItem[]`：`Id`、`DisplayName`、`StoredFileName`、`OriginalPath`、`Kind`（`Image`/`Animation`/`Video`）、`Extension`、`ThumbnailFileName`、`AddedAt`）；文件副本在 `standby\files\`，缩略图在 `standby\thumbnails\`。移除历史只删软件内副本，不删原文件。

## frameRate（帧率监测与 HUD）

| 字段 | 类型 / 取值 | 默认 | 说明 |
| --- | --- | --- | --- |
| `enabled` | bool | `true` | 是否启用帧率监测（160×90 逐帧采样 + 右键菜单显示）；关闭后菜单状态显示“帧率监测 已关闭（测试版功能）”，HUD 隐藏。信号检测始终使用独立的 480×270 / 约 150ms 采样，不受此开关影响 |
| `windowSeconds` | number `1..10` | `3.0` | 滑动统计窗口（菜单提供 2/3/5 秒档；自定义值可手改） |
| `sensitivity` | `"Low"` / `"Normal"` / `"High"` | `"Normal"` | 新内容帧判定灵敏度：Low 更抗噪/保守（小运动可能判静止）；Normal 适合大多数游戏；High 更灵敏（可测微小 HUD/小物体运动，噪声场景可能偏乐观） |
| `overlayEnabled` | bool | `true` | 是否显示点击穿透的帧率 HUD（还要求监测启用、采集模式、有有效信号、未待机、未打开菜单/设置） |
| `nativeResolutionEnabled` | bool | `true` | 是否在帧率 HUD 与右键菜单中显示实验性原生分辨率估计（需要帧率监测启用；关闭后不再采样 512×512 四区域马赛克）。算法与限制见 `NATIVE_RESOLUTION.md` |
| `overlayPosition` | `"TopLeft"` / `"TopRight"` / `"BottomLeft"` / `"BottomRight"` / `"TopCenter"` / `"BottomCenter"` | `"TopLeft"` | HUD 锚点：四角或上方/下方居中；菜单标签为左上角/右上角/左下角/右下角/上方居中/下方居中 |
| `overlayLayout` | `"Minimal"` / `"Compact"` / `"Standard"` / `"Detailed"` | `"Standard"` | HUD 布局：简约仅 FPS / 紧凑单行（+迷你曲线）/ 标准卡片 / 详细数据 |
| `overlayChart` | `"None"` / `"FrameTime"` / `"Fps"` / `"Both"` | `"FrameTime"` | HUD 图表：关闭 / 帧时间曲线 / 帧率曲线 / 双图。Minimal 布局仅显示 FPS，不绘制图表 |

> 修改 `overlay*` 字段不会重置帧率统计（协调器只在 enabled/windowSeconds/sensitivity 变化时重建分析器）；修改 `windowSeconds`/`sensitivity`/`enabled` 会重置统计。settings.json 缺少 overlay 字段时自动使用上述默认值。

## 修改配置的推荐方式

- 优先使用右键菜单或“软件设置…”对话框，程序会自动完成校验、持久化与即时生效；待机画面通过右键→“待机画面设置…”画廊管理。
- 手工编辑前请先退出播放器（避免运行中的内存状态覆盖手工改动）；保存后重新启动。
- 需要恢复默认：删除 `settings.json` 后重启，或在“软件设置”中点击“恢复默认”再“保存并应用”（后者只重置设置窗口里可见的选项；`modeKey` 等采集参数请在右键菜单点“自动选择（推荐）”）。

## 日志

`logs\player-yyyyMMdd.log`（UTF-8），记录：应用启动/退出、D3D11 适配器、设备枚举与模式数量、解码器探测（CLSID/FriendlyName/D3D11Aware/Async/硬件 MFT/管线）、采集管线建立与首帧、管线切换阶段耗时、呈现缓冲切换、音频链路启动与异常、信号检测状态切换（Initializing/Present/Absent 及亮度统计）、待机进入/退出/媒体加载与回退、本地文件播放/打开/解码器标签/退出、VLC 视频子窗口输入禁用（`VLC 视频子窗口已禁用鼠标命中`）、保持系统唤醒的开启/释放、设置/扩展/错误。超过 21 天的按日日志会在启动时清理。日志不记录音频内容或画面帧。
