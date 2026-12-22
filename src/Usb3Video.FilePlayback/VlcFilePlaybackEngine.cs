using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using LibVLCSharp.Shared;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;

namespace Usb3Video.FilePlayback;

/// <summary>
/// Local-file playback engine backed by LibVLCSharp 3.10.2 / LibVLC 3.0.24.
///
/// Video is delivered exclusively through LibVLC's "vmem" video output callbacks:
/// each decoded frame is handed to <see cref="IVideoFrameSink.RenderCpu"/> as BGRA32.
/// No VLC video window is ever created, so the host keeps ownership of the window,
/// its drag handles and its context menu. Audio is played by VLC directly on the
/// default audio device (the host's capture audio engine is stopped while a file plays).
///
/// The native x64 runtime is NOT referenced through the VideoLAN.LibVLC.Windows NuGet
/// package; it is shipped in third_party\libvlc\win-x64 and loaded lazily at first Play.
/// </summary>
public sealed class VlcFilePlaybackEngine : IFilePlaybackEngine
{
    // VLC 3's MainLoopTryRepeat() rejects input-repeat <= 0, so ":input-repeat=-1" is a
    // no-op. A huge positive count repeats the input inside the same input/vout thread
    // without invoking EndReached and without re-creating the vmem format callback.
    private const int LoopRepeatCount = 1_000_000_000;
    private const int MediaOpenedDelayMs = 80;
    private const int FirstFrameWatchdogMs = 15_000;
    private const long MaxFrameBufferBytes = 768L * 1024 * 1024;

    private readonly IAppLog _log;
    private readonly string? _nativeRuntimeDirectory;

    // _opLock serializes Play/Stop/Dispose and every managed event delivery.
    // Lock order: _opLock -> _gate / _renderLock. Native callbacks only take _gate
    // (and OnDisplay takes _renderLock -> _gate), never _opLock.
    private readonly object _opLock = new();
    private readonly object _gate = new();
    private readonly object _renderLock = new();

    private volatile LibVLC? _libVlc;
    private DecoderPreference? _libVlcDecoder;
    private PlaybackSession? _session;
    private LocalMediaInfo? _currentMedia;
    private bool _disposed;
    private long _nextSessionId;
    private volatile bool _traceVlcLogs;

    private static readonly object s_coreInitLock = new();
    private static bool s_coreInitialized;

    public VlcFilePlaybackEngine(IAppLog log, string? nativeRuntimeDirectory = null)
    {
        _log = log ?? NullAppLog.Instance;
        _nativeRuntimeDirectory = string.IsNullOrWhiteSpace(nativeRuntimeDirectory) ? null : nativeRuntimeDirectory;
        // Deliberately no native work here: a missing or broken LibVLC runtime can never
        // crash the host at construction time. Initialization happens on the first Play().
    }

    /// <summary>
    /// When true every LibVLC log line is forwarded to IAppLog (prefixed "[vlc:...]").
    /// Off by default; useful for diagnosing hardware-decoder selection.
    /// </summary>
    public bool TraceVlcLogs
    {
        get => _traceVlcLogs;
        set => _traceVlcLogs = value;
    }

    public bool IsPlaying
    {
        get
        {
            lock (_gate) return !_disposed && _session is { Active: true, StopRequested: false };
        }
    }

    public LocalMediaInfo? CurrentMedia
    {
        get
        {
            lock (_gate) return _currentMedia;
        }
    }

    public event EventHandler<LocalMediaInfo>? MediaOpened;
    public event EventHandler? Ended;
    public event EventHandler<string>? Failed;

    // ---------------------------------------------------------------------
    //  Native runtime directory discovery
    // ---------------------------------------------------------------------

