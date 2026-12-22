using System.Diagnostics;
using System.IO;
using Usb3Video.Core.Analytics;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;
using Usb3Video.Core.Services;
using Usb3Video.FilePlayback;
using Usb3Video.Media;

namespace Usb3Video.App.Services;

/// <summary>
/// Orchestrates device discovery, format probing, capture sessions, hot-plug recovery and audio.
/// All public members are safe to call from the UI thread; Media Foundation work runs on a worker.
/// </summary>
public sealed class PlaybackCoordinator : IPlayerHost, IStandbyGalleryHost, IDisposable
{
    private readonly IAppLog _log;
    private readonly SettingsStore _store;
    private readonly IAudioEngine _audio;
    private readonly Action<Action> _dispatch;
    private readonly object _gate = new();
    private readonly object _workerStateGate = new();
    private readonly ManualResetEventSlim _workerDone = new(true);
    private readonly StandbyLibrary _standbyLibrary;
    private readonly IFilePlaybackEngine _fileEngine;
    private readonly IFilePlaybackEngine _standbyVideoEngine;
    private readonly CoordinatorFrameObserver _frameObserver;
    private readonly CoordinatorSignalObserver _signalObserver;
    private readonly VlcInputPassthrough _localVlcPassthrough;
    private readonly DisplaySleepPreventer _keepAwake;

    private AppSettings _settings;
    private Timer? _timer;
    private GraphicsDeviceContext? _gfx;
    private IVideoFrameSink? _sink;
    private MediaFoundationCaptureSession? _session;
    private CaptureRuntimeInfo? _runtime;
    private IReadOnlyList<CaptureDeviceInfo> _devices = Array.Empty<CaptureDeviceInfo>();
    private DeviceFormatProbe? _probe;
    private CaptureDeviceInfo? _currentDevice;
    private CaptureMode? _selectedMode;
    private PlaybackPhase _phase = PlaybackPhase.Searching;
    private string _headline = "正在查找视频输入设备…";
    private string? _detail = "等待 USB 采集卡、摄像机或摄像头接入";
    private string _notice = "";
    private string? _lastSignalBannerSignature;
    private DateTime _lastSignalBannerUtc = DateTime.MinValue;
    private string? _gpuName;
    private int _sessionGeneration;
    private int _consecutiveFailures;
    private DateTime _nextAttemptUtc = DateTime.MinValue;
    private bool _started;
    private bool _hasVideoTarget;
    private volatile bool _workerRunning;
    private volatile bool _workPending;
    private volatile bool _disposed;
    private bool _restartRequested = true;
    private bool _forceProbe = true;
    private bool _audioDirty = true;

    private D3D11VideoPresenter? _presenter;
    private StandbyOverlaySink? _overlaySink;
    private SignalDetector _signalDetector;
    private SignalStatus _signalStatus = new();
    private PlaybackMode _playbackMode = PlaybackMode.Capture;
    private string? _localFilePath;
    private LocalMediaInfo? _localMedia;
    private string? _localError;
    private bool _localStarted;
    private bool _localRestartRequested;
    private bool _localEngineStopPending;
    private long _localPlaybackGeneration;
    private volatile bool _standbyShowing;
    private string? _standbyLabel;
    private StandbyItem? _standbyActiveItem;
    private string? _standbyConfigSignature;
    private double _standbyAspect = 16.0 / 9.0;
    private string? _standbyVideoPath;
    private LocalMediaInfo? _standbyVideoInfo;
    private CancellationTokenSource? _standbyAnimCts;
    private long _standbyGeneration;
    private volatile string? _standbyVideoFailure;
#if FRAME_RATE_BETA
    private FrameRateAnalyzer? _frameRateAnalyzer;
    #pragma warning disable CS0414
    private FrameRateReading _frameRateReading = new();
    #pragma warning restore CS0414
#endif

    // Experimental native-resolution analyser. Frames arrive on the presenter render thread; the
    // heavy down/up-sampling work runs on the thread pool with a single-slot latest-frame queue.
    private readonly CoordinatorResolutionObserver _resolutionObserver;
    private readonly NativeResolutionAnalyzer _nativeResolutionAnalyzer;
    private readonly object _resolutionAnalysisGate = new();
    private byte[]? _resolutionFrameBuffer;
    private int _resolutionBusy;
    private int _resolutionGeneration;
    private int _nativeResetPending;
    private volatile NativeResolutionReading _nativeResolutionReading = new() { IsAnalyzing = true, StateLabel = "分析中…" };
    private volatile string _lastNativeLogLabel = "";

    public PlaybackCoordinator(
        IAppLog log,
        SettingsStore store,
        AppSettings initialSettings,
        IAudioEngine audio,
        Action<Action>? uiDispatch = null)
    {
        _log = log;
        _localVlcPassthrough = new VlcInputPassthrough(log);
        _keepAwake = new DisplaySleepPreventer(log);
        _store = store;
        _settings = initialSettings.Clone();
        _settings.Normalize();
        _audio = audio;
        _dispatch = uiDispatch ?? (action => action());
        _audio.StatusChanged += OnAudioStatusChanged;
        _standbyLibrary = new StandbyLibrary(log);
        _signalDetector = new SignalDetector(BuildSignalOptions(_settings));
        _fileEngine = new HybridFilePlaybackEngine(log, () => _presenter?.HostWindowHandle ?? IntPtr.Zero);
        _standbyVideoEngine = new VlcFilePlaybackEngine(log);
        _frameObserver = new CoordinatorFrameObserver(this);
        _signalObserver = new CoordinatorSignalObserver(this);
        _resolutionObserver = new CoordinatorResolutionObserver(this);
        _nativeResolutionAnalyzer = new NativeResolutionAnalyzer(new NativeResolutionOptions { SampleSize = 512, MaxSpectra = 8 });
        _fileEngine.MediaOpened += OnLocalMediaOpened;
        _fileEngine.Ended += OnLocalEnded;
        _fileEngine.Failed += OnLocalFailed;
        _standbyVideoEngine.MediaOpened += OnStandbyVideoMediaOpened;
        _standbyVideoEngine.Failed += OnStandbyVideoFailed;
        _standbyVideoEngine.Ended += OnStandbyVideoEnded;
#if FRAME_RATE_BETA
        _frameRateAnalyzer = new FrameRateAnalyzer(BuildFrameRateOptions(_settings));
#endif
    }

    public event Action<CaptureMode>? SelectedModeChanged;
    public event Action<double>? DisplayAspectChanged;
    public event Action<string>? SettingsChanged;
    public event Action? StateChanged;

    /// <summary>
    /// Raised (on the UI dispatcher) when a capture signal becomes active or the video source /
    /// capture mode changes, carrying the brief info shown in the TV-style top-right banner.
    /// </summary>
    public event Action<SignalInfo>? SignalInfoChanged;

    AppSettings IPlayerHost.Settings => GetSettingsSnapshot();
    PlaybackStatus IPlayerHost.Status => Status;

    public PlaybackStatus Status
    {
        get { lock (_gate) return BuildStatusLocked(); }
    }

    public AppSettings GetSettingsSnapshot()
    {
        lock (_gate) return _settings.Clone();
    }

    public IReadOnlyList<CaptureDeviceInfo> Devices
    {
        get { lock (_gate) return _devices.ToArray(); }
    }

    public DeviceFormatProbe? Probe
    {
        get { lock (_gate) return _probe; }
    }

    public CaptureRuntimeInfo? Runtime
    {
        get { lock (_gate) return _runtime; }
    }

    public CaptureMode? SelectedMode
    {
        get { lock (_gate) return _runtime?.Mode ?? _selectedMode; }
    }

    public CaptureDeviceInfo? CurrentDevice
    {
        get { lock (_gate) return _currentDevice; }
    }

