using System.Globalization;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;

namespace Usb3Video.FilePlayback;

/// <summary>
/// Hardware-capable local playback path. VLC renders directly into a child window below the
/// supplied HWND (D3D11 video output), which is the only way LibVLC 3 performs real D3D11VA
/// hardware decoding on Windows. The application makes VLC's child windows hit-test transparent
/// so the existing top-level WPF input routing keeps working. Used for Auto decode mode;
/// SoftwareOnly uses <see cref="VlcFilePlaybackEngine"/> (vmem callbacks) instead.
/// </summary>
public sealed class VlcDirectFilePlaybackEngine : IDisposable
{
    private readonly IAppLog _log;
    private readonly string? _nativeRuntimeDirectory;
    private readonly object _opLock = new();
    private readonly object _gate = new();
    private Session? _session;
    private bool _disposed;

    public VlcDirectFilePlaybackEngine(IAppLog log, string? nativeRuntimeDirectory = null)
    {
        _log = log;
        _nativeRuntimeDirectory = string.IsNullOrWhiteSpace(nativeRuntimeDirectory) ? null : nativeRuntimeDirectory;
    }

    public event EventHandler<LocalMediaInfo>? MediaOpened;
    public event EventHandler? Ended;
    public event EventHandler<string>? Failed;

    public bool IsPlaying
    {
        get { lock (_gate) return !_disposed && _session is { StopRequested: false, Failed: false }; }
    }

    public LocalMediaInfo? CurrentMedia
    {
        get { lock (_gate) return _session?.LastAnnounced; }
    }

    private sealed class Session
    {
        public long Id;
        public string FilePath = "";
        public FilePlaybackOptions Options;
        public LibVLC? Lib;
        public Media? Media;
        public MediaPlayer? Player;
        public System.Threading.Timer? Poll;
        public bool StopRequested;
        public bool Ended;
        public bool Failed;
        public bool HwDetected;
        public string HwBackend = "";
        public string LastSignature = "";
        public LocalMediaInfo? LastAnnounced;
    }

    /// <summary>Starts hardware-preferred playback into <paramref name="targetWindow"/>.</summary>
    public bool Play(string filePath, FilePlaybackOptions options, IntPtr targetWindow)
    {
        if (targetWindow == IntPtr.Zero) return false;
        lock (_opLock)
        {
            if (_disposed) return false;
            StopLocked();
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                RaiseFailed("找不到视频文件：" + filePath);
                return false;
            }

            var runtime = VlcFilePlaybackEngine.ResolveNativeRuntimeDirectory(_nativeRuntimeDirectory);
            if (runtime is null)
            {
                RaiseFailed("未找到 LibVLC 原生运行库（libvlc.dll / libvlccore.dll / plugins）。");
                return false;
            }
            try
            {
                LibVLCSharp.Shared.Core.Initialize(runtime);
            }
            catch (Exception ex)
            {
                RaiseFailed("无法加载 LibVLC 原生运行库：" + ex.Message);
                return false;
            }

            var session = new Session
            {
                Id = DateTime.UtcNow.Ticks,
                FilePath = Path.GetFullPath(filePath),
                Options = options,
            };
            try
            {
                var hwOption = options.Decoder == DecoderPreference.SoftwareOnly ? "--avcodec-hw=none" : "--avcodec-hw=any";
                var vlcArgs = new[]
                {
                    "--intf=dummy",
                    "--no-video-title-show",
                    "--no-osd",
                    "--no-snapshot-preview",
                    "--no-mouse-events",
                    "--no-keyboard-events",
                    hwOption,
                };
                var lib = new LibVLC(false, vlcArgs);
                session.Lib = lib;
                lib.Log += (_, e) => OnVlcLog(session, e.Message);
                var media = new Media(lib, session.FilePath, FromType.FromPath);
                session.Media = media;
                if (options.Loop)
                    media.AddOption(":input-repeat=1000000000");

                var player = new MediaPlayer(lib);
                session.Player = player;
                player.Playing += (_, _) => { };
                player.EndReached += (_, _) => OnEnded(session);
                player.EncounteredError += (_, _) => OnEncounteredError(session);
                player.Hwnd = targetWindow;
                try { player.Mute = options.Mute; } catch { }
                if (!options.Mute)
                {
                    try { player.Volume = (int)Math.Round(Math.Clamp(options.Volume, 0d, 1d) * 100.0); } catch { }
                }
                lock (_gate)
                {
                    if (_disposed) { CleanupSession(session); return false; }
                    _session = session;
                }
                var started = player.Play(media);
                if (!started)
                {
                    lock (_gate) { if (ReferenceEquals(_session, session)) _session = null; }
                    CleanupSession(session);
                    RaiseFailed("无法启动本地视频播放（格式不受支持或解码器不可用）。");
                    return false;
                }
                // Leave VLC a moment to log its hardware decoder choice before the first announcement,
                // so the displayed decoder label is stable from the first MediaOpened event.
                session.Poll = new System.Threading.Timer(_ => PollSession(session), null, 180, 100);
                _log.Info($"本地文件（VLC 直出，{options.Decoder}）：{session.FilePath}");
                return true;
            }
            catch (Exception ex)
            {
                lock (_gate) { if (ReferenceEquals(_session, session)) _session = null; }
                try { CleanupSession(session); } catch { }
                RaiseFailed("启动本地视频播放失败：" + ex.Message);
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_opLock)
        {
            if (_disposed) return;
            StopLocked();
        }
    }