    /// <summary>
    /// Returns the absolute directory that contains libvlc.dll, libvlccore.dll and
    /// plugins\, or null. An explicit directory is authoritative (no fallback).
    /// </summary>
    public static string? ResolveNativeRuntimeDirectory(string? explicitDirectory = null)
    {
        foreach (var candidate in EnumerateNativeRuntimeCandidates(explicitDirectory))
        {
            if (IsNativeRuntimeDirectory(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    private static IEnumerable<string> EnumerateNativeRuntimeCandidates(string? explicitDirectory)
    {
        string? Normalize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            try { return Path.GetFullPath(value.Trim().Trim('"')); }
            catch { return null; }
        }

        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            var only = Normalize(explicitDirectory);
            if (only != null) yield return only;
            yield break;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var env = Normalize(Environment.GetEnvironmentVariable("USB3VIDEO_LIBVLC_DIR"));
        if (env != null && seen.Add(env)) yield return env;

        var roots = new List<string>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddRoots(string? start)
        {
            var dir = Normalize(start);
            if (dir == null) return;
            try
            {
                var info = new DirectoryInfo(dir);
                for (var depth = 0; depth < 12 && info != null; depth++, info = info.Parent)
                {
                    if (seenRoots.Add(info.FullName)) roots.Add(info.FullName);
                }
            }
            catch { /* ignore malformed path */ }
        }

        AddRoots(AppContext.BaseDirectory);
        AddRoots(Environment.CurrentDirectory);

        var relativeLayouts = new[]
        {
            Path.Combine("third_party", "libvlc", "win-x64"),
            Path.Combine("libvlc", "win-x64"),
            "libvlc",
            Path.Combine("third_party", "libvlc"),
            Path.Combine("runtime", "libvlc", "win-x64"),
        };
        foreach (var root in roots)
        {
            foreach (var rel in relativeLayouts)
            {
                string? candidate;
                try { candidate = Normalize(Path.Combine(root, rel)); }
                catch { candidate = null; }
                if (candidate != null && seen.Add(candidate)) yield return candidate;
            }
        }

        var baseDir = Normalize(AppContext.BaseDirectory);
        if (baseDir != null && seen.Add(baseDir)) yield return baseDir;
    }

    private static bool IsNativeRuntimeDirectory(string directory)
    {
        try
        {
            return File.Exists(Path.Combine(directory, "libvlc.dll"))
                   && File.Exists(Path.Combine(directory, "libvlccore.dll"))
                   && Directory.Exists(Path.Combine(directory, "plugins"));
        }
        catch
        {
            return false;
        }
    }

    private static bool TryInitializeCore(string runtimeDirectory, out string error)
    {
        lock (s_coreInitLock)
        {
            if (s_coreInitialized)
            {
                error = "";
                return true;
            }

            try
            {
                LibVLCSharp.Shared.Core.Initialize(runtimeDirectory);
                s_coreInitialized = true;
                error = "";
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }
    }

    // ---------------------------------------------------------------------
    //  Public API
    // ---------------------------------------------------------------------

    /// <summary>
    /// Starts asynchronous playback. Returns false (and raises Failed) when no playback
    /// session could be created (missing file, missing native runtime, init failure...).
    /// Never blocks until the clip ends.
    /// </summary>
    public bool Play(string filePath, FilePlaybackOptions options, IVideoFrameSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);

        lock (_opLock)
        {
            if (_disposed)
            {
                LogWarn("播放引擎已释放，忽略 Play。");
                return false;
            }

            // Consecutive Play always stops the previous clip first and suppresses its events.
            StopCoreLocked();

            if (string.IsNullOrWhiteSpace(filePath))
            {
                RaiseFailureLocked("无法播放：未提供视频文件路径。");
                return false;
            }

            string fullPath;
            try { fullPath = Path.GetFullPath(filePath); }
            catch (Exception ex)
            {
                RaiseFailureLocked($"无法播放：视频文件路径无效（{ex.Message}）。");
                return false;
            }

            if (!File.Exists(fullPath))
            {
                RaiseFailureLocked($"找不到视频文件：{fullPath}");
                return false;
            }

            if (options.Decoder != DecoderPreference.Auto && options.Decoder != DecoderPreference.SoftwareOnly)
            {
                RaiseFailureLocked($"无法播放：不支持的解码模式 {options.Decoder}。");
                return false;
            }

            if (!EnsureLibVlcLocked(options.Decoder, out var initError))
            {
                RaiseFailureLocked(initError);
                return false;
            }

            var session = new PlaybackSession(++_nextSessionId, fullPath, options, sink);
            try
            {
                var libVlc = _libVlc!;
                session.Media = new Media(libVlc, fullPath, FromType.FromPath);
                if (options.Loop)
                {
                    session.Media.AddOption(":input-repeat=" + LoopRepeatCount.ToString(CultureInfo.InvariantCulture));
                }

                var player = new MediaPlayer(libVlc);
                session.Player = player;
                try { player.EnableKeyInput = false; } catch { /* no window: best effort */ }
                try { player.EnableMouseInput = false; } catch { /* no window: best effort */ }

                var vlcVolume = VolumeToVlc(options.Volume);
                try { player.Mute = options.Mute; } catch { }
                try { player.Volume = vlcVolume; } catch { }

                AttachPlayerEvents(session, player);
                AttachVideoCallbacks(session, player);

                lock (_gate)
                {
                    session.Active = true;
                    _session = session;
                    _currentMedia = null;
                }

                var watchdog = new Timer(_ => OnFirstFrameWatchdog(session), null, FirstFrameWatchdogMs, Timeout.Infinite);
                lock (_gate) { session.WatchdogTimer = watchdog; }

                bool started;
                try { started = player.Play(session.Media); }
                catch (Exception ex)
                {
                    LogError("VLC 启动播放时异常：" + ex.Message, ex);
                    started = false;
                }

                if (!started)
                {
                    FailStartupLocked(session, $"无法启动本地视频播放：{Path.GetFileName(fullPath)}（VLC 拒绝创建播放会话）。");
                    return false;
                }

                LogInfo($"开始本地文件回放：{Path.GetFileName(fullPath)}；解码模式={DecoderText(options.Decoder)}；" +
                        $"循环={options.Loop}；静音={options.Mute}；音量={FormatVolume(options.Volume)}（VLC volume={vlcVolume}）。");
                return true;
            }
            catch (Exception ex)
            {
                LogError($"创建本地视频播放会话失败：{ex.Message}", ex);
                lock (_gate)
                {
                    session.Active = false;
                    session.StopRequested = true;
                    if (_session == session) _session = null;
                    _currentMedia = null;
                }
                try { ShutdownSessionLocked(session); }
                catch (Exception cleanupEx) { LogWarn("清理失败的播放会话时出错：" + cleanupEx.Message); }
                RaiseFailureLocked($"无法播放本地视频「{Path.GetFileName(fullPath)}」：{ex.Message}");
                return false;
            }
        }
    }

    /// <summary>Thread-safe, idempotent. Suppresses any pending/queued Ended or Failed.</summary>
    public void Stop()
    {
        lock (_opLock)
        {
            if (_disposed) return;
            StopCoreLocked();
        }
    }

    /// <summary>Thread-safe, idempotent. After Dispose the engine can no longer be used.</summary>
    public void Dispose()
    {
        lock (_opLock)
        {
            if (_disposed) return;
            _disposed = true;
            StopCoreLocked();
            DisposeLibVlcLocked();
            MediaOpened = null;
            Ended = null;
            Failed = null;
        }
    }

    // ---------------------------------------------------------------------
    //  Lifecycle helpers (all called with _opLock held)
    // ---------------------------------------------------------------------

    private void StopCoreLocked()
    {
        PlaybackSession? session;
        lock (_gate)
        {
            session = _session;
            _session = null;
            _currentMedia = null;
            if (session != null)
            {
                session.Active = false;
                session.StopRequested = true;
            }
        }

        if (session != null)
        {
            var frames = session.FramesRendered;
            ShutdownSessionLocked(session);
            LogInfo($"已停止本地文件回放：{Path.GetFileName(session.FilePath)}（累计送帧 {frames}）。");
        }
    }

    /// <summary>
    /// Stops the VLC player, waits for an in-flight RenderCpu barrier, disposes the player
    /// and media, then releases the native frame buffers. Safe to call once per session.
    /// </summary>
    private void ShutdownSessionLocked(PlaybackSession session)
    {
        Timer? openTimer, watchdog;
        MediaPlayer? player;
        Media? media;
        lock (_gate)
        {
            session.Active = false;
            openTimer = session.OpenTimer;
            session.OpenTimer = null;
            watchdog = session.WatchdogTimer;
            session.WatchdogTimer = null;
            player = session.Player;
            session.Player = null;
            media = session.Media;
            session.Media = null;
        }

        try { openTimer?.Dispose(); } catch { }
        try { watchdog?.Dispose(); } catch { }

        if (player != null)
        {
            try { player.Stop(); }
            catch (Exception ex) { LogWarn("停止 VLC 播放器时出错：" + ex.Message); }
        }

        // Barrier: once this returns no RenderCpu call can be in flight, and any later
        // display callback observes Active == false and returns without touching the sink.
        lock (_renderLock) { }

        if (player != null)
        {
            try { player.Dispose(); }
            catch (Exception ex) { LogWarn("释放 VLC MediaPlayer 时出错：" + ex.Message); }
        }
        if (media != null)
        {
            try { media.Dispose(); }
            catch (Exception ex) { LogWarn("释放 VLC Media 时出错：" + ex.Message); }
        }

        List<IntPtr> buffers;
        lock (_gate)
        {
            buffers = new List<IntPtr>(session.AllocatedBuffers);
            session.AllocatedBuffers.Clear();
            session.Buffer = IntPtr.Zero;
            session.BufferCapacity = 0;
            session.Pitch = 0;
        }
        foreach (var buffer in buffers)
        {
            try { Marshal.FreeHGlobal(buffer); } catch { }
        }
    }

    private bool EnsureLibVlcLocked(DecoderPreference decoder, out string error)
    {
        error = "";
        if (_libVlc != null && _libVlcDecoder == decoder) return true;

        DisposeLibVlcLocked();

        var runtimeDir = ResolveNativeRuntimeDirectory(_nativeRuntimeDirectory);
        if (runtimeDir == null)
        {
            error = _nativeRuntimeDirectory == null
                ? "未找到 LibVLC 原生运行库（需要 libvlc.dll、libvlccore.dll 和 plugins 目录）。请将 third_party\\libvlc\\win-x64 复制到程序目录，或通过 nativeRuntimeDirectory 参数 / 环境变量 USB3VIDEO_LIBVLC_DIR 指定位置。"
                : $"指定的 LibVLC 原生运行库目录无效：{_nativeRuntimeDirectory}（需要 libvlc.dll、libvlccore.dll 和 plugins 目录）。";
            LogError(error);
            return false;
        }

        if (!TryInitializeCore(runtimeDir, out var initFailure))
        {
            error = $"无法加载 LibVLC 原生运行库（{runtimeDir}）：{initFailure}";
            LogError(error);
            return false;
        }

        // Auto: ask VLC for hardware decoding with automatic fallback. SoftwareOnly: forbid it.
        var hwOption = decoder == DecoderPreference.Auto ? "--avcodec-hw=any" : "--avcodec-hw=none";
        var options = new[]
        {
            "--intf=dummy",
            "--no-video-title-show",
            "--no-osd",
            "--no-drop-late-frames",
            "--no-skip-frames",
            hwOption,
        };

        try
        {
            var lib = new LibVLC(false, options);
            lib.Log += OnVlcLog;
            _libVlc = lib;
            _libVlcDecoder = decoder;
            LogInfo($"LibVLC {lib.Version} 已加载：{runtimeDir}；解码模式={DecoderText(decoder)}（{hwOption}）。");
            return true;
        }
        catch (Exception ex)
        {
            error = $"LibVLC 引擎初始化失败（{runtimeDir}）：{ex.GetType().Name}: {ex.Message}";
            LogError(error, ex);
            return false;
        }
    }

    private void DisposeLibVlcLocked()
    {
        var lib = _libVlc;
        _libVlc = null;
        _libVlcDecoder = null;
        if (lib == null) return;

        try { lib.Log -= OnVlcLog; } catch { }
        try { lib.Dispose(); }
        catch (Exception ex) { LogWarn("释放 LibVLC 时出错：" + ex.Message); }
    }

    // ---------------------------------------------------------------------
    //  VLC callbacks
    // ---------------------------------------------------------------------

    private void AttachVideoCallbacks(PlaybackSession session, MediaPlayer player)
    {
        // Keep the delegates referenced for the whole lifetime of the native player.
        MediaPlayer.LibVLCVideoFormatCb format = (ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height,
                ref uint pitches, ref uint lines) =>
            OnFormat(session, chroma, ref width, ref height, ref pitches, ref lines);

        MediaPlayer.LibVLCVideoCleanupCb cleanup = (ref IntPtr opaque) => OnCleanup(session);

        MediaPlayer.LibVLCVideoLockCb lockCallback = (IntPtr opaque, IntPtr planes) => OnLock(session, planes);

        MediaPlayer.LibVLCVideoUnlockCb unlockCallback = (IntPtr opaque, IntPtr picture, IntPtr planes) => { };

        MediaPlayer.LibVLCVideoDisplayCb displayCallback = (IntPtr opaque, IntPtr picture) => OnDisplay(session, picture);

        session.FormatCallback = format;
        session.CleanupCallback = cleanup;
        session.LockCallback = lockCallback;
        session.UnlockCallback = unlockCallback;
        session.DisplayCallback = displayCallback;

        player.SetVideoFormatCallbacks(format, cleanup);
        player.SetVideoCallbacks(lockCallback, unlockCallback, displayCallback);
    }

    private void AttachPlayerEvents(PlaybackSession session, MediaPlayer player)
    {
        player.Playing += (_, _) => OnPlayerPlaying(session);
        player.EndReached += (_, _) => OnPlayerEndReached(session);
        player.EncounteredError += (_, _) => OnPlayerEncounteredError(session);
    }

    private void OnPlayerEndReached(PlaybackSession session)
    {
        // Never call Stop/Play/Dispose from inside a LibVLC event callback: queue it.
        ThreadPool.QueueUserWorkItem(_ => HandleEndReached(session));
    }

    private void OnPlayerEncounteredError(PlaybackSession session)
    {
        ThreadPool.QueueUserWorkItem(_ => HandleEncounteredError(session));
    }

    private void OnPlayerPlaying(PlaybackSession session)
    {
        try
        {
            MediaPlayer? player;
            lock (_gate)
            {
                if (_disposed || _session != session || !session.Active) return;
                player = session.Player;
            }
            if (player == null) return;

            // Re-assert mute / volume once an audio output actually exists.
            try { player.Mute = session.Options.Mute; } catch { }
            try { player.Volume = VolumeToVlc(session.Options.Volume); } catch { }

            var log = false;
            lock (_gate)
            {
                if (_disposed || _session != session || !session.Active || session.PlayingLogged) return;
                session.PlayingLogged = true;
                log = true;
            }

            if (log)
            {
                var audioTracks = -1;
                var mute = false;
                var volume = -1;
                long length = 0;
                try { audioTracks = player.AudioTrackCount; } catch { }
                try { mute = player.Mute; } catch { }
                try { volume = player.Volume; } catch { }
                try { length = player.Length; } catch { }
                LogInfo($"VLC 进入 Playing：{Path.GetFileName(session.FilePath)}；音频轨={audioTracks}；Mute={mute}；" +
                        $"Volume={volume}；时长={(length > 0 ? length / 1000.0 : 0):0.000}s。");
            }
        }
        catch (Exception ex)
        {
            LogWarn("处理 VLC Playing 事件时出错：" + ex.Message);
        }
    }

    private void OnCleanup(PlaybackSession session)
    {
        // Buffers intentionally live until ShutdownSessionLocked: VLC may call the format
        // callback several times while probing decoders (DX11 -> DXA9 -> I420).
    }

    private IntPtr OnLock(PlaybackSession session, IntPtr planes)
    {
        try
        {
            IntPtr buffer;
            lock (_gate) { buffer = session.Buffer; }
            if (buffer == IntPtr.Zero) return IntPtr.Zero;
            Marshal.WriteIntPtr(planes, buffer);
            return buffer;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private uint OnFormat(PlaybackSession session, IntPtr chromaPointer, ref uint width, ref uint height,
        ref uint pitches, ref uint lines)
    {
        try
        {
            var inFourcc = ReadFourcc(chromaPointer);
            var track = TryReadVideoTrack(session.Media);

            uint outWidth = width;
            uint outHeight = height;

            // VLC hands us the decoder-aligned size (e.g. 1920x1090 for a 1920x1080 H.264
            // clip). Asking for the track's real pixel size makes swscale crop/pad to the
            // exact source size; the host then applies SAR (DisplayAspect) itself.
            if (track is { } t && t.Width > 0 && t.Height > 0 && t.Orientation == VideoOrientation.TopLeft)
            {
                outWidth = (uint)t.Width;
                outHeight = (uint)t.Height;
            }

            var pitch = (long)outWidth * 4;
            var byteCount = pitch * outHeight;
            if (outWidth < 1 || outHeight < 1 || outWidth > 16384 || outHeight > 16384 ||
                byteCount <= 0 || byteCount > MaxFrameBufferBytes)
            {
                LogWarn($"LibVLC 视频格式无效或过大：{outWidth}x{outHeight}（输入 {inFourcc}），拒绝该格式。");
                return 0;
            }

            lock (_gate)
            {
                if (_disposed || _session != session || !session.Active || session.StopRequested) return 0;

                if (session.Buffer == IntPtr.Zero || byteCount > session.BufferCapacity)
                {
                    var newBuffer = Marshal.AllocHGlobal((IntPtr)byteCount);
                    session.AllocatedBuffers.Add(newBuffer);
                    session.Buffer = newBuffer;
                    session.BufferCapacity = (int)byteCount;
                }

                session.OutputWidth = (int)outWidth;
                session.OutputHeight = (int)outHeight;
                session.Pitch = (int)pitch;
                session.InputWidth = (int)width;
                session.InputHeight = (int)height;
                session.InputChroma = inFourcc;
                session.HasVideoFormat = true;
                session.FormatEpoch++;

                if (track is { } info)
                {
                    var (sarNum, sarDen) = NormalizeAspectRatio(info.SarNum, info.SarDen);
                    session.SarNum = sarNum;
                    session.SarDen = sarDen;
                    session.FpsNum = (int)Math.Min(info.FpsNum, int.MaxValue);
                    session.FpsDen = (int)Math.Min(info.FpsDen, int.MaxValue);
                    session.CodecFourcc = FourccToText(info.Codec);
                }

                try
                {
                    var duration = session.Media?.Duration ?? 0;
                    if (duration > 0) session.DurationSeconds = duration / 1000.0;
                }
                catch { /* duration is best effort */ }
            }

            // "BGRA" is accepted by the VLC 3.0.24 vmem display module for every tested
            // codec (H.264, VP9, MPEG-4 Part 2). On little-endian Windows the in-memory
            // byte order is B,G,R,A - exactly what the host's Bgra32 texture expects.
            // Verified with pure red/green/blue fixtures: red -> (0,0,254,255).
            WriteFourcc(chromaPointer, "BGRA");
            width = outWidth;
            height = outHeight;
            pitches = (uint)pitch;
            lines = outHeight;
            return 1; // one memory buffer
        }
        catch (Exception ex)
        {
            LogError("VLC 视频格式回调异常：" + ex.Message, ex);
            return 0;
        }
    }

    private unsafe void OnDisplay(PlaybackSession session, IntPtr picture)
    {
        try
        {
            Monitor.Enter(_renderLock);
            try
            {
                IVideoFrameSink sink;
                IntPtr buffer;
                int pitch, width, height, epoch;

                lock (_gate)
                {
                    // After Stop/End/new Play this is false: never touch the sink again.
                    if (_disposed || _session != session || !session.Active || session.StopRequested) return;
                    buffer = session.Buffer;
                    pitch = session.Pitch;
                    width = session.OutputWidth;
                    height = session.OutputHeight;
                    epoch = session.FormatEpoch;
                    sink = session.Sink;
                }

                if (buffer == IntPtr.Zero || pitch <= 0 || width <= 0 || height <= 0) return;
                var byteLength = checked(pitch * height);

                bool sinkAccepted;
                try
                {
                    sinkAccepted = sink.RenderCpu(new ReadOnlySpan<byte>((void*)buffer, byteLength), pitch,
                        new VideoFrameInfo(width, height, FramePixelFormat.Bgra32));
                }
                catch (Exception ex)
                {
                    sinkAccepted = false;
                    LogSinkErrorOnce(session, ex);
                }

                lock (_gate)
                {
                    if (_disposed || _session != session || !session.Active) return;
                    session.FramesRendered++;
                    if (!sinkAccepted) session.FramesSinkRejected++;

                    if (session.FormatEpoch == epoch && session.NotifiedEpoch != epoch &&
                        session.PendingOpenEpoch != epoch)
                    {
                        session.PendingOpenEpoch = epoch;
                        session.OpenTimer = new Timer(_ => OnMediaOpenedTimer(session, epoch), null,
                            MediaOpenedDelayMs, Timeout.Infinite);
                    }
                }
            }
            finally
            {
                Monitor.Exit(_renderLock);
            }
        }
        catch (Exception ex)
        {
            LogError("VLC 视频显示回调异常：" + ex.Message, ex);
        }
    }

    private void LogSinkErrorOnce(PlaybackSession session, Exception ex)
    {
        var shouldLog = false;
        lock (_gate)
        {
            if (!session.SinkErrorLogged)
            {
                session.SinkErrorLogged = true;
                shouldLog = true;
            }
        }
        if (shouldLog) LogError("IVideoFrameSink.RenderCpu 抛出异常（后续不再重复记录）：" + ex.Message, ex);
    }

    // ---------------------------------------------------------------------
    //  MediaOpened (format known + first frame delivered)
    // ---------------------------------------------------------------------

    private void OnMediaOpenedTimer(PlaybackSession session, int epoch)
    {
        try
        {
            LocalMediaInfo? info;
            string? logText = null;
            lock (_opLock)
            {
                lock (_gate)
                {
                    if (_disposed || _session != session || !session.Active || session.StopRequested) return;
                    if (session.FormatEpoch != epoch || session.PendingOpenEpoch != epoch) return;

                    info = BuildMediaInfoLocked(session);
                    var signature = FormatSignature(session, info.IsHardwareDecoding);

                    session.PendingOpenEpoch = -1;
                    session.NotifiedEpoch = epoch;

                    // VLC probes several decoder formats in a row at startup (DX11, DXA9,
                    // then I420). Only a format that really delivered frames reaches this
                    // timer, and repeated identical announcements without new frames are
                    // coalesced. A real resolution change or a re-opened format after
                    // frames were rendered raises a fresh MediaOpened with updated counts.
                    if (signature == session.LastNotifiedSignature &&
                        session.FramesRendered == session.FramesAtLastNotification)
                    {
                        return;
                    }

                    session.LastNotifiedSignature = signature;
                    session.FramesAtLastNotification = session.FramesRendered;
                    _currentMedia = info;

                    logText = $"MediaOpened：{info.FileName} {info.Width}x{info.Height} SAR {info.SarNumerator}:{info.SarDenominator} " +
                              $"帧率 {info.SourceFrameRate:0.###}fps；编码 {info.CodecLabel}；时长 {info.DurationSeconds:0.###}s；" +
                              $"解码器 {info.DecoderLabel}；已送帧 {info.FramesRendered}；VLC 输入格式 {session.InputChroma}。";
                }

                if (logText != null) LogInfo(logText);
                RaiseMediaOpenedLocked(info);
            }
        }
        catch (Exception ex)
        {
            LogError("派发 MediaOpened 时出错：" + ex.Message, ex);
        }
    }

    private LocalMediaInfo BuildMediaInfoLocked(PlaybackSession session)
    {
        var duration = session.DurationSeconds;
        if (duration <= 0)
        {
            try
            {
                var d = session.Media?.Duration ?? 0;
                if (d > 0) duration = d / 1000.0;
            }
            catch { }
            if (duration <= 0)
            {
                try
                {
                    var length = session.Player?.Length ?? 0;
                    if (length > 0) duration = length / 1000.0;
                }
                catch { }
            }
        }

        var fps = session.FpsDen > 0 ? session.FpsNum / (double)session.FpsDen : 0;
        if (fps <= 0)
        {
            try
            {
                var playerFps = session.Player?.Fps ?? 0;
                if (playerFps > 0) fps = playerFps;
            }
            catch { }
        }

        return new LocalMediaInfo
        {
            FilePath = session.FilePath,
            Width = session.OutputWidth,
            Height = session.OutputHeight,
            SarNumerator = session.SarNum,
            SarDenominator = session.SarDen,
            IsHardwareDecoding = session.HwDetected,
            DecoderLabel = BuildDecoderLabel(session),
            CodecLabel = BuildCodecLabel(session.CodecFourcc),
            DurationSeconds = duration,
            SourceFrameRate = fps,
            FramesRendered = session.FramesRendered,
        };
    }

    private static string BuildDecoderLabel(PlaybackSession session)
    {
        if (session.HwDetected)
        {
            return string.IsNullOrWhiteSpace(session.HwBackend)
                ? "LibVLC 硬件解码"
                : "LibVLC 硬件解码（" + session.HwBackend + "）";
        }

        return session.Options.Decoder == DecoderPreference.SoftwareOnly
            ? "LibVLC 软件解码（vmem 回调，强制软件）"
            : "LibVLC 软件解码（vmem 回调，Auto 硬解回退）";
    }

    private static string FormatSignature(PlaybackSession session, bool hardware)
    {
        return string.Create(CultureInfo.InvariantCulture,
            $"{session.OutputWidth}x{session.OutputHeight}|sar {session.SarNum}:{session.SarDen}|fps {session.FpsNum}/{session.FpsDen}|{session.CodecFourcc}|{(hardware ? "hw" : "sw")}|{session.Options.Decoder}");
    }

    // ---------------------------------------------------------------------
    //  Terminal transitions (all called with _opLock held)
    // ---------------------------------------------------------------------

    private void HandleEndReached(PlaybackSession session)
    {
        try
        {
            lock (_opLock)
            {
                bool loop;
                bool noFrames;
                lock (_gate)
                {
                    if (_disposed || _session != session || !session.Active || session.StopRequested ||
                        session.EndedClaimed || session.FailedClaimed) return;
                    loop = session.Options.Loop;
                    noFrames = session.FramesRendered == 0;
                }

                // A file VLC could not demux/decode still fires Playing -> EndReached (with
                // zero frames) instead of EncounteredError. Report that as Failed, not Ended.
                if (noFrames)
                {
                    FailSessionLocked(session, BuildFailureMessage(session, "播放结束时没有收到任何视频帧"));
                    return;
                }

                if (loop)
                {
                    // With :input-repeat=<huge> EndReached normally never fires. If a
                    // demuxer still ends the input, restart the same media as a safety net.
                    bool restarted;
                    try
                    {
                        var player = session.Player;
                        var media = session.Media;
                        restarted = player != null && media != null && player.Play(media);
                    }
                    catch (Exception ex)
                    {
                        LogWarn("循环播放重新启动时出错：" + ex.Message);
                        restarted = false;
                    }
                    if (!restarted)
                    {
                        FailSessionLocked(session, $"循环播放重新启动失败：{Path.GetFileName(session.FilePath)}。");
                    }
                    return;
                }

                long frames;
                lock (_gate)
                {
                    session.Active = false;
                    session.EndedClaimed = true;
                    if (_session == session) _session = null;
                    frames = session.FramesRendered;
                }

                ShutdownSessionLocked(session);
                LogInfo($"本地文件播放结束：{Path.GetFileName(session.FilePath)}（累计送帧 {frames}）。");
                RaiseEndedLocked();
            }
        }
        catch (Exception ex)
        {
            LogError("处理 VLC 播放结束事件时出错：" + ex.Message, ex);
        }
    }

    private void HandleEncounteredError(PlaybackSession session)
    {
        try
        {
            lock (_opLock)
            {
                lock (_gate)
                {
                    if (_disposed || _session != session || !session.Active || session.StopRequested ||
                        session.FailedClaimed || session.EndedClaimed) return;
                }
                FailSessionLocked(session, BuildFailureMessage(session, "VLC 报告解码或播放错误"));
            }
        }
        catch (Exception ex)
        {
            LogError("处理 VLC 错误事件时出错：" + ex.Message, ex);
        }
    }

    private void HandleLoopRepeatWithoutFrames(PlaybackSession session)
    {
        try
        {
            lock (_opLock)
            {
                lock (_gate)
                {
                    if (_disposed || _session != session || !session.Active || session.StopRequested ||
                        session.FailedClaimed || session.EndedClaimed) return;
                    if (session.FramesRendered > 0) return;
                }
                // Invalid input + input-repeat spins the input thread without ever firing
                // EndReached ("repeating the same input (999999999...)"). Catch it at the
                // first repeat, before it becomes a busy loop.
                FailSessionLocked(session, BuildFailureMessage(session, "循环重试开始前仍未解码出任何视频帧"));
            }
        }
        catch (Exception ex)
        {
            LogWarn("处理循环重复事件时出错：" + ex.Message);
        }
    }

    private void OnFirstFrameWatchdog(PlaybackSession session)
    {
        try
        {
            lock (_opLock)
            {
                lock (_gate)
                {
                    if (_disposed || _session != session || !session.Active || session.StopRequested ||
                        session.FailedClaimed || session.EndedClaimed) return;
                    if (session.FramesRendered > 0) return;
                }
                FailSessionLocked(session, BuildFailureMessage(session, "等待 15 秒仍未收到任何视频帧"));
            }
        }
        catch (Exception ex)
        {
            LogWarn("处理首帧超时时出错：" + ex.Message);
        }
    }

    /// <summary>Fails the current session, shuts it down and raises Failed exactly once.</summary>
    private void FailSessionLocked(PlaybackSession session, string message)
    {
        lock (_gate)
        {
            if (_disposed || session.StopRequested || session.FailedClaimed || session.EndedClaimed) return;
            if (_session != session)
            {
                // Already superseded: never raise events for an old session.
                session.Active = false;
                session.StopRequested = true;
                return;
            }
            session.FailedClaimed = true;
            session.Active = false;
            _session = null;
            _currentMedia = null;
        }

        ShutdownSessionLocked(session);
        LogError(message);
        RaiseFailedLocked(message);
    }

    private void FailStartupLocked(PlaybackSession session, string message)
    {
        lock (_gate)
        {
            session.Active = false;
            session.StopRequested = true;
            session.FailedClaimed = true;
            if (_session == session) _session = null;
            _currentMedia = null;
        }
        ShutdownSessionLocked(session);
        RaiseFailureLocked(message);
    }

    private string BuildFailureMessage(PlaybackSession session, string detail)
    {
        var name = Path.GetFileName(session.FilePath);
        string? vlcDetail = null;
        long frames;
        lock (_gate)
        {
            frames = session.FramesRendered;
            if (session.RecentErrors.Count > 0) vlcDetail = session.RecentErrors[^1];
        }

        var core = frames > 0
            ? $"播放本地视频「{name}」时发生解码错误：视频数据无法继续解码。"
            : $"无法播放本地视频「{name}」：格式不受支持、文件已损坏，或文件中没有可显示的视频流。";

        var builder = new StringBuilder(core);
        if (!string.IsNullOrWhiteSpace(detail)) builder.Append('（').Append(detail).Append('）');
        if (!string.IsNullOrWhiteSpace(vlcDetail))
        {
            builder.Append(" VLC：").Append(Shorten(vlcDetail.Trim().Replace('\r', ' ').Replace('\n', ' '), 220));
        }
        return builder.ToString();
    }

    // ---------------------------------------------------------------------
    //  LibVLC log handling (log events are delivered asynchronously by LibVLCSharp)
    // ---------------------------------------------------------------------

    private void OnVlcLog(object? sender, LogEventArgs e)
    {
        try
        {
            if (!ReferenceEquals(sender, _libVlc)) return;
            var message = e.Message;
            if (string.IsNullOrEmpty(message)) return;

            if (_traceVlcLogs) LogInfo($"[vlc:{e.Level}] {message.Trim()}");

            // avcodec logs "Using <backend> for hardware decoding" only when a hardware
            // decoder really initialises. With vmem CPU callbacks VLC 3.0.24 falls back to
            // I420 software decoding, so this line does not appear (see README / test report).
            if (message.Contains("for hardware decoding", StringComparison.Ordinal))
            {
                HandleHardwareEvidence(message);
                return;
            }

            if (message.Contains("repeating the same input", StringComparison.Ordinal))
            {
                PlaybackSession? candidate = null;
                lock (_gate)
                {
                    var session = _session;
                    if (session != null && session.Active && session.Options.Loop && session.FramesRendered == 0)
                        candidate = session;
                }
                if (candidate != null)
                    ThreadPool.QueueUserWorkItem(_ => HandleLoopRepeatWithoutFrames(candidate));
                return;
            }

            if (e.Level == LogLevel.Error)
            {
                lock (_gate)
                {
                    var session = _session;
                    if (session != null && session.Active)
                    {
                        if (session.RecentErrors.Count >= 16) session.RecentErrors.RemoveAt(0);
                        session.RecentErrors.Add(message.Trim());
                    }
                }
            }
        }
        catch
        {
            // Logging must never break native callbacks.
        }
    }

    private void HandleHardwareEvidence(string message)
    {
        try
        {
            var text = message.Trim();
            var backend = text;
            const string prefix = "Using ";
            const string suffix = " for hardware decoding";
            var start = text.IndexOf(prefix, StringComparison.Ordinal);
            var end = text.IndexOf(suffix, StringComparison.Ordinal);
            if (start >= 0 && end > start + prefix.Length)
                backend = text.Substring(start + prefix.Length, end - start - prefix.Length).Trim();

            LocalMediaInfo? updated = null;
            lock (_opLock)
            {
                if (_disposed) return;
                var first = false;
                lock (_gate)
                {
                    var session = _session;
                    if (session == null || !session.Active || session.StopRequested || session.HwDetected) return;
                    session.HwDetected = true;
                    session.HwBackend = Shorten(backend, 80);
                    first = true;
                    if (session.NotifiedEpoch == session.FormatEpoch && session.FormatEpoch > 0)
                    {
                        updated = BuildMediaInfoLocked(session);
                        _currentMedia = updated;
                    }
                }

                if (first) LogInfo("[VLC] " + text);
                if (updated != null)
                {
                    // Hardware evidence arrived after the first announcement: refresh it.
                    RaiseMediaOpenedLocked(updated);
                }
            }
        }
        catch (Exception ex)
        {
            LogWarn("处理 VLC 硬件解码日志时出错：" + ex.Message);
        }
    }

    // ---------------------------------------------------------------------
    //  Event invocation (callers hold _opLock; handlers are isolated)
    // ---------------------------------------------------------------------

    private void RaiseMediaOpenedLocked(LocalMediaInfo info)
    {
        var handlers = MediaOpened;
        if (handlers == null) return;
        foreach (var raw in handlers.GetInvocationList())
        {
            try { ((EventHandler<LocalMediaInfo>)raw)(this, info); }
            catch (Exception ex) { LogError("MediaOpened 事件处理程序抛出异常：" + ex.Message, ex); }
        }
    }

    private void RaiseEndedLocked()
    {
        var handlers = Ended;
        if (handlers == null) return;
        foreach (var raw in handlers.GetInvocationList())
        {
            try { ((EventHandler)raw)(this, EventArgs.Empty); }
            catch (Exception ex) { LogError("Ended 事件处理程序抛出异常：" + ex.Message, ex); }
        }
    }

    private void RaiseFailedLocked(string message)
    {
        var handlers = Failed;
        if (handlers == null) return;
        foreach (var raw in handlers.GetInvocationList())
        {
            try { ((EventHandler<string>)raw)(this, message); }
            catch (Exception ex) { LogError("Failed 事件处理程序抛出异常：" + ex.Message, ex); }
        }
    }

    private void RaiseFailureLocked(string message)
    {
        LogError(message);
        RaiseFailedLocked(message);
    }

    // ---------------------------------------------------------------------
    //  Small helpers
    // ---------------------------------------------------------------------

    private readonly record struct SourceTrackInfo(
        int Width,
        int Height,
        uint SarNum,
        uint SarDen,
        uint FpsNum,
        uint FpsDen,
        uint Codec,
        VideoOrientation Orientation);

    private SourceTrackInfo? TryReadVideoTrack(Media? media)
    {
        if (media == null) return null;
        try
        {
            var tracks = media.Tracks;
            if (tracks == null) return null;
            for (var i = 0; i < tracks.Length; i++)
            {
                var track = tracks[i];
                if (track.TrackType != TrackType.Video) continue;
                var video = track.Data.Video;
                return new SourceTrackInfo(
                    (int)Math.Min(video.Width, 65536u),
                    (int)Math.Min(video.Height, 65536u),
                    video.SarNum,
                    video.SarDen,
                    video.FrameRateNum,
                    video.FrameRateDen,
                    track.Codec,
                    video.Orientation);
            }
        }
        catch (Exception ex)
        {
            LogWarn("读取 VLC 媒体轨信息失败：" + ex.Message);
        }
        return null;
    }

    private static string ReadFourcc(IntPtr pointer)
    {
        var bytes = new byte[4];
        Marshal.Copy(pointer, bytes, 0, 4);
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] < 32 || bytes[i] > 126) bytes[i] = (byte)'?';
        }
        return Encoding.ASCII.GetString(bytes);
    }

    private static void WriteFourcc(IntPtr pointer, string fourcc)
    {
        var bytes = Encoding.ASCII.GetBytes(fourcc.PadRight(4).Substring(0, 4));
        Marshal.Copy(bytes, 0, pointer, 4);
    }

    private static string FourccToText(uint codec)
    {
        var bytes = BitConverter.GetBytes(codec);
        var chars = new char[4];
        for (var i = 0; i < 4; i++)
        {
            var b = bytes[i];
            chars[i] = b >= 32 && b < 127 ? (char)b : '?';
        }
        return new string(chars).TrimEnd('?', ' ', '\0');
    }

    private static string BuildCodecLabel(string fourcc)
    {
        switch (fourcc.Trim().ToLowerInvariant())
        {
            case "h264":
            case "avc1":
            case "x264":
                return "H.264 (h264)";
            case "hevc":
            case "hvc1":
            case "hev1":
                return "H.265/HEVC (hevc)";
            case "vp90":
                return "VP9 (VP90)";
            case "vp80":
                return "VP8 (VP80)";
            case "av01":
                return "AV1 (av01)";
            case "mp4v":
                return "MPEG-4 Part 2 (mp4v)";
            case "mjpg":
            case "mjpeg":
                return "Motion JPEG (mjpeg)";
            case "wmv3":
                return "Windows Media Video 9 (wmv3)";
            case "":
                return "";
            default:
                return fourcc;
        }
    }

    private static (int Num, int Den) NormalizeAspectRatio(uint numerator, uint denominator)
    {
        if (numerator == 0 || denominator == 0) return (1, 1);

        uint a = numerator, b = denominator;
        while (b != 0)
        {
            var t = a % b;
            a = b;
            b = t;
        }
        if (a == 0) return (1, 1);

        var n = numerator / a;
        var d = denominator / a;
        if (n == 0 || d == 0 || n > 100000 || d > 100000) return (1, 1);
        return ((int)n, (int)d);
    }

    private static int VolumeToVlc(double volume)
    {
        if (double.IsNaN(volume)) return 0;
        var clamped = Math.Clamp(volume, 0.0, 1.0);
        return (int)Math.Round(clamped * 100.0, MidpointRounding.AwayFromZero);
    }

    private static string DecoderText(DecoderPreference decoder) =>
        decoder == DecoderPreference.SoftwareOnly ? "SoftwareOnly" : "Auto";

    private static string FormatVolume(double volume) =>
        double.IsNaN(volume) ? "NaN" : Math.Clamp(volume, 0.0, 1.0).ToString("0.###", CultureInfo.InvariantCulture);

    private static string Shorten(string text, int max)
    {
        if (text.Length <= max) return text;
        return text.Substring(0, max - 1) + "…";
    }

    private void LogInfo(string message)
    {
        try { _log.Info(message); } catch { }
    }

    private void LogWarn(string message)
    {
        try { _log.Warn(message); } catch { }
    }

    private void LogError(string message, Exception? exception = null)
    {
        try { _log.Error(message, exception); } catch { }
    }

    private sealed class NullAppLog : IAppLog
    {
        public static readonly NullAppLog Instance = new();
        public string LogDirectory => Path.GetTempPath();
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