    public string Notice
    {
        get { lock (_gate) return _notice; }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _started) return;
            _started = true;
            _timer = new Timer(_ => OnTimer(), null, 600, 500);
        }
        _log.Info("播放协调器已启动。");
        KickWorker();
    }

    public void AttachVideo(GraphicsDeviceContext gfx, IVideoFrameSink sink)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _gfx = gfx;
            _sink = sink;
            _presenter = sink as D3D11VideoPresenter;
            _overlaySink = _presenter is null ? null : new StandbyOverlaySink(_presenter);
            _gpuName = gfx.AdapterName;
            _hasVideoTarget = true;
            _restartRequested = true;
            _nextAttemptUtc = DateTime.MinValue;
            _audioDirty = true;
        }
        var mode = _selectedMode;
        if (mode is not null) sink.UpdateColorTransform(ColorResolver.Resolve(mode, _settings.Video.ColorSpace, _settings.Video.ColorRange));
        sink.SetBufferProfile(_settings.Video.Buffering);
        AttachCaptureObserver();
        KickWorker();
    }

    public PlaybackStatus GetStatusSnapshot() => Status;

    public IReadOnlyList<AudioDeviceInfo> GetAudioOutputDevices()
    {
        try { return _audio.GetOutputDevices(); }
        catch (Exception ex)
        {
            _log.Warn("枚举音频输出设备失败：" + ex.Message);
            return Array.Empty<AudioDeviceInfo>();
        }
    }

    public IReadOnlyList<AudioDeviceInfo> GetAudioInputDevices()
    {
        try { return _audio.GetInputDevices(); }
        catch (Exception ex)
        {
            _log.Warn("枚举音频输入设备失败：" + ex.Message);
            return Array.Empty<AudioDeviceInfo>();
        }
    }

    private PlaybackStatus BuildStatusLocked()
    {
        if (_playbackMode == PlaybackMode.LocalFile)
        {
            var localInfo = _localMedia;
            return new PlaybackStatus
            {
                PlaybackMode = PlaybackMode.LocalFile,
                Phase = _phase,
                Headline = _headline,
                Detail = _detail,
                LocalMedia = localInfo,
                DecoderName = localInfo?.DecoderLabel,
                IsHardwareDecoding = localInfo?.IsHardwareDecoding ?? false,
                IsAudioActive = _localStarted,
                AudioSummary = "本地文件音轨（系统默认输出）",
                IsTopmost = _settings.Window.Topmost,
                GpuName = _gpuName,
                FramesRendered = localInfo?.FramesRendered ?? 0,
            };
        }
        var mode = _runtime?.Mode ?? _selectedMode;
        var audio = _audio.Status;
        string? colorSummary = null;
        if (mode is not null)
        {
            var transform = ColorResolver.Resolve(mode, _settings.Video.ColorSpace, _settings.Video.ColorRange);
            var shaderPath = _runtime is not null
                ? _runtime.FramePixelFormat == FramePixelFormat.Nv12
                : mode.Format is VideoFormatKind.Mjpeg or VideoFormatKind.H264 or VideoFormatKind.Hevc or VideoFormatKind.Nv12;
            colorSummary = shaderPath
                ? transform.Summary + (transform.IsManualOverride ? "（手动）" : "（自动）")
                : "GPU 自动转换（RGB 路径）";
        }

        var audioSummary = !_settings.Audio.Enabled
            ? "已关闭"
            : audio.IsRunning
                ? $"{(string.IsNullOrWhiteSpace(audio.InputName) ? "音频输入设备" : audio.InputName)} → {(string.IsNullOrWhiteSpace(audio.OutputName) ? "系统默认输出" : audio.OutputName)}"
                : audio.Message;

        return new PlaybackStatus
        {
            Phase = _phase,
            Headline = _headline,
            Detail = _detail,
            DeviceName = _currentDevice?.Name,
            Mode = mode,
            DecoderName = _runtime?.DecoderName,
            IsHardwareDecoding = _runtime?.IsHardwareDecoding ?? false,
            ColorSummary = colorSummary,
            IsAudioActive = audio.IsRunning,
            AudioSummary = audioSummary,
            DeviceIsExperimental = _currentDevice is { IsExperimental: true },
            IsTopmost = _settings.Window.Topmost,
            GpuName = _gpuName,
            FramesRendered = _session?.FramesRendered ?? 0,
            PlaybackMode = PlaybackMode.Capture,
            IsStandbyShowing = _standbyShowing,
            StandbyLabel = _standbyShowing ? _standbyLabel : null,
        };
    }

    public void UpdateSettings(Action<AppSettings> mutate, string reason)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        bool kick = false;
        AppSettings? next = null;
        bool applyColor = false;
        bool applyBufferProfile = false;
        BufferProfile bufferProfile = BufferProfile.Balanced;
        ColorTransform colorTransform = default;
        SignalDetector? rebuiltDetector = null;
#if FRAME_RATE_BETA
        bool reconfigureFrameRate = false;
#endif
        lock (_gate)
        {
            if (_disposed) return;
            next = _settings.Clone();
            mutate(next);
            next.Normalize();

            var oldSettings = _settings;
            var isLocal = _playbackMode == PlaybackMode.LocalFile;
            var videoChanged = CaptureAffectingChange(_settings.Video, next.Video);
            var decoderChanged = _settings.Video.Decoder != next.Video.Decoder;
            var deviceChanged = !string.Equals(_settings.Video.DeviceSymbolicLink, next.Video.DeviceSymbolicLink, StringComparison.OrdinalIgnoreCase);
            var audioChanged = !AudioEquals(_settings.Audio, next.Audio);
            var bufferingChanged = _settings.Video.Buffering != next.Video.Buffering;
            var colorChanged = _settings.Video.ColorSpace != next.Video.ColorSpace || _settings.Video.ColorRange != next.Video.ColorRange;
            var standbyChanged = _settings.Standby.Enabled != next.Standby.Enabled
                || !string.Equals(_settings.Standby.ActiveItemId ?? "", next.Standby.ActiveItemId ?? "", StringComparison.Ordinal)
                || Math.Abs(_settings.Standby.BlankThresholdSeconds - next.Standby.BlankThresholdSeconds) > 1e-6;
#if FRAME_RATE_BETA
            var frameRateChanged = _settings.FrameRate.Enabled != next.FrameRate.Enabled
                || _settings.FrameRate.Sensitivity != next.FrameRate.Sensitivity
                || Math.Abs(_settings.FrameRate.WindowSeconds - next.FrameRate.WindowSeconds) > 1e-6
                || _settings.FrameRate.NativeResolutionEnabled != next.FrameRate.NativeResolutionEnabled;
#endif
            var reconnect = string.Equals(reason, "reconnect", StringComparison.OrdinalIgnoreCase);

            _settings = next;
            if (isLocal)
            {
                // Capture settings are stored while a local file plays and applied when capture resumes.
                // Decoder/audio changes restart the local file so the new choice takes effect immediately.
                if (decoderChanged || audioChanged)
                {
                    _localRestartRequested = true;
                    kick = true;
                }
                if (videoChanged && !decoderChanged) kick = true;
            }
            else
            {
                if (videoChanged || reconnect)
                {
                    _restartRequested = true;
                    _nextAttemptUtc = DateTime.MinValue;
                    _consecutiveFailures = 0;
                    kick = true;
                }
                if (deviceChanged || reconnect)
                {
                    _forceProbe = true;
                    if (!string.Equals(next.Video.DeviceSymbolicLink, _currentDevice?.SymbolicLink, StringComparison.OrdinalIgnoreCase))
                        _selectedMode = null;
                }
                if (audioChanged)
                {
                    _audioDirty = true;
                    kick = true;
                }
                if (bufferingChanged)
                {
                    applyBufferProfile = true;
                    bufferProfile = next.Video.Buffering;
                }
                if (colorChanged)
                {
                    var mode = _runtime?.Mode ?? _selectedMode;
                    if (mode is not null)
                    {
                        colorTransform = ColorResolver.Resolve(mode, next.Video.ColorSpace, next.Video.ColorRange);
                        applyColor = true;
                    }
                    kick = true;
                }
            }
            if (standbyChanged)
            {
                kick = true;
                if (Math.Abs(_settings.Standby.BlankThresholdSeconds - oldSettings.Standby.BlankThresholdSeconds) > 1e-6)
                {
                    rebuiltDetector = new SignalDetector(BuildSignalOptions(next));
                }
            }
#if FRAME_RATE_BETA
            if (frameRateChanged)
            {
                reconfigureFrameRate = true;
                kick = true;
            }
#endif
            if (!string.IsNullOrWhiteSpace(reason) && reason.StartsWith("mode", StringComparison.OrdinalIgnoreCase))
                _nextAttemptUtc = DateTime.MinValue;

            TrySaveLocked();
        }
        if (rebuiltDetector is not null)
        {
            lock (_gate)
            {
                _signalDetector = rebuiltDetector;
                _signalStatus = rebuiltDetector.Status;
            }
        }
        if (applyBufferProfile) _sink?.SetBufferProfile(bufferProfile);
        if (applyColor) _sink?.UpdateColorTransform(colorTransform);
