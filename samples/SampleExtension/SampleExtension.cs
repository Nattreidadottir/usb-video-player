using Usb3Video.Core.Contracts;

namespace Usb3Video.SampleExtension;

/// <summary>
/// Minimal extension template. Build this project, copy Usb3Video.SampleExtension.dll into
/// %LOCALAPPDATA%\Usb3VideoPlayer\extensions (or overridden data directory), then restart the player.
/// The player loads IPlayerExtension implementations from that folder without a reference to them.
/// </summary>
public sealed class SampleExtension : IPlayerExtension
{
    public string Id => "usb3video.sample.notice";
    public string DisplayName => "示例扩展（菜单提示）";

    public void Initialize(IPlayerHost host)
    {
        host.ShowNotificationInMenu("示例扩展已加载。扩展接口可用于接入自动化、叠层或采集后处理。");
    }

    public void Shutdown()
    {
        // Release extension-owned resources here. The core player owns capture, audio and rendering.
    }
}
