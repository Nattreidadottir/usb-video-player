using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;

namespace Usb3Video.FilePlayback;

/// <summary>
/// Chooses the best render path for a user-selected file:
///   • Auto (hardware preferred) → <see cref="VlcDirectFilePlaybackEngine"/>: VLC's D3D11 output
///     window enables real D3D11VA hardware decoding (LibVLC 3 cannot use hardware frames with vmem
///     callbacks). Falls back to the callback engine if direct rendering cannot start.
///   • SoftwareOnly → <see cref="VlcFilePlaybackEngine"/>: forced software decode with BGRA callbacks.
/// Both paths expose the same IFilePlaybackEngine contract.
/// </summary>
public sealed class HybridFilePlaybackEngine : IFilePlaybackEngine
{
    private readonly IAppLog _log;
    private readonly VlcDirectFilePlaybackEngine _direct;
    private readonly VlcFilePlaybackEngine _callbacks;
    private volatile bool _usingDirect;
    private volatile bool _directStarting;
    private bool _disposed;

    public HybridFilePlaybackEngine(IAppLog log, Func<IntPtr> directWindowHandleProvider, string? nativeRuntimeDirectory = null)
    {
        _log = log;
        _direct = new VlcDirectFilePlaybackEngine(log, nativeRuntimeDirectory);
        _callbacks = new VlcFilePlaybackEngine(log, nativeRuntimeDirectory);
        _directWindowHandleProvider = directWindowHandleProvider;
        _direct.MediaOpened += (_, info) => { if (_usingDirect) MediaOpened?.Invoke(this, info); };
        _direct.Ended += (_, _) => { if (_usingDirect) Ended?.Invoke(this, EventArgs.Empty); };
        _direct.Failed += (_, msg) => { if (!_directStarting && _usingDirect) Failed?.Invoke(this, msg); };
        _callbacks.MediaOpened += (_, info) => { if (!_usingDirect) MediaOpened?.Invoke(this, info); };
        _callbacks.Ended += (_, _) => { if (!_usingDirect) Ended?.Invoke(this, EventArgs.Empty); };
        _callbacks.Failed += (_, msg) => { if (!_usingDirect) Failed?.Invoke(this, msg); };
    }

    private readonly Func<IntPtr> _directWindowHandleProvider;

    public event EventHandler<LocalMediaInfo>? MediaOpened;
    public event EventHandler? Ended;
    public event EventHandler<string>? Failed;

    public bool UsingDirectPath => _usingDirect;

    public bool IsPlaying => _usingDirect ? _direct.IsPlaying : _callbacks.IsPlaying;

    public LocalMediaInfo? CurrentMedia => _usingDirect ? _direct.CurrentMedia : _callbacks.CurrentMedia;

    public bool Play(string filePath, FilePlaybackOptions options, IVideoFrameSink sink)
    {
        if (_disposed) return false;
        try { _direct.Stop(); } catch { }
        try { _callbacks.Stop(); } catch { }
        _usingDirect = false;

        if (options.Decoder != DecoderPreference.SoftwareOnly)
        {
            IntPtr hwnd = IntPtr.Zero;
            try { hwnd = _directWindowHandleProvider(); } catch { }
            if (hwnd != IntPtr.Zero)
            {
                _directStarting = true;
                bool started = false;
                try { started = _direct.Play(filePath, options, hwnd); }
                finally { _directStarting = false; }
                if (started)
                {
                    _usingDirect = true;
                    _log.Info("本地文件使用 VLC 直出 D3D11 渲染路径（Auto：硬件解码优先，自动回退）。");
                    return true;
                }
                _log.Warn("VLC 直出硬件播放路径未能启动，回退到 vmem 回调软件解码路径。");
                try { _direct.Stop(); } catch { }
            }
        }
        return _callbacks.Play(filePath, options, sink);
    }

    public void Stop()
    {
        try { _direct.Stop(); } catch { }
        try { _callbacks.Stop(); } catch { }
        _usingDirect = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _direct.Dispose(); } catch { }
        try { _callbacks.Dispose(); } catch { }
    }
}