    private void StopLocked()
    {
        Session? session;
        lock (_gate)
        {
            session = _session;
            _session = null;
            if (session is not null) session.StopRequested = true;
        }
        if (session is not null) CleanupSession(session);
    }

    private static void CleanupSession(Session session)
    {
        try { session.Poll?.Dispose(); } catch { }
        session.Poll = null;
        var player = session.Player;
        session.Player = null;
        if (player is not null)
        {
            try { player.Stop(); } catch { }
            try { player.Dispose(); } catch { }
        }
        var media = session.Media;
        session.Media = null;
        try { media?.Dispose(); } catch { }
        var lib = session.Lib;
        session.Lib = null;
        try { lib?.Dispose(); } catch { }
    }

    private void PollSession(Session session)
    {
        try
        {
            if (session.StopRequested || session.Ended || session.Failed) return;
            MediaPlayer? player;
            Media? media;
            lock (_gate)
            {
                if (!ReferenceEquals(_session, session) || _disposed) return;
                player = session.Player;
                media = session.Media;
            }
            if (player is null || media is null) return;
            int w = 0, h = 0, fpsNum = 0, fpsDen = 1;
            uint sarNum = 1, sarDen = 1;
            uint codec = 0;
            VideoOrientation orientation = VideoOrientation.TopLeft;
            try
            {
                var tracks = media.Tracks;
                foreach (var track in tracks ?? Array.Empty<MediaTrack>())
                {
                    if (track.TrackType != TrackType.Video) continue;
                    var v = track.Data.Video;
                    w = (int)v.Width;
                    h = (int)v.Height;
                    sarNum = v.SarNum;
                    sarDen = v.SarDen;
                    fpsNum = (int)v.FrameRateNum;
                    fpsDen = (int)v.FrameRateDen;
                    codec = track.Codec;
                    orientation = v.Orientation;
                    break;
                }
            }
            catch { }
            if (w <= 0 || h <= 0)
            {
                try
                {
                    uint px = 0, py = 0;
                    if (player.Size(0, ref px, ref py) && px > 0 && py > 0)
                    {
                        w = (int)px;
                        h = (int)py;
                    }
                }
                catch { }
            }
            if (w <= 0 || h <= 0) return;
            if ((int)orientation >= 4) (w, h) = (h, w); // 90/270-degree orientations swap display dimensions
            if (sarNum == 0 || sarDen == 0) { sarNum = 1; sarDen = 1; }
            var fps = fpsDen > 0 && fpsNum > 0 ? fpsNum / (double)fpsDen : 0;
            if (fps <= 0)
            {
                try { fps = player.Fps; } catch { }
            }
            double duration = 0;
            try { duration = player.Length > 0 ? player.Length / 1000.0 : (media.Duration > 0 ? media.Duration / 1000.0 : 0); } catch { }
            bool hw;
            string backend;
            string signature;
            lock (_gate)
            {
                if (session.StopRequested) return;
                hw = session.HwDetected;
                backend = session.HwBackend;
                signature = string.Create(CultureInfo.InvariantCulture, $"{w}x{h}|{sarNum}:{sarDen}|{fps:0.###}|{hw}|{backend}|{codec}");
                if (signature == session.LastSignature) return;
            }
            var decoderLabel = hw
                ? (string.IsNullOrWhiteSpace(backend) ? "LibVLC 硬件解码" : "LibVLC 硬件解码（" + backend + "）")
                : (session.Options.Decoder == DecoderPreference.SoftwareOnly
                    ? "LibVLC 软件解码（强制软件）"
                    : "LibVLC 软件解码（硬件解码不可用或已回退）");
            var info = new LocalMediaInfo
            {
                FilePath = session.FilePath,
                Width = w,
                Height = h,
                SarNumerator = (int)sarNum,
                SarDenominator = (int)sarDen,
                IsHardwareDecoding = hw,
                DecoderLabel = decoderLabel,
                CodecLabel = FriendlyCodec(codec),
                DurationSeconds = duration,
                SourceFrameRate = fps,
                FramesRendered = 0,
            };
            bool announce;
            lock (_gate)
            {
                announce = ReferenceEquals(_session, session) && !session.StopRequested;
                if (announce)
                {
                    session.LastSignature = signature;
                    session.LastAnnounced = info;
                }
            }
            if (announce)
            {
                _log.Info($"本地文件（VLC 直出）已识别：{Path.GetFileName(session.FilePath)} {w}×{h}，{info.CodecLabel}，{decoderLabel}。");
                MediaOpened?.Invoke(this, info);
            }
        }
        catch (Exception ex)
        {
            _log.Warn("轮询直接播放状态失败：" + ex.Message);
        }
    }