#if FRAME_RATE_BETA
        if (reconfigureFrameRate) ReconfigureFrameRateFromSettings();
#endif
        if (next is not null) _localVlcPassthrough.HideCursor = next.Window.AutoHideCursor;
        if (kick) KickWorker();
        _dispatch(() =>
        {
            SettingsChanged?.Invoke(reason);
            StateChanged?.Invoke();
        });
    }

    public void UpdateWindowBounds(double left, double top, double width, double height)
    {
        lock (_gate)
        {
            if (_disposed || !_settings.Window.RememberBounds) return;
            _settings.Window.Left = left;
            _settings.Window.Top = top;
            _settings.Window.Width = width;
            _settings.Window.Height = height;
            TrySaveLocked();
        }
    }

    public void SelectMode(CaptureMode mode)
    {
        ArgumentNullException.ThrowIfNull(mode);
        UpdateSettings(s => s.Video.ModeKey = mode.Key, "mode");
    }

    public void SelectAutomaticMode() => UpdateSettings(s => s.Video.ModeKey = "", "mode-auto");

    public void SelectDevice(CaptureDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);
        UpdateSettings(s =>
        {
            s.Video.DeviceSymbolicLink = device.SymbolicLink;
            s.Video.DeviceName = device.Name;
            s.Video.ModeKey = "";
        }, "device");
    }

    public void RequestReconnect() => UpdateSettings(_ => { }, "reconnect");

    public void ShowNotificationInMenu(string message)
    {
        lock (_gate) _notice = message ?? "";
        NotifyStateChanged();
    }

    // ---------------------------------------------------------------------------------------------
    // Local-file playback (only entered explicitly from the right-click menu)
    // ---------------------------------------------------------------------------------------------

    public PlaybackMode PlaybackMode
    {
        get { lock (_gate) return _playbackMode; }
    }

    public LocalMediaInfo? LocalMedia
    {
        get { lock (_gate) return _localMedia; }
    }

    public string? LocalFilePath
    {
        get { lock (_gate) return _localFilePath; }
    }

    public SignalStatus SignalStatus
    {
        get { lock (_gate) return _signalStatus; }
    }

    public bool IsStandbyShowing => _standbyShowing;

    /// <summary>Keeps VLC's direct-render child windows click-through after creation/resize.</summary>
    public void EnsureLocalInputPassthrough()
    {
        if (_playbackMode != PlaybackMode.LocalFile) return;
        var presenter = _presenter;
        if (presenter is not null)
        {
            try { _localVlcPassthrough.Install(presenter.HostWindowHandle); } catch { }
        }
    }

    public void PlayLocalFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ShowNotificationInMenu("找不到要播放的视频文件");
            return;
        }
        lock (_gate)
        {
            if (_disposed) return;
            _playbackMode = PlaybackMode.LocalFile;
            _localFilePath = path;
            _localMedia = null;
            _localError = null;
            _localStarted = false;
            _localRestartRequested = true;
            _localPlaybackGeneration++;
            _restartRequested = false;
            _forceProbe = false;
            _phase = PlaybackPhase.Connecting;
            _headline = "正在打开本地视频…";
            _detail = Path.GetFileName(path);
            _notice = "";
            UpdateKeepAwakeLocked();
        }
        _log.Info($"打开本地文件：{path}");
        ResetNativeResolution();
        KickWorker();
        NotifyStateChanged();
    }

    public void ExitLocalPlayback()
    {
        double aspect;
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.LocalFile) return;
            _playbackMode = PlaybackMode.Capture;
            _localFilePath = null;
            _localMedia = null;
            _localError = null;
            _localStarted = false;
            _localRestartRequested = false;
            _localEngineStopPending = true;
            _localPlaybackGeneration++;
            _restartRequested = true;
            _forceProbe = false;
            _nextAttemptUtc = DateTime.MinValue;
            _consecutiveFailures = 0;
            _phase = PlaybackPhase.Connecting;
            _headline = "正在恢复采集卡播放…";
            _detail = "已退出本地文件播放";
            _audioDirty = true;
            _signalDetector.Reset();
            _signalStatus = _signalDetector.Status;
#if FRAME_RATE_BETA
            _frameRateAnalyzer?.Reset();
            _frameRateReading = _frameRateAnalyzer?.Current ?? new();
