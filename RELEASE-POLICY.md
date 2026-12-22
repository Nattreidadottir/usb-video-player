# 发布维护规则

任何新增功能、优化或 Bug 修复，都从同一份源码、同一个版本号构建并维护以下 **四种交付形态 = 四个交付物**，缺一不可。

- 软件名称统一为 **USB Video Player**。
- 对外发布的版本为 **测试版（Beta）**，始终包含帧率监测与屏幕叠加层 HUD（`Directory.Build.props` 无条件定义 `FRAME_RATE_BETA`）。
- 版本号格式为 `0.x.y-beta`（预发布语义化版本），当前版本为 `0.2.5-beta`。

## 交付矩阵

| 形态 | 当前版本 `0.2.5-beta` |
| --- | --- |
| 解压即用版（自包含单文件） | `dist\UsbVideoPlayer.exe`、`dist\UsbVideoPlayer-win-x64-v<版本>.zip` |
| 安装器（Inno Setup） | `installers\UsbVideoPlayer-Setup-v<版本>.exe` |
| 文件夹版（框架依赖） | `dist-framework-dependent\UsbVideoPlayer-<版本>\`，可选压缩包在 `dist-framework-dependent\packages\UsbVideoPlayer-framework-dependent-v<版本>.zip` |
| GitHub 端 | `main` 分支源码 + 标签 `v<版本>` + GitHub Release（上传单文件版 zip、安装器与文件夹版 zip） |

## 每次变更的固定步骤

1. **改代码并跑测试**：修改唯一源码树；至少运行 `CoreTests`、`AnalyticsTests`，涉及采集/设备/渲染再跑 `MediaTests`（真实硬件），涉及音频再跑 `tools\AudioTest`，涉及本地播放再跑 `tools\FilePlaybackTest`。
2. **升级版本号**：更新 `Directory.Build.props` 的 `<Version>`、`publish.ps1` 默认 `-Version`、`installer-build\install-beta.iss`（AppVersion / NumericVersion / OutputBase / PayloadFolder）、安装器说明资产、`README.md` 与 `docs\*.md` 中的版本号。
3. **一条命令生成产物**：运行 `publish.ps1`（如安装器编译器不在默认位置，用 `-InnoCompiler <ISCC.exe 路径>` 指定；本地未安装 Inno Setup 时不得跳过安装器交付）。
   - 生成自包含单文件 `UsbVideoPlayer.exe` 与解压即用 zip；
   - 生成框架依赖文件夹版与对应 zip；
   - 编译安装器 `UsbVideoPlayer-Setup-v<版本>.exe`。
4. **验证四个交付物**：
   - 单文件版与文件夹版：启动成功、标题为“USB Video Player（测试版）”、首帧正常、右键菜单正常、新增功能与相关回归通过；
   - 安装器：静默或交互安装、启动已安装程序、快捷方式/卸载项正确、卸载清理正常（用户数据默认保留）；
   - GitHub 端：源码推送、标签与 Release 资产齐全且版本号一致。
5. **更新校验与说明**：重新生成 `installers\SHA256SUMS.txt` 与 `installers\README-安装器说明.txt`；确保 `dist\`、`dist-framework-dependent\`、`installers\` 中的成品命名与当前版本一致。
6. **提交并发布 GitHub**：提交源码与文档（不提交构建产物），创建并推送标签 `v<版本>`，创建 GitHub Release（测试版标记为 prerelease），上传单文件版 zip、安装器与文件夹版 zip。
7. **交付前检查**：版本号在 `Directory.Build.props`、exe 文件属性（ProductVersion）、文档、安装器、Release 资产中完全一致；记录实际验证结果与已知限制。

## 当前版本

- **0.2.5-beta**（USB Video Player 测试版，含帧率监测与 HUD、实验性原生分辨率估计（频谱截止分析）、信号信息提示卡片、其他品牌采集卡/摄像机实验性支持、音频输入手动选择）