    private void OnVlcLog(Session session, string message)
    {
        try
        {
            if (string.IsNullOrEmpty(message)) return;
            if (message.Contains("for hardware decoding", StringComparison.OrdinalIgnoreCase))
            {
                var backend = "";
                var idx = message.IndexOf("Using ", StringComparison.OrdinalIgnoreCase);
                var end = message.IndexOf(" for hardware decoding", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && end > idx + 6)
                    backend = message[(idx + 6)..end].Trim();
                lock (_gate)
                {
                    if (!ReferenceEquals(_session, session) || session.StopRequested) return;
                    session.HwDetected = true;
                    session.HwBackend = backend;
                }
            }
        }
        catch { }
    }

    private void OnEnded(Session session)
    {
        bool raise;
        lock (_gate)
        {
            if (!ReferenceEquals(_session, session) || session.StopRequested || session.Ended || session.Failed) return;
            session.Ended = true;
            raise = true;
        }
        if (raise)
        {
            try { Ended?.Invoke(this, EventArgs.Empty); } catch { }
        }
    }

    private void OnEncounteredError(Session session)
    {
        bool raise;
        lock (_gate)
        {
            if (!ReferenceEquals(_session, session) || session.StopRequested || session.Ended || session.Failed) return;
            session.Failed = true;
            raise = true;
        }
        if (raise) RaiseFailed("无法解码该视频文件或格式不受支持。");
    }

    private void RaiseFailed(string message)
    {
        try { Failed?.Invoke(this, message); } catch { }
    }

    private static string FriendlyCodec(uint codec)
    {
        var bytes = BitConverter.GetBytes(codec);
        var chars = new char[4];
        for (var i = 0; i < 4; i++) chars[i] = bytes[i] >= 32 && bytes[i] < 127 ? (char)bytes[i] : '?';
        var fourcc = new string(chars).TrimEnd('?', ' ', '\0').Trim().ToLowerInvariant();
        return fourcc switch
        {
            "h264" or "avc1" or "x264" => "H.264 (h264)",
            "hevc" or "hvc1" or "hev1" => "H.265/HEVC (hevc)",
            "vp90" => "VP9 (VP90)",
            "vp80" => "VP8 (VP80)",
            "av01" => "AV1 (av01)",
            "mp4v" => "MPEG-4 Part 2 (mp4v)",
            "mjpg" or "mjpeg" => "Motion JPEG (mjpeg)",
            "" => "",
            _ => fourcc,
        };
    }

    public void Dispose()
    {
        lock (_opLock)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
        }
    }
}