#endif
            aspect = CaptureDisplayAspectLocked();
            UpdateKeepAwakeLocked();
        }
        _log.Info("退出本地文件播放，恢复采集卡。");
        ResetNativeResolution();
        RaiseDisplayAspect(aspect);
        NotifyStateChanged();
        KickWorker();
    }

    private double CaptureDisplayAspectLocked()
    {
        var mode = _runtime?.Mode ?? _selectedMode;
        var aspect = mode?.DisplayAspect ?? 16.0 / 9.0;
        return double.IsFinite(aspect) && aspect > 0.05 ? aspect : 16.0 / 9.0;
    }

    /// <summary>Call with _gate held (or before worker access). Cheap: only wakes a guard thread when the mask changes.</summary>
    private void UpdateKeepAwakeLocked()
    {
        if (_disposed) return;
        _keepAwake.Set(KeepAwakeReason.CaptureSignal,
            _playbackMode == PlaybackMode.Capture && _signalStatus.Presence == SignalPresence.Present);
        _keepAwake.Set(KeepAwakeReason.LocalPlayback, _playbackMode == PlaybackMode.LocalFile);
    }

    // ---------------------------------------------------------------------------------------------
    // Standby gallery host
    // ---------------------------------------------------------------------------------------------

    public IReadOnlyList<StandbyItem> StandbyItems => _standbyLibrary.Items;

    public string ActiveStandbyId
    {
        get { lock (_gate) return _settings.Standby.ActiveItemId ?? ""; }
    }

    public string GetStandbyThumbnailPath(StandbyItem item) => _standbyLibrary.GetThumbnailPath(item);

    public string GetBuiltinStandbyThumbnailPath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "standby_default_thumb.png");
        return File.Exists(path) ? path : "";
    }

    public string? GetStandbyMediaPath(StandbyItem item) => _standbyLibrary.GetMediaPath(item);

    public StandbyItem? ImportStandbyFile(string sourcePath, out string? error)
    {
        var item = _standbyLibrary.Import(sourcePath, out error);
        if (item is not null)
        {
            NotifyStateChanged();
            if (_standbyShowing) KickWorker();
        }
        return item;
    }

    public bool RemoveStandbyItem(string id)
    {
        bool active;
        lock (_gate) active = string.Equals(_settings.Standby.ActiveItemId, id, StringComparison.Ordinal);
        if (!_standbyLibrary.Remove(id)) return false;
        if (active) UpdateSettings(s => s.Standby.ActiveItemId = "", "standby-remove");
        else
        {
            NotifyStateChanged();
            if (_standbyShowing) KickWorker();
        }
        return true;
    }

    public void ApplyStandby(string itemId)
    {
        itemId ??= "";
        UpdateSettings(s => s.Standby.ActiveItemId = itemId, "standby");
        KickWorker();
    }

    // ---------------------------------------------------------------------------------------------
    // Signal / frame-rate analysis plumbing
    // ---------------------------------------------------------------------------------------------

    private static SignalDetectorOptions BuildSignalOptions(AppSettings settings) => new()
    {
        BlankThresholdSeconds = settings.Standby.BlankThresholdSeconds,
        FrameStallTimeoutSeconds = 2.5,
    };

    public void AttachCaptureObserver()
    {
        var presenter = _presenter;
        if (presenter is null) return;
        bool local;
#if FRAME_RATE_BETA
        bool frameRateEnabled;
        bool nativeResolutionEnabled;
#endif
        lock (_gate)
        {
            local = _playbackMode == PlaybackMode.LocalFile;
#if FRAME_RATE_BETA
            frameRateEnabled = _settings.FrameRate.Enabled;
            nativeResolutionEnabled = frameRateEnabled && _settings.FrameRate.NativeResolutionEnabled;
#endif
        }
        try
        {
            // Signal detection always gets its own high-resolution (480×270) stream at a relaxed interval.
            // Frame-rate analysis keeps the original 160×90 raster and samples every presented frame when
            // enabled, so increasing signal sampling detail does not disturb the fps/HUD calibrations.
            presenter.SignalIntervalMs = 150;
            presenter.SignalObserver = local ? null : _signalObserver;
#if FRAME_RATE_BETA
            presenter.AnalysisIntervalMs = frameRateEnabled ? 0 : 150;
            presenter.FrameObserver = (local || !frameRateEnabled) ? null : _frameObserver;
            presenter.ResolutionIntervalMs = 700;
            presenter.ResolutionObserver = (local || !nativeResolutionEnabled) ? null : _resolutionObserver;
#else
            presenter.AnalysisIntervalMs = 150;
            presenter.FrameObserver = null;
            presenter.ResolutionObserver = null;
#endif
        }
        catch (Exception ex)
        {
            _log.Warn("配置视频分析观察器失败：" + ex.Message);
        }
    }

    /// <summary>Called synchronously from the presenter's render thread with a 480×270 BGRA signal sample.</summary>
    private void OnCaptureSample(ReadOnlySpan<byte> bgra, int width, int height, double timestampSeconds)
    {
        var kick = false;
        SignalInfo? signalInfo = null;
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.Capture) return;
            var previous = _signalDetector.Status.Presence;
            _signalStatus = _signalDetector.ProcessFrame(bgra, width, height, timestampSeconds);
            UpdateKeepAwakeLocked();
            if (_signalStatus.Presence != previous)
            {
                kick = true;
                var transition = _signalStatus;
                _log.Info($"信号检测：{previous} → {transition.Presence}（{transition.Reason}）；亮度均值 {transition.MeanLuma:F1}，标准差 {transition.LumaStdDev:F1}，全黑像素占比 {transition.BlackPixelFraction:P1}，空白帧={transition.IsBlankFrame}，采样 {width}×{height}。");
                if (previous != SignalPresence.Present && _signalStatus.Presence == SignalPresence.Present)
                    signalInfo = BuildCaptureSignalInfoLocked();
                if (_signalStatus.Presence != SignalPresence.Present)
                    ResetNativeResolution();
            }
        }
        if (signalInfo is not null) EmitSignalInfo(signalInfo);
        if (kick) KickWorker();
    }

    /// <summary>Called synchronously from the presenter's render thread with a 512×512 native-pixel crop.</summary>
    private void OnResolutionSample(ReadOnlySpan<byte> bgra, int width, int height, double timestampSeconds)
    {
        if (_disposed || _playbackMode != PlaybackMode.Capture) return;
        int outputWidth, outputHeight;
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.Capture) return;
            if (!_settings.FrameRate.Enabled || !_settings.FrameRate.NativeResolutionEnabled) return;
            if (_standbyShowing || _signalStatus.Presence != SignalPresence.Present) return;
            var mode = _runtime?.Mode ?? _selectedMode;
            if (mode is null || mode.Width <= 0 || mode.Height <= 0) return;
            outputWidth = mode.Width;
            outputHeight = mode.Height;
        }

        if (Interlocked.CompareExchange(ref _resolutionBusy, 1, 0) != 0) return; // previous frame still analysing
        try
        {
            var length = width * height * 4;
            if (length <= 0 || bgra.Length < length)
            {
                Interlocked.Exchange(ref _resolutionBusy, 0);
                return;
            }
            if (_resolutionFrameBuffer is null || _resolutionFrameBuffer.Length != length)
                _resolutionFrameBuffer = new byte[length];
            bgra.Slice(0, length).CopyTo(_resolutionFrameBuffer);
            var generation = Volatile.Read(ref _resolutionGeneration);
            ThreadPool.QueueUserWorkItem(_ => ProcessResolutionFrame(_resolutionFrameBuffer, width, height, outputWidth, outputHeight, generation));
        }
        catch
        {
            Interlocked.Exchange(ref _resolutionBusy, 0);
        }
    }

    private void ProcessResolutionFrame(byte[] frame, int width, int height, int outputWidth, int outputHeight, int generation)
    {
        try
        {
            NativeResolutionReading? reading = null;
            lock (_resolutionAnalysisGate)
            {
                if (Interlocked.Exchange(ref _nativeResetPending, 0) != 0)
                    _nativeResolutionAnalyzer.Reset();
                if (_disposed || generation != Volatile.Read(ref _resolutionGeneration)) return;
                reading = _nativeResolutionAnalyzer.ProcessFrame(frame, width, height, outputWidth, outputHeight);
            }
            if (reading is not null && generation == Volatile.Read(ref _resolutionGeneration))
            {
                _nativeResolutionReading = reading;
                if (reading.HasEstimate)
                {
                    var label = reading.DetailLabel;
                    if (!string.Equals(label, _lastNativeLogLabel, StringComparison.Ordinal))
                    {
                        _lastNativeLogLabel = label;
                        _log.Info($"原生分辨率估计：{label}（输出 {reading.OutputWidth}×{reading.OutputHeight}）");
                    }
                }
            }
        }
        catch
        {
            // Analysis is best-effort and must never affect capture.
        }
        finally
        {
            Interlocked.Exchange(ref _resolutionBusy, 0);
        }
    }

    private void ResetNativeResolution()
    {
        Interlocked.Increment(ref _resolutionGeneration);
        Interlocked.Exchange(ref _nativeResetPending, 1);
        _lastNativeLogLabel = "";
        _nativeResolutionReading = new NativeResolutionReading { IsAnalyzing = true, StateLabel = "分析中…" };
    }

    public NativeResolutionReading NativeResolutionReading => _nativeResolutionReading;

    private SignalInfo? BuildCaptureSignalInfoLocked()
    {
        var runtime = _runtime ?? _session?.RuntimeInfo;
        var mode = runtime?.Mode ?? _selectedMode;
        if (mode is null) return null;

        var transform = ColorResolver.Resolve(mode, _settings.Video.ColorSpace, _settings.Video.ColorRange);
        var shaderPath = runtime is not null
            ? runtime.FramePixelFormat == FramePixelFormat.Nv12
            : mode.Format is VideoFormatKind.Mjpeg or VideoFormatKind.H264 or VideoFormatKind.Hevc or VideoFormatKind.Nv12;

        double? bitrate;
        bool estimated;
        if (mode.AverageBitrate is > 0)
        {
            bitrate = mode.AverageBitrate.Value;
            estimated = false;
        }
        else
        {
            double measured = _session?.MeasuredBitsPerSecond ?? 0;
            bitrate = measured > 0 ? measured : EstimateRawBitsPerSecond(mode, runtime);
            estimated = true;
        }

        return new SignalInfo
        {
            SourceKindLabel = "当前视频信号",
            SourceName = _currentDevice?.Name ?? "",
            Width = mode.Width,
            Height = mode.Height,
            FrameRate = mode.FrameRate,
            FormatLabel = mode.FormatLabel,
            BitrateBitsPerSecond = bitrate,
            IsBitrateEstimated = estimated,
            ColorSummary = shaderPath ? transform.Summary : "GPU 自动转换",
            DecoderSummary = runtime?.DecoderName,
            IsExperimental = _currentDevice is { IsExperimental: true },
        };
    }

    private static double? EstimateRawBitsPerSecond(CaptureMode mode, CaptureRuntimeInfo? runtime)
    {
        if (!double.IsFinite(mode.FrameRate) || mode.FrameRate <= 0) return null;
        int width = runtime is { OutputWidth: > 0 } ? runtime.OutputWidth : mode.Width;
        int height = runtime is { OutputHeight: > 0 } ? runtime.OutputHeight : mode.Height;
        if (width <= 0 || height <= 0) return null;
        double bytesPerFrame = runtime?.FramePixelFormat == FramePixelFormat.Bgra32
            ? (double)width * height * 4
            : (double)width * height * 1.5;
        return bytesPerFrame * 8.0 * mode.FrameRate;
    }

    private static SignalInfo BuildLocalSignalInfo(LocalMediaInfo info)
    {
        double? bitrate = null;
        try
        {
            if (info.DurationSeconds > 0.2 && File.Exists(info.FilePath))
            {
                long bytes = new FileInfo(info.FilePath).Length;
                if (bytes > 0) bitrate = bytes * 8.0 / info.DurationSeconds;
            }
        }
        catch
        {
            // File size is best-effort metadata only.
        }

        string format = string.IsNullOrWhiteSpace(info.CodecLabel) ? "本地视频" : info.CodecLabel;
        string? extra = info.DurationSeconds > 0
            ? $"时长 {TimeSpan.FromSeconds(info.DurationSeconds):hh\\:mm\\:ss}"
            : null;
        return new SignalInfo
        {
            SourceKindLabel = "本地文件",
            SourceName = info.FileName,
            Width = info.Width,
            Height = info.Height,
            FrameRate = info.SourceFrameRate,
            FormatLabel = format,
            BitrateBitsPerSecond = bitrate,
            IsBitrateEstimated = bitrate is not null,
            ColorSummary = null,
            DecoderSummary = info.DecoderLabel,
            ExtraSummary = extra,
        };
    }

    private void EmitSignalInfo(SignalInfo info)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var now = DateTime.UtcNow;
            if (string.Equals(info.Signature, _lastSignalBannerSignature, StringComparison.Ordinal) &&
                (now - _lastSignalBannerUtc).TotalMilliseconds < 1200)
                return;
            _lastSignalBannerSignature = info.Signature;
            _lastSignalBannerUtc = now;
        }
        _log.Info($"信号信息：{info.SourceKindLabel} {info.SourceName} · {info.ResolutionLabel} · {info.FrameRateLabel} · {info.FormatLabel} · 码率 {info.BitrateLabel}");
        _dispatch(() =>
        {
            if (!_disposed) SignalInfoChanged?.Invoke(info);
        });
    }

    /// <summary>Called synchronously from the presenter's render thread with a 160×90 frame-rate sample.</summary>
    private void OnFrameRateSample(ReadOnlySpan<byte> bgra, int width, int height, double timestampSeconds)
    {
#if FRAME_RATE_BETA
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.Capture || !_settings.FrameRate.Enabled || _frameRateAnalyzer is null) return;
            _frameRateReading = _frameRateAnalyzer.ProcessFrame(bgra, width, height, timestampSeconds);
        }
