using Usb3Video.Core.Models;
using Usb3Video.Media;

namespace Usb3Video.App.Services;

/// <summary>
/// Routes standby content (images/GIF frames/looping standby video) into the presenter's dedicated
/// overlay texture. Capture frames keep flowing to the signal/FPS observers but are not displayed
/// while the presenter is in standby-override mode.
/// </summary>
public sealed class StandbyOverlaySink : IVideoFrameSink
{
    private readonly D3D11VideoPresenter _presenter;
    private volatile bool _enabled;

    public StandbyOverlaySink(D3D11VideoPresenter presenter) => _presenter = presenter;

    /// <summary>When false, late overlay callbacks are ignored and cannot re-enable standby override.</summary>
    public bool Enabled { get => _enabled; set => _enabled = value; }

    public void Resize(int width, int height) { }
    public void SetBufferProfile(BufferProfile profile) { }
    public void UpdateColorTransform(ColorTransform color) { }
    public bool RenderGpu(nint texture, uint subresource, VideoFrameInfo frame) => false;
    public bool RenderCpu(ReadOnlySpan<byte> bgra, int rowPitch, VideoFrameInfo frame)
        => _enabled && _presenter.RenderOverlayCpu(bgra, rowPitch, frame);
    public void Clear() { }
    public void Dispose() { }
}