#endif
    }

    private void RaiseDisplayAspect(double aspect)
    {
        if (!double.IsFinite(aspect) || aspect < 0.05) aspect = 16.0 / 9.0;
        _dispatch(() =>
        {
            if (!_disposed) DisplayAspectChanged?.Invoke(aspect);
        });
    }

#if FRAME_RATE_BETA
    public FrameRateReading FrameRateReading
    {
        get { lock (_gate) return _frameRateReading; }
    }

    public bool IsFrameRateMonitorEnabled
    {
        get { lock (_gate) return _settings.FrameRate.Enabled; }
    }

    public void ResetFrameRateReading()
    {
        lock (_gate)
        {
            _frameRateAnalyzer?.Reset();
            _frameRateReading = _frameRateAnalyzer?.Current ?? new FrameRateReading();
        }
        ResetNativeResolution();
        NotifyStateChanged();
    }

    private static FrameRateAnalyzerOptions BuildFrameRateOptions(AppSettings settings) => new()
    {
        WindowSeconds = settings.FrameRate.WindowSeconds,
        Sensitivity = settings.FrameRate.Sensitivity,
    };

    private void ReconfigureFrameRateFromSettings()
    {
        var presenter = _presenter;
        ResetNativeResolution();
        lock (_gate)
        {
            _frameRateAnalyzer = new FrameRateAnalyzer(BuildFrameRateOptions(_settings));
            _frameRateReading = _frameRateAnalyzer.Current;
        }
        if (presenter is not null)
        {
            // Re-attaches both observers (high-resolution signal sampler and the fps sampler) from settings.
            AttachCaptureObserver();
        }
    }
#endif

    private sealed class CoordinatorFrameObserver : IVideoFrameObserver
    {
        private readonly PlaybackCoordinator _owner;
        public CoordinatorFrameObserver(PlaybackCoordinator owner) => _owner = owner;
        public void OnSampledFrame(ReadOnlySpan<byte> bgra, int width, int height, double timestampSeconds)
            => _owner.OnFrameRateSample(bgra, width, height, timestampSeconds);
    }

    private sealed class CoordinatorSignalObserver : IVideoFrameObserver
    {
        private readonly PlaybackCoordinator _owner;
        public CoordinatorSignalObserver(PlaybackCoordinator owner) => _owner = owner;
        public void OnSampledFrame(ReadOnlySpan<byte> bgra, int width, int height, double timestampSeconds)
            => _owner.OnCaptureSample(bgra, width, height, timestampSeconds);
    }

    private sealed class CoordinatorResolutionObserver : IVideoFrameObserver
    {
        private readonly PlaybackCoordinator _owner;
        public CoordinatorResolutionObserver(PlaybackCoordinator owner) => _owner = owner;
        public void OnSampledFrame(ReadOnlySpan<byte> bgra, int width, int height, double timestampSeconds)
            => _owner.OnResolutionSample(bgra, width, height, timestampSeconds);
    }

    private static bool CaptureAffectingChange(VideoSettings old, VideoSettings current) =>
        !string.Equals(old.ModeKey, current.ModeKey, StringComparison.OrdinalIgnoreCase)
        || old.Decoder != current.Decoder
        || !string.Equals(old.DeviceSymbolicLink, current.DeviceSymbolicLink, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(old.DeviceName, current.DeviceName, StringComparison.OrdinalIgnoreCase);

    private static bool AudioEquals(AudioSettings a, AudioSettings b) =>
        a.Enabled == b.Enabled
        && string.Equals(a.PreferredInputName, b.PreferredInputName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.InputDeviceId, b.InputDeviceId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.OutputDeviceId, b.OutputDeviceId, StringComparison.Ordinal)
        && Math.Abs(a.Volume - b.Volume) < 0.0001
        && a.Buffering == b.Buffering;

    private void TrySaveLocked()
    {
        try
        {
            _store.Save(_settings);
        }
        catch (Exception ex)
        {
            _notice = "保存设置失败：" + ex.Message;
            _log.Warn("保存设置失败：" + ex.Message);
        }
    }

    private void OnTimer()
    {
        if (_disposed) return;
        KickWorker();
    }

    private void OnAudioStatusChanged(object? sender, AudioStatus status)
    {
        if (_disposed) return;
        NotifyStateChanged();
    }

    private void NotifyStateChanged()
    {
        if (_disposed) return;
        _dispatch(() =>
        {
            if (!_disposed) StateChanged?.Invoke();
        });
    }

    private void KickWorker()
    {
        lock (_workerStateGate)
        {
            if (_disposed) return;
            _workPending = true;
            if (_workerRunning) return;
            _workerRunning = true;
            _workerDone.Reset();
        }
        Task.Run(WorkerLoop);
    }

    private void WorkerLoop()
    {
        while (true)
        {
            lock (_workerStateGate)
            {
                if (_disposed || !_workPending)
                {
                    _workerRunning = false;
                    _workerDone.Set();
                    return;
                }
                _workPending = false;
            }

            try
            {
                DoWork();
            }
            catch (Exception ex)
            {
                _log.Error("后台播放协调任务失败", ex);
                lock (_gate)
                {
                    _phase = PlaybackPhase.Error;
                    _headline = "播放管线遇到错误";
                    _detail = ex.Message;
                    _restartRequested = true;
                    _nextAttemptUtc = DateTime.UtcNow.AddSeconds(3);
                }
                NotifyStateChanged();
            }
        }
    }

    private void DoWork()
    {
        PlaybackMode mode;
        lock (_gate)
        {
            if (_disposed) return;
            mode = _playbackMode;
        }
        if (mode == PlaybackMode.LocalFile)
        {
            DoLocalWork();
            return;
        }

        // Finish stopping a local-file engine on this worker thread (never from a VLC callback thread).
        bool stopLocalEngine;
        lock (_gate)
        {
            stopLocalEngine = _localEngineStopPending;
            _localEngineStopPending = false;
        }
        if (stopLocalEngine)
        {
            try { _fileEngine.Stop(); }
            catch (Exception ex) { _log.Warn("停止本地播放引擎失败：" + ex.Message); }
            _localVlcPassthrough.Reset();
            AttachCaptureObserver();
            var buffering = _settings.Video.Buffering;
            try { _sink?.SetBufferProfile(buffering); } catch { }
        }

        AudioSettings audioSnapshot;
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.Capture) return;
            audioSnapshot = _settings.Clone().Audio;
        }

        bool applyAudio;
        lock (_gate)
        {
            if (_playbackMode != PlaybackMode.Capture) return;
            // Before the presenter/video target exists (coordinator.Start runs ahead of D3D11
            // creation) don't spend the worker on WASAPI startup; AttachVideo kicks us again,
            // and audio is then applied after opening capture so it can't delay the first frame.
            applyAudio = _hasVideoTarget
                && (_audioDirty
                    || (_settings.Audio.Enabled && !_audio.Status.IsRunning)
                    || (!_settings.Audio.Enabled && _audio.Status.IsRunning));
        }
        // Signal/FPS watchdog ticks. Presenter frames update the detectors on the capture thread;
        // these periodic calls make "no frames at all" and static-scene states advance even when the
        // card stops delivering samples.
        var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.Capture) return;
            var previousPresence = _signalDetector.Status.Presence;
            _signalStatus = _signalDetector.ProcessNoFrame(now);
            UpdateKeepAwakeLocked();
            if (_signalStatus.Presence != previousPresence)
            {
                _log.Info($"信号检测（无帧计时）：{previousPresence} → {_signalStatus.Presence}（{_signalStatus.Reason}）；距上次帧 {_signalStatus.SecondsSinceLastFrame:F1}s，空白持续 {_signalStatus.BlankForSeconds:F1}s。");
                if (_signalStatus.Presence != SignalPresence.Present)
                    ResetNativeResolution();
            }
#if FRAME_RATE_BETA
            if (_frameRateAnalyzer is not null) _frameRateReading = _frameRateAnalyzer.ProcessNoFrame(now);
#endif
        }
        EvaluateStandby();

        bool doVideo;
        lock (_gate)
        {
            doVideo = _started && _hasVideoTarget && !_disposed
                && _playbackMode == PlaybackMode.Capture
                && (_restartRequested || _session is null)
                && DateTime.UtcNow >= _nextAttemptUtc;
        }
        if (doVideo) RestartVideo();

        // Start/reconfigure audio after opening the capture pipeline: audio device setup can
        // take several hundred ms (occasionally seconds on a cold WASAPI endpoint) and must
        // not hold back the first video frame or the initial device probe. Still re-check the
        // mode because RestartVideo may have yielded to a local-playback request dispatched
        // from the UI thread while it was running.
        if (applyAudio)
        {
            bool stillCapture;
            lock (_gate) stillCapture = !_disposed && _playbackMode == PlaybackMode.Capture;
            if (stillCapture)
            {
                try
                {
                    _audio.ApplySettings(audioSnapshot);
                    lock (_gate) _audioDirty = false;
                }
                catch (Exception ex)
                {
                    _log.Warn("应用音频设置失败：" + ex.Message);
                }
            }
        }
    }

    private void DoLocalWork()
    {
        // Dispose any capture session that was still running when local playback was requested.
        MediaFoundationCaptureSession? oldSession;
        lock (_gate)
        {
            oldSession = _session;
            _session = null;
            _runtime = null;
        }
        if (oldSession is not null)
        {
            try { oldSession.Dispose(); }
            catch (Exception ex) { _log.Warn("释放采集会话（切换本地播放）时出错：" + ex.Message); }
        }

        if (_standbyShowing) StopStandbyCore(restoreCaptureAspect: false);

        bool audioDirty;
        lock (_gate) audioDirty = _audioDirty;
        if (_audio.Status.IsRunning || audioDirty)
        {
            try
            {
                var off = _settings.Clone().Audio;
                off.Enabled = false;
                _audio.ApplySettings(off);
                lock (_gate) _audioDirty = false;
            }
            catch (Exception ex) { _log.Warn("停止采集卡音频（切换本地播放）时出错：" + ex.Message); }
        }

        var presenter = _presenter;
        if (presenter is not null)
        {
            try
            {
                if (presenter.FrameObserver is not null) presenter.FrameObserver = null;
                if (presenter.SignalObserver is not null) presenter.SignalObserver = null;
                if (presenter.StandbyOverride) presenter.StandbyOverride = false;
            }
            catch (Exception ex) { _log.Warn("切到本地播放时重置呈现器状态失败：" + ex.Message); }
        }
        if (presenter is not null)
        {
            try { _localVlcPassthrough.Install(presenter.HostWindowHandle); } catch { }
        }

        bool start = false;
        string? path = null;
        AppSettings? snapshot = null;
        long generation = 0;
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.LocalFile) return;
            if (_localRestartRequested)
            {
                start = true;
                path = _localFilePath;
                snapshot = _settings.Clone();
                generation = _localPlaybackGeneration;
                _localRestartRequested = false;
                _localStarted = false;
            }
        }
        if (!start || path is null || snapshot is null) return;
        _localVlcPassthrough.HideCursor = snapshot.Window.AutoHideCursor;

        try { _fileEngine.Stop(); } catch (Exception ex) { _log.Warn("停止旧的本地播放失败：" + ex.Message); }
        _localVlcPassthrough.Reset();
        if (presenter is null)
        {
            lock (_gate)
            {
                if (generation == _localPlaybackGeneration && _playbackMode == PlaybackMode.LocalFile)
                {
                    _localError = "视频呈现器尚未就绪";
                    _phase = PlaybackPhase.Error;
                    _headline = "无法播放本地视频";
                    _detail = _localError;
                }
            }
            _dispatch(() =>
            {
                ShowNotificationInMenu("本地文件播放失败：视频呈现器尚未就绪");
                ExitLocalPlayback();
            });
            return;
        }

        bool ok = false;
        string? error = null;
        try
        {
            var options = new FilePlaybackOptions(
                snapshot.Video.Decoder,
                Loop: false,
                Mute: false,
                Volume: snapshot.Audio.Volume);
            ok = _fileEngine.Play(path, options, presenter);
            if (!ok) error = "无法启动播放引擎（请确认 libvlc 运行库完整）";
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _log.Warn("启动本地文件播放失败：" + ex.Message);
        }

        lock (_gate)
        {
            if (generation != _localPlaybackGeneration || _playbackMode != PlaybackMode.LocalFile) return;
            _localStarted = ok;
            if (!ok)
            {
                _localError = error ?? "本地播放引擎启动失败";
                _phase = PlaybackPhase.Error;
                _headline = "无法播放本地文件";
                _detail = _localError;
            }
            else if (_localMedia is null)
            {
                _phase = PlaybackPhase.Connecting;
                _headline = "正在读取视频文件…";
                _detail = Path.GetFileName(path);
            }
        }
        if (!ok)
        {
            _dispatch(() =>
            {
                ShowNotificationInMenu("本地文件播放失败：" + (error ?? "未知错误"));
                ExitLocalPlayback();
            });
        }
        else
        {
            try { _localVlcPassthrough.Install(presenter.HostWindowHandle); } catch { }
            NotifyStateChanged();
        }
    }

    private static string StandbySignature(AppSettings settings)
        => (settings.Standby.ActiveItemId ?? "") + "|" + settings.Standby.Enabled;

    private void EvaluateStandby()
    {
        SignalStatus signal;
        AppSettings snapshot;
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.Capture) return;
            signal = _signalStatus;
            snapshot = _settings.Clone();
        }

        var failure = Interlocked.Exchange(ref _standbyVideoFailure, null);
        if (failure is not null && _standbyShowing)
        {
            _log.Warn("待机视频播放失败，回退到内置待机画面：" + failure);
            var fallbackSig = StandbySignature(snapshot) + "|builtin-fallback";
            EnterStandby(snapshot, fallbackSig, forceBuiltIn: true);
            return;
        }

        var shouldShow = snapshot.Standby.Enabled && signal.Presence == SignalPresence.Absent;
        if (shouldShow)
        {
            var signature = StandbySignature(snapshot);
            if (!_standbyShowing || !string.Equals(_standbyConfigSignature, signature, StringComparison.Ordinal))
                EnterStandby(snapshot, signature);
        }
        else if (_standbyShowing)
        {
            StopStandbyCore(restoreCaptureAspect: true);
        }
    }

    private void EnterStandby(AppSettings snapshot, string signature, bool forceBuiltIn = false)
    {
        var presenter = _presenter;
        var overlay = _overlaySink;
        if (presenter is null || overlay is null) return;

        if (_standbyShowing) StopStandbyCore(restoreCaptureAspect: false);

        StandbyItem? item = null;
        if (!forceBuiltIn)
        {
            var id = snapshot.Standby.ActiveItemId ?? "";
            if (!string.IsNullOrEmpty(id))
            {
                item = _standbyLibrary.Find(id);
                if (item is null || _standbyLibrary.GetMediaPath(item) is null)
                {
                    _log.Warn($"待机画面历史项不可用（{id}），回退到内置待机画面。");
                    item = null;
                }
            }
        }

        StandbyImageSequence? builtIn = null;
        StandbyImageSequence? sequence = null;
        StandbyItem? videoItem = null;
        if (item is not null && item.Kind == StandbyMediaKind.Video)
        {
            videoItem = item;
            try { builtIn = StandbyImageSequence.LoadBuiltIn(); }
            catch (Exception ex) { _log.Warn("加载内置待机画面失败：" + ex.Message); }
            sequence = builtIn;
        }
        else if (item is not null)
        {
            try { sequence = StandbyImageSequence.Load(_standbyLibrary.GetMediaPath(item)!); }
            catch (Exception ex)
            {
                _log.Warn($"加载待机画面失败（{item.DisplayName}）：{ex.Message}，回退到内置待机画面。");
                item = null;
                sequence = null;
            }
        }
        if (sequence is null)
        {
            try { sequence = builtIn ?? StandbyImageSequence.LoadBuiltIn(); }
            catch (Exception ex)
            {
                _log.Warn("内置待机画面也无法加载：" + ex.Message);
                return;
            }
            item = null;
            videoItem = null;
        }

        long generation;
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.Capture) return;
            _standbyGeneration++;
            generation = _standbyGeneration;
            _standbyShowing = true;
            _standbyActiveItem = videoItem ?? item;
            _standbyLabel = videoItem?.DisplayName ?? item?.DisplayName ?? "内置待机画面";
            _standbyConfigSignature = signature;
            _standbyAspect = sequence.DisplayAspect;
            _standbyVideoPath = null;
            _standbyVideoInfo = null;
        }
        overlay.Enabled = true;
        presenter.StandbyOverride = true;
        try
        {
            overlay.RenderCpu(sequence.Frames[0].Bgra, sequence.Width * 4,
                new VideoFrameInfo(sequence.Width, sequence.Height, FramePixelFormat.Bgra32));
        }
        catch (Exception ex) { _log.Warn("呈现待机画面失败：" + ex.Message); }

        _log.Info($"采集卡无信号：显示待机画面（{_standbyLabel}，{sequence.Width}×{sequence.Height}）。");
        RaiseDisplayAspect(sequence.DisplayAspect);
        NotifyStateChanged();

        if (videoItem is not null && !forceBuiltIn)
        {
            var path = _standbyLibrary.GetMediaPath(videoItem);
            if (path is not null)
            {
                lock (_gate)
                {
                    if (generation != _standbyGeneration || _playbackMode != PlaybackMode.Capture) return;
                    _standbyVideoPath = path;
                }
                bool started = false;
                try
                {
                    started = _standbyVideoEngine.Play(path,
                        new FilePlaybackOptions(DecoderPreference.Auto, Loop: true, Mute: true, Volume: 0),
                        overlay);
                }
                catch (Exception ex) { _log.Warn("启动待机视频失败：" + ex.Message); }
                if (!started)
                {
                    lock (_gate)
                    {
                        if (generation == _standbyGeneration)
                        {
                            _standbyVideoPath = null;
                            _standbyActiveItem = null;
                            _standbyLabel = "内置待机画面";
                            _standbyAspect = sequence.DisplayAspect;
                            _standbyConfigSignature = signature + "|builtin-fallback";
                        }
                    }
                    _log.Warn("待机视频无法启动，保留内置待机画面。");
                    RaiseDisplayAspect(sequence.DisplayAspect);
                    NotifyStateChanged();
                }
                return;
            }
        }

        if (sequence.IsAnimated)
            StartStandbyAnimation(sequence, generation);
    }

    private void StartStandbyAnimation(StandbyImageSequence sequence, long generation)
    {
        var overlay = _overlaySink;
        if (overlay is null) return;
        var cts = new CancellationTokenSource();
        _standbyAnimCts?.Cancel();
        _standbyAnimCts = cts;
        var token = cts.Token;
        var frames = sequence.Frames;
        var width = sequence.Width;
        var height = sequence.Height;
        _ = Task.Run(async () =>
        {
            try
            {
                var index = 1 % frames.Count;
                while (!token.IsCancellationRequested)
                {
                    var frame = frames[index];
                    await Task.Delay(frame.DelayMs, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested || !overlay.Enabled) return;
                    lock (_gate)
                    {
                        if (generation != _standbyGeneration || !_standbyShowing) return;
                    }
                    overlay.RenderCpu(frame.Bgra, width * 4, new VideoFrameInfo(width, height, FramePixelFormat.Bgra32));
                    index = (index + 1) % frames.Count;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log.Warn("待机动态图片播放出错：" + ex.Message); }
        });
    }

    private void StopStandbyCore(bool restoreCaptureAspect)
    {
        bool wasShowing;
        double captureAspect;
        lock (_gate)
        {
            wasShowing = _standbyShowing;
            if (!wasShowing) return;
            _standbyShowing = false;
            _standbyLabel = null;
            _standbyActiveItem = null;
            _standbyConfigSignature = null;
            _standbyVideoPath = null;
            _standbyVideoInfo = null;
            _standbyAspect = 0;
            _standbyGeneration++;
            _standbyVideoFailure = null;
            captureAspect = CaptureDisplayAspectLocked();
#if FRAME_RATE_BETA
            _frameRateAnalyzer?.Reset();
            _frameRateReading = _frameRateAnalyzer?.Current ?? new FrameRateReading();
#endif
        }
        if (_overlaySink is not null) _overlaySink.Enabled = false;
        var cts = _standbyAnimCts;
        _standbyAnimCts = null;
        try { cts?.Cancel(); } catch { }
        try { _standbyVideoEngine.Stop(); }
        catch (Exception ex) { _log.Warn("停止待机视频失败：" + ex.Message); }
        if (_presenter is not null) _presenter.StandbyOverride = false;
        _log.Info(restoreCaptureAspect ? "采集卡信号已恢复，退出待机画面。" : "退出待机画面。");
        if (restoreCaptureAspect) RaiseDisplayAspect(captureAspect);
        NotifyStateChanged();
    }

    private void OnLocalMediaOpened(object? sender, LocalMediaInfo info)
    {
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.LocalFile) return;
            if (!string.Equals(info.FilePath, _localFilePath, StringComparison.OrdinalIgnoreCase)) return;
            _localMedia = info;
            _localError = null;
            _localStarted = true;
            _phase = PlaybackPhase.Playing;
            _headline = "正在播放本地文件";
            _detail = info.FileName;
        }
        _log.Info($"本地文件已打开：{info.FileName}，{info.Width}×{info.Height}，SAR {info.SarNumerator}:{info.SarDenominator}，{info.DecoderLabel}，{info.CodecLabel}。");
        EmitSignalInfo(BuildLocalSignalInfo(info));
        var presenter = _presenter;
        if (presenter is not null)
        {
            try { _localVlcPassthrough.Install(presenter.HostWindowHandle); } catch { }
        }
        _dispatch(() =>
        {
            if (!_disposed) DisplayAspectChanged?.Invoke(info.DisplayAspect);
            NotifyStateChanged();
        });
    }

    private void OnLocalEnded(object? sender, EventArgs e)
    {
        _dispatch(() =>
        {
            if (_disposed || _playbackMode != PlaybackMode.LocalFile) return;
            ShowNotificationInMenu("本地文件已播放完毕，已返回采集卡画面");
            ExitLocalPlayback();
        });
    }

    private void OnLocalFailed(object? sender, string message)
    {
        _dispatch(() =>
        {
            if (_disposed || _playbackMode != PlaybackMode.LocalFile) return;
            _log.Warn("本地文件播放失败：" + message);
            ShowNotificationInMenu("本地文件播放失败：" + message);
            ExitLocalPlayback();
        });
    }

    private void OnStandbyVideoMediaOpened(object? sender, LocalMediaInfo info)
    {
        bool accept;
        lock (_gate)
        {
            accept = !_disposed && _playbackMode == PlaybackMode.Capture && _standbyShowing
                && string.Equals(_standbyVideoPath, info.FilePath, StringComparison.OrdinalIgnoreCase);
            if (accept)
            {
                _standbyVideoInfo = info;
                _standbyAspect = info.DisplayAspect;
            }
        }
        if (!accept) return;
        _log.Info($"待机视频已打开：{info.FileName}，{info.Width}×{info.Height}，循环静音播放。");
        RaiseDisplayAspect(info.DisplayAspect);
        NotifyStateChanged();
    }

    private void OnStandbyVideoFailed(object? sender, string message)
    {
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.Capture || !_standbyShowing || _standbyVideoPath is null) return;
            _standbyVideoFailure = message;
        }
        KickWorker();
    }

    private void OnStandbyVideoEnded(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.Capture || !_standbyShowing || _standbyVideoPath is null) return;
            _standbyVideoFailure = "待机视频意外停止";
        }
        KickWorker();
    }

    private void RestartVideo()
    {
        MediaFoundationCaptureSession? oldSession;
        lock (_gate)
        {
            if (_disposed || _playbackMode != PlaybackMode.Capture)
            {
                _restartRequested = false;
                return;
            }
            oldSession = _session;
            _session = null;
            _runtime = null;
            _restartRequested = false;
            _phase = PlaybackPhase.Connecting;
            _headline = "正在连接视频输入设备…";
            _detail = "正在枚举视频采集设备";
            _sessionGeneration++;
            ResetNativeResolution();
        }
        NotifyStateChanged();

        try { oldSession?.Dispose(); }
        catch (Exception ex) { _log.Warn("释放旧采集会话时出错：" + ex.Message); }

        IVideoFrameSink? sink;
        GraphicsDeviceContext? gfx;
        AppSettings snapshot;
        lock (_gate)
        {
            if (_disposed) return;
            sink = _sink;
            gfx = _gfx;
            snapshot = _settings.Clone();
        }
        if (sink is null) return;

        try
        {
            var devices = MediaFoundationDeviceCatalog.EnumerateDevices();
            lock (_gate) _devices = devices;

            var device = MediaFoundationDeviceCatalog.PickDevice(devices, snapshot.Video);
            if (device is null)
            {
                lock (_gate)
                {
                    _currentDevice = null;
                    _phase = PlaybackPhase.Searching;
                    _headline = "未检测到视频输入设备";
                    _detail = "接入 USB 采集卡、摄像机或摄像头后会自动尝试播放；其他品牌设备为实验性支持，也可右键重新探测。";
                }
                NotifyStateChanged();
                ScheduleRetry(2.0);
                return;
            }

            DeviceFormatProbe? probe;
            var needProbe = false;
            lock (_gate)
            {
                needProbe = _forceProbe || _probe is null
                    || !string.Equals(_probe.Device.StableId, device.StableId, StringComparison.OrdinalIgnoreCase)
                    || _probe.Modes.Count == 0;
                probe = needProbe ? null : _probe;
            }

            lock (_gate)
            {
                _currentDevice = device;
                _phase = PlaybackPhase.Connecting;
                _headline = $"正在读取 {device.Name} 的参数…";
                _detail = "探测分辨率、帧率、视频格式与色彩信息";
            }
            NotifyStateChanged();

            if (needProbe)
            {
                probe = MediaFoundationDeviceCatalog.ProbeModes(device, _log);
                lock (_gate)
                {
                    _probe = probe;
                    _forceProbe = false;
                    _currentDevice = device;
                }
                NotifyStateChanged();
                if (probe.Modes.Count == 0)
                {
                    lock (_gate)
                    {
                        _phase = PlaybackPhase.Error;
                        _headline = $"无法读取 {device.Name} 的视频格式";
                        _detail = probe.Warning ?? "设备可能被其他程序占用。";
                    }
                    NotifyStateChanged();
                    ScheduleRetry(2.5);
                    return;
                }
                // Give the Windows camera pipeline a moment to release the probe reader.
                Thread.Sleep(220);
            }

            var currentProbe = probe!;
            CaptureMode? requestedMode;
            lock (_gate)
            {
                _currentDevice = device;
                requestedMode = ModeSelection.Resolve(_settings, currentProbe.Modes);
            }
            if (requestedMode is null)
            {
                ScheduleRetry(2.5);
                return;
            }
            lock (_gate)
            {
                if (_disposed || _playbackMode != PlaybackMode.Capture)
                {
                    _restartRequested = false;
                    return;
                }
            }

            var color = ColorResolver.Resolve(requestedMode, snapshot.Video.ColorSpace, snapshot.Video.ColorRange);
            sink.UpdateColorTransform(color);

            lock (_gate)
            {
                _selectedMode = requestedMode;
                _phase = PlaybackPhase.Connecting;
                _headline = $"正在打开 {device.Name}…";
                _detail = requestedMode.DisplayName;
                _runtime = null;
                _sessionGeneration++;
            }
            NotifyStateChanged();
            _dispatch(() => SelectedModeChanged?.Invoke(requestedMode));

            if (_disposed) return;
            var session = new MediaFoundationCaptureSession(gfx, sink, device, requestedMode, snapshot.Video, _log);
            session.FirstFrame += info => OnSessionFirstFrame(session, info);
            session.Faulted += ex => OnSessionFaulted(session, ex);
            lock (_gate)
            {
                if (_disposed || _playbackMode != PlaybackMode.Capture)
                {
                    session.Dispose();
                    return;
                }
                _session = session;
            }
            session.Start();
        }
        catch (Exception ex)
        {
            _log.Error("启动视频采集失败", ex);
            lock (_gate)
            {
                _phase = PlaybackPhase.Error;
                _headline = "无法启动视频采集";
                _detail = MediaFoundationDeviceCatalog.DescribeError(ex);
            }
            NotifyStateChanged();
            ScheduleRetry(3.0);
        }
    }

    private void ScheduleRetry(double seconds)
    {
        lock (_gate)
        {
            _restartRequested = true;
            _nextAttemptUtc = DateTime.UtcNow.AddSeconds(seconds);
        }
    }

    private void OnSessionFirstFrame(MediaFoundationCaptureSession session, CaptureRuntimeInfo info)
    {
        bool raiseAspect;
        double aspect;
        SignalInfo? signalInfo = null;
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_session, session)) return;
            _runtime = info;
            _selectedMode = info.Mode;
            _consecutiveFailures = 0;
            _phase = PlaybackPhase.Playing;
            _headline = $"正在播放 · {_currentDevice?.Name ?? "视频输入设备"}";
            _detail = null;
            raiseAspect = _playbackMode == PlaybackMode.Capture && !_standbyShowing;
            aspect = CaptureDisplayAspectLocked();
            if (_playbackMode == PlaybackMode.Capture && _signalStatus.Presence == SignalPresence.Present)
                signalInfo = BuildCaptureSignalInfoLocked();
        }
        _log.Info($"首帧已呈现：{info.Mode.DisplayName}，{info.DecoderName}，输出 {info.FramePixelFormat}。");
        if (raiseAspect) RaiseDisplayAspect(aspect);
        if (signalInfo is not null) EmitSignalInfo(signalInfo);
        NotifyStateChanged();
    }

    private void OnSessionFaulted(MediaFoundationCaptureSession session, Exception? exception)
    {
        string detail;
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_session, session)) return;
            _consecutiveFailures++;
            _runtime = null;
            _restartRequested = true;
            _forceProbe = true;
            _nextAttemptUtc = DateTime.UtcNow.AddMilliseconds(Math.Min(6000, 900 * _consecutiveFailures));
            _phase = PlaybackPhase.Reconnecting;
            _headline = "采集卡连接中断，正在自动重连…";
            detail = exception is not null ? MediaFoundationDeviceCatalog.DescribeError(exception) : "视频流已停止";
            _detail = detail;
        }
        _log.Warn("视频采集中断：" + detail);
        NotifyStateChanged();
        KickWorker();
    }

    public void Dispose()
    {
        MediaFoundationCaptureSession? session;
        Timer? timer;
        CancellationTokenSource? standbyAnim;
        D3D11VideoPresenter? presenter;
        StandbyOverlaySink? overlay;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _standbyShowing = false;
            session = _session;
            _session = null;
            timer = _timer;
            _timer = null;
            standbyAnim = _standbyAnimCts;
            _standbyAnimCts = null;
            presenter = _presenter;
            overlay = _overlaySink;
        }
        try { timer?.Dispose(); } catch { }
        if (overlay is not null) overlay.Enabled = false;
        try { _localVlcPassthrough.Reset(); } catch { }
        try { standbyAnim?.Cancel(); } catch { }
        try { _standbyVideoEngine.Stop(); } catch { }
        try { _fileEngine.Stop(); } catch { }
        _audio.StatusChanged -= OnAudioStatusChanged;
        try { session?.Dispose(); } catch { }
        try { _audio.Dispose(); } catch { }
        try { _workerDone.Wait(TimeSpan.FromSeconds(5)); } catch { }
        try { _session?.Dispose(); } catch { }
        if (presenter is not null)
        {
            try { presenter.FrameObserver = null; } catch { }
            try { presenter.SignalObserver = null; } catch { }
            try { presenter.StandbyOverride = false; } catch { }
        }
        try { _fileEngine.Dispose(); } catch { }
        try { _standbyVideoEngine.Dispose(); } catch { }
        try { _keepAwake.Dispose(); } catch { }
        _workerDone.Dispose();
    }
}
