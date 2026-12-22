using System.Collections.Concurrent;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;

namespace Usb3Video.Audio;

/// <summary>
/// Real-time audio loop-back engine for USB capture cards, camcorders and other video inputs.
/// <para>
/// The card's WASAPI capture endpoint is opened in shared mode with <see cref="WasapiCapture"/>,
/// written into a bounded frame-aligned ring buffer, resampled (when the capture format differs)
/// to the playback endpoint's shared-mode mix format with <see cref="MediaFoundationResampler"/>,
/// scaled in software and played through a shared-mode <see cref="WasapiOut"/>.
/// </para>
/// <para>
/// All control operations (ApplySettings / Stop / Dispose / event callbacks) are serialized by
/// one lock. Audio worker threads never take that lock while they are being joined, and
/// <see cref="StatusChanged"/> is raised from a dedicated dispatcher thread outside any lock, in
/// the same order the statuses were produced.
/// </para>
/// </summary>
public sealed class WasapiAudioEngine : IAudioEngine
{
    private const string MissingInputMessage = "未找到可用的音频输入设备（可在“软件设置 → 音频”中选择输入设备）";
    private const string DisabledMessage = "音频已关闭";
    private const string StoppedMessage = "音频已停止";
    private const string RunningMessage = "音频正常";
    private const string NotStartedMessage = "音频未启动";

    private const int StatusIntervalMs = 500;
    private const int ResamplerChunkMs = 10;

    private readonly IAppLog _log;
    private readonly object _gate = new();
    private readonly BlockingCollection<AudioStatus> _events = new(new ConcurrentQueue<AudioStatus>());
    private readonly Thread _eventThread;

    private Pipeline? _pipeline;
    private AudioStatus _status = new(false, NotStartedMessage);
    private volatile bool _disposed;
    private long _lastOverflowLogTick;

    /// <summary>
    /// Creates the engine. When <paramref name="initialSettings"/> is supplied it is applied
    /// immediately (audio starts during construction); otherwise the engine stays idle until
    /// <see cref="ApplySettings"/> is called. The engine can always be created with just a log:
    /// <c>new WasapiAudioEngine(log)</c>.
    /// </summary>
    public WasapiAudioEngine(IAppLog log, AudioSettings? initialSettings = null)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));

        _eventThread = new Thread(EventLoop)
        {
            IsBackground = true,
            Name = "Usb3Video.Audio.StatusEvents",
        };
        _eventThread.Start();

        if (initialSettings is not null)
        {
            try
            {
                ApplySettings(initialSettings);
            }
            catch (Exception ex)
            {
                TryLogError("应用初始音频设置失败", ex);
            }
        }
    }

    /// <inheritdoc />
    public AudioStatus Status
    {
        get
        {
            lock (_gate)
            {
                var pipeline = _pipeline;
                if (pipeline is not null && _status.IsRunning)
                {
                    long frames = pipeline.Frames.Value;
                    if (frames != _status.FramesCaptured)
                        _status = _status with { FramesCaptured = frames };
                }
                return _status;
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler<AudioStatus>? StatusChanged;

    /// <summary>Maps the buffer profile to the WASAPI output latency in milliseconds.</summary>
    public static int GetLatencyMilliseconds(AudioBufferProfile profile) => profile switch
    {
        AudioBufferProfile.LowLatency => 60,
        AudioBufferProfile.Smooth => 250,
        _ => 120,
    };

    /// <inheritdoc />
    public IReadOnlyList<AudioDeviceInfo> GetOutputDevices()
    {
        var result = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();

            string? defaultId = null;
            try
            {
                using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId = defaultDevice.ID;
            }
            catch (Exception ex)
            {
                TryLogWarn("获取默认音频输出设备失败：" + FriendlyMessage(ex));
            }

            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    string id = device.ID;
                    string name = SafeFriendlyName(device);
                    bool isDefault = defaultId is not null && string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);
                    result.Add(new AudioDeviceInfo(id, name, isDefault));
                }
                catch (Exception ex)
                {
                    TryLogWarn("读取音频输出设备信息失败：" + FriendlyMessage(ex));
                }
                finally
                {
                    DisposeDevice(device);
                }
            }
        }
        catch (Exception ex)
        {
            TryLogWarn("枚举音频输出设备失败：" + FriendlyMessage(ex));
        }

        return result;
    }

    /// <summary>Lists active audio capture (input) endpoints for explicit selection in settings.</summary>
    public IReadOnlyList<AudioDeviceInfo> GetInputDevices()
    {
        var result = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                try
                {
                    string id = device.ID;
                    string name = SafeFriendlyName(device);
                    result.Add(new AudioDeviceInfo(id, name, false));
                }
                catch (Exception ex)
                {
                    TryLogWarn("读取音频输入设备信息失败：" + FriendlyMessage(ex));
                }
                finally
                {
                    DisposeDevice(device);
                }
            }
        }
        catch (Exception ex)
        {
            TryLogWarn("枚举音频输入设备失败：" + FriendlyMessage(ex));
        }

        return result;
    }

    /// <inheritdoc />
    public void ApplySettings(AudioSettings settings)
    {
        if (settings is null)
        {
            TryLogWarn("ApplySettings 收到空设置，已忽略。");
            return;
        }

        try
        {
            var next = AudioSettingsSnapshot.From(settings);
            lock (_gate)
            {
                if (_disposed) return;
                ApplySettingsLocked(next);
            }
        }
        catch (Exception ex)
        {
            TryLogError("应用音频设置失败", ex);
            try
            {
                lock (_gate)
                {
                    if (_disposed) return;
                    StopPipelineLocked();
                    SetStatusLocked(new AudioStatus(false, "音频启动失败：" + FriendlyMessage(ex)));
                }
            }
            catch (Exception cleanupEx)
            {
                TryLogError("清理音频设置失败", cleanupEx);
            }
        }
    }

    /// <inheritdoc />
    public void Stop()
    {
        try
        {
            lock (_gate)
            {
                if (_disposed) return;
                if (_pipeline is not null)
                {
                    StopPipelineLocked();
                    SetStatusLocked(new AudioStatus(false, StoppedMessage));
                }
            }
        }
        catch (Exception ex)
        {
            TryLogError("停止音频失败", ex);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Pipeline? pipeline = null;
        try
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;

                pipeline = _pipeline;
                _pipeline = null;
                if (pipeline is not null)
                {
                    pipeline.Stopping = true;
                    pipeline.StopStatusTimer();
                }

                if (pipeline is not null || _status.IsRunning)
                    SetStatusLocked(new AudioStatus(false, StoppedMessage));

                _events.CompleteAdding();
            }
        }
        catch (Exception ex)
        {
            TryLogError("释放音频引擎时出错", ex);
        }

        if (pipeline is not null)
        {
            try
            {
                pipeline.DisposeResources();
            }
            catch (Exception ex)
            {
                TryLogError("释放音频资源时出错", ex);
            }
        }
    }

    // ------------------------------------------------------------------------------------
    // Control flow (all *Locked methods run while holding _gate)
    // ------------------------------------------------------------------------------------

    private void ApplySettingsLocked(AudioSettingsSnapshot next)
    {
        if (!next.Enabled)
        {
            StopPipelineLocked();
            SetStatusLocked(new AudioStatus(false, DisabledMessage));
            return;
        }

        var current = _pipeline;
        if (current is not null && current.IsAlive && current.Settings.SamePipeline(next))
        {
            // Same route and buffer profile and the pipeline is still healthy: keep playing.
            // Volume can be updated in place without restarting anything.
            current.Settings = next;
            current.OutputProvider.Volume = (float)next.Volume;
            return;
        }

        StopPipelineLocked();
        StartPipelineLocked(next);
    }

    private void StopPipelineLocked()
    {
        var pipeline = _pipeline;
        if (pipeline is null) return;

        // Detach and mark as stopping *before* joining the audio threads. Any callback that is
        // already in flight sees the flag/pipeline change and returns without waiting for _gate,
        // so joining those threads cannot deadlock with this lock.
        _pipeline = null;
        pipeline.Stopping = true;
        pipeline.StopStatusTimer();

        try
        {
            pipeline.DisposeResources();
        }
        catch (Exception ex)
        {
            TryLogError("释放音频链路时出错", ex);
        }
    }

    private void StartPipelineLocked(AudioSettingsSnapshot next)
    {
        var captureDevices = new List<MMDevice>();
        var renderDevices = new List<MMDevice>();
        MMDevice? defaultDevice = null;
        string? inputName = null;
        string? outputName = null;

        Pipeline? pipeline = null;
        WasapiCapture? capture = null;
        WasapiOut? output = null;
        MediaFoundationResampler? resampler = null;

        try
        {
            using var enumerator = new MMDeviceEnumerator();

            // ---- capture endpoint: explicit InputDeviceId, else preferred name / USB3 hint / generic capture hints ----
            captureDevices.AddRange(enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active));
            MMDevice? captureDevice = null;
            if (!string.IsNullOrEmpty(next.InputDeviceId))
            {
                foreach (var candidate in captureDevices)
                {
                    if (string.Equals(SafeDeviceId(candidate), next.InputDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        captureDevice = candidate;
                        break;
                    }
                }
                if (captureDevice is null)
                    TryLogWarn($"未找到所选音频输入设备（{next.InputDeviceId}），已回退到自动匹配。");
            }
            captureDevice ??= FindCaptureDevice(captureDevices, next.PreferredInputName);
            if (captureDevice is null)
            {
                TryLogWarn(MissingInputMessage);
                SetStatusLocked(new AudioStatus(false, MissingInputMessage));
                return;
            }
            inputName = SafeFriendlyName(captureDevice);

            // ---- render endpoint: explicit id, otherwise the default multimedia endpoint ----
            renderDevices.AddRange(enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active));
            MMDevice? outputDevice = null;
            if (!string.IsNullOrEmpty(next.OutputDeviceId))
            {
                foreach (var candidate in renderDevices)
                {
                    if (string.Equals(SafeDeviceId(candidate), next.OutputDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        outputDevice = candidate;
                        break;
                    }
                }
                if (outputDevice is null)
                    TryLogWarn($"未找到所选音频输出设备（{next.OutputDeviceId}），已回退到默认播放设备。");
            }

            if (outputDevice is null)
            {
                try
                {
                    defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                }
                catch (Exception ex)
                {
                    TryLogWarn("获取默认音频输出设备失败：" + FriendlyMessage(ex));
                }
                outputDevice = defaultDevice;
            }

            if (outputDevice is null)
            {
                string message = renderDevices.Count == 0
                    ? "未找到可用的音频输出设备"
                    : "未找到默认音频输出设备，请在系统声音设置中选择默认播放设备";
                TryLogWarn(message);
                SetStatusLocked(new AudioStatus(false, message, inputName, null));
                return;
            }
            outputName = SafeFriendlyName(outputDevice);

            // The shared-mode mix format is the exact format the output endpoint accepts.
            WaveFormat outputFormat;
            using (var mixClient = outputDevice.AudioClient)
            {
                outputFormat = mixClient.MixFormat;
            }
            if (outputFormat is null || outputFormat.Channels <= 0 || outputFormat.SampleRate <= 0 || outputFormat.BlockAlign <= 0)
                throw new InvalidOperationException("无法读取输出端点的共享混音格式");

            int latencyMs = GetLatencyMilliseconds(next.Buffering);
            int captureBufferMs = Math.Clamp(latencyMs / 2, 20, 100);

            capture = new WasapiCapture(captureDevice, useEventSync: true, audioBufferMillisecondsLength: captureBufferMs);
            WaveFormat captureFormat = capture.WaveFormat;
            if (captureFormat is null || captureFormat.Channels <= 0 || captureFormat.SampleRate <= 0 || captureFormat.BlockAlign <= 0)
                throw new InvalidOperationException("无法读取采集端点的音频格式");

            var frameCounter = new FrameCounter();
            var ring = new CaptureRingBuffer(captureFormat, ComputeRingCapacityBytes(captureFormat, latencyMs));

            IWaveProvider source = ring;
            if (!AudioFormatUtils.AreEquivalent(captureFormat, outputFormat))
            {
                var feed = new ResamplerInputWaveProvider(ring, ResamplerChunkMs);
                resampler = new MediaFoundationResampler(feed, outputFormat) { ResamplerQuality = 60 };
                source = resampler;
            }

            var outputProvider = new OutputWaveProvider(source, outputFormat, frameCounter, next.Volume);
            if (outputProvider.SampleKind == PcmSampleKind.Unknown)
                TryLogWarn($"输出混音格式（{AudioFormatUtils.Describe(outputFormat)}）不支持软件音量调节，音量设置将不生效。");

            output = new WasapiOut(outputDevice, AudioClientShareMode.Shared, useEventSync: true, latencyMs);
            output.Init(outputProvider);

            pipeline = new Pipeline(
                this, capture, output, resampler, ring, outputProvider, frameCounter,
                next, inputName, outputName, outputFormat);

            // Publish the pipeline before starting so that an immediate failure event is attributed
            // to it (the event handler only handles the currently published pipeline).
            _pipeline = pipeline;
            pipeline.Subscribe();

            capture.StartRecording();
            output.Play();
            pipeline.StartStatusTimer();

            if (pipeline.Fault is { } fault)
                throw new InvalidOperationException(fault.Message, fault.Exception);

            TryLogInfo(
                $"音频链路已启动：采集 [{inputName}] {AudioFormatUtils.Describe(captureFormat)} → 输出 [{outputName}] " +
                $"{AudioFormatUtils.Describe(outputFormat)}，缓冲 {latencyMs} ms，音量 {next.Volume:0.##}，" +
                (resampler is null ? "直通（无需重采样）" : "Media Foundation 重采样"));

            SetStatusLocked(new AudioStatus(true, RunningMessage, inputName, outputName, outputFormat.SampleRate, outputFormat.Channels, 0));
        }
        catch (Exception ex)
        {
            TryLogError("启动音频链路失败", ex);

            if (pipeline is not null)
            {
                pipeline.Stopping = true;
                if (ReferenceEquals(_pipeline, pipeline)) _pipeline = null;
                try { pipeline.DisposeResources(); }
                catch (Exception disposeEx) { TryLogError("释放音频链路失败", disposeEx); }
            }
            else
            {
                try { output?.Dispose(); } catch { }
                try { capture?.Dispose(); } catch { }
                try { resampler?.Dispose(); } catch { }
            }

            SetStatusLocked(new AudioStatus(false, "音频启动失败：" + FriendlyMessage(ex), inputName, outputName));
        }
        finally
        {
            // Shared-mode WasapiCapture / WasapiOut only keep their AudioClient COM objects; the
            // MMDevice wrappers can be released once the pipeline is constructed.
            foreach (var device in captureDevices) DisposeDevice(device);
            foreach (var device in renderDevices) DisposeDevice(device);
            if (defaultDevice is not null) DisposeDevice(defaultDevice);
        }
    }

    private static MMDevice? FindCaptureDevice(List<MMDevice> devices, string preferredName)
    {
        var names = new string[devices.Count];
        for (int i = 0; i < devices.Count; i++) names[i] = SafeFriendlyName(devices[i]);

        int index = SelectCaptureDeviceIndex(names, preferredName);
        return index >= 0 ? devices[index] : null;
    }

    /// <summary>
    /// Picks the capture endpoint by friendly name. Tier 1: the name contains
    /// <paramref name="preferredName"/> (case-insensitive; if several match, the one that also
    /// carries the USB3 Digital Audio hint wins). Tier 2: the name contains "USB3 Digital Audio".
    /// Tier 3 (experimental, other capture devices): an endpoint that looks like video-capture
    /// audio (HDMI / Digital Audio / capture / camera / video) and is not a microphone.
    /// Tier 4 (experimental): any non-microphone USB capture endpoint. Returns -1 when nothing matches.
    /// </summary>
    internal static int SelectCaptureDeviceIndex(IReadOnlyList<string> friendlyNames, string preferredName)
    {
        int preferredMatch = -1;
        if (!string.IsNullOrEmpty(preferredName))
        {
            for (int i = 0; i < friendlyNames.Count; i++)
            {
                string name = friendlyNames[i] ?? string.Empty;
                if (name.Length == 0 || !name.Contains(preferredName, StringComparison.OrdinalIgnoreCase)) continue;

                if (preferredMatch < 0) preferredMatch = i;
                if (name.Contains(AudioSettingsSnapshot.DefaultInputHint, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            if (preferredMatch >= 0) return preferredMatch;
        }

        for (int i = 0; i < friendlyNames.Count; i++)
        {
            string name = friendlyNames[i] ?? string.Empty;
            if (name.Contains(AudioSettingsSnapshot.DefaultInputHint, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        // Experimental generic matching for non-USB3 capture devices (never auto-select a microphone).
        for (int i = 0; i < friendlyNames.Count; i++)
        {
            string name = friendlyNames[i] ?? string.Empty;
            if (name.Length == 0 || LooksLikeMicrophone(name)) continue;
            if (ContainsAny(name, GenericCaptureHints)) return i;
        }
        for (int i = 0; i < friendlyNames.Count; i++)
        {
            string name = friendlyNames[i] ?? string.Empty;
            if (name.Length == 0 || LooksLikeMicrophone(name)) continue;
            if (name.Contains("USB", StringComparison.OrdinalIgnoreCase)) return i;
        }

        return -1;
    }

    private static readonly string[] GenericCaptureHints =
    {
        "HDMI", "Digital Audio", "数字音频", "采集", "Capture", "Camera", "摄像机", "摄像头",
        "Video", "视频", "Cam Link", "AV",
    };

    private static readonly string[] MicrophoneHints =
    {
        "Microphone", "麦克风", "Headset", "耳机", "耳麦", "Headphone",
    };

    private static bool ContainsAny(string name, string[] hints)
    {
        foreach (var hint in hints)
        {
            if (name.Contains(hint, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool LooksLikeMicrophone(string name) => ContainsAny(name, MicrophoneHints);

    private static int ComputeRingCapacityBytes(WaveFormat captureFormat, int latencyMs)
    {
        int align = Math.Max(1, captureFormat.BlockAlign);
        long milliseconds = Math.Max(200, latencyMs * 2);
        long frames = (long)captureFormat.SampleRate * milliseconds / 1000;
        long bytes = frames * align;
        return (int)Math.Clamp(bytes, align * 4L, 64L * 1024 * 1024);
    }

    // ------------------------------------------------------------------------------------
    // Worker-thread callbacks (never block on _gate for a long time; events are queued)
    // ------------------------------------------------------------------------------------

    private void HandleCaptureData(Pipeline pipeline, WaveInEventArgs e)
    {
        try
        {
            if (pipeline.Stopping || e.BytesRecorded <= 0) return;
            long dropped = pipeline.Ring.Write(e.Buffer, 0, e.BytesRecorded);
            if (dropped > 0)
            {
                long now = Environment.TickCount64;
                long last = Interlocked.Read(ref _lastOverflowLogTick);
                if (now - last >= 2000 && Interlocked.CompareExchange(ref _lastOverflowLogTick, now, last) == last)
                    TryLogWarn($"音频缓冲溢出，已丢弃最旧的 {dropped} 字节（约 {dropped * 1000L / Math.Max(1, pipeline.Ring.WaveFormat.AverageBytesPerSecond)} ms）以保持低延迟。");
            }
        }
        catch (Exception ex)
        {
            TryLogError("写入音频采集缓冲失败", ex);
        }
    }

    private void OnStatusTick(object? state)
    {
        if (state is not Pipeline pipeline) return;
        try
        {
            lock (_gate)
            {
                if (_disposed || pipeline.Stopping || pipeline.Fault is not null) return;
                if (!ReferenceEquals(_pipeline, pipeline)) return;
                if (!_status.IsRunning) return;

                // Publish the newest frame count and fire StatusChanged about every 0.5 s.
                SetStatusLocked(_status with { FramesCaptured = pipeline.Frames.Value }, forceEvent: true);
            }
        }
        catch (Exception ex)
        {
            TryLogError("更新音频状态失败", ex);
        }
    }

    /// <summary>
    /// Called from WasapiCapture.RecordingStopped (capture thread) or WasapiOut.PlaybackStopped
    /// (playback thread) when a pipeline stops without the engine having requested it.
    /// </summary>
    private void OnPipelineStopped(Pipeline pipeline, bool fromOutput, Exception? exception)
    {
        try
        {
            // Leave a mark even if the control thread currently holds _gate: it will see the
            // fault when it re-checks the pipeline, and a later ApplySettings will reconnect.
            if (!pipeline.Stopping) pipeline.RecordFault(fromOutput, exception);

            for (int attempt = 0; attempt < 200; attempt++)
            {
                if (_disposed) return;
                if (!ReferenceEquals(Volatile.Read(ref _pipeline), pipeline) || pipeline.Stopping) return;

                if (Monitor.TryEnter(_gate))
                {
                    AudioStatus? next = null;
                    try
                    {
                        if (_disposed || !ReferenceEquals(_pipeline, pipeline)) return;

                        pipeline.Stopping = true;
                        _pipeline = null;
                        pipeline.StopStatusTimer();

                        var fault = pipeline.Fault ?? new PipelineFault(
                            fromOutput,
                            fromOutput ? "音频播放已停止（输出设备可能已断开）" : "音频采集已停止（输入设备可能已断开）",
                            exception);

                        next = new AudioStatus(
                            false, fault.Message, pipeline.InputName, pipeline.OutputName,
                            pipeline.OutputFormat.SampleRate, pipeline.OutputFormat.Channels, 0);
                        SetStatusLocked(next);
                    }
                    finally
                    {
                        Monitor.Exit(_gate);
                    }

                    TryLogWarn(next!.Message);

                    // Never dispose/join from the failing worker thread itself; hand cleanup to the
                    // thread pool. (DisposeResources is idempotent.)
                    ThreadPool.QueueUserWorkItem(pipelineState =>
                    {
                        try
                        {
                            ((Pipeline)pipelineState!).DisposeResources();
                        }
                        catch (Exception ex)
                        {
                            TryLogError("释放已中断的音频链路失败", ex);
                        }
                    }, pipeline);
                    return;
                }

                Thread.Sleep(10);
            }

            TryLogWarn("音频链路意外停止，但状态未能及时更新；下一次 ApplySettings 将重新连接。");
        }
        catch (Exception ex)
        {
            TryLogError("处理音频停止事件失败", ex);
        }
    }

    // ------------------------------------------------------------------------------------
    // Status / event helpers
    // ------------------------------------------------------------------------------------

    /// <summary>Updates the status and queues a StatusChanged event. Caller holds _gate.</summary>
    private bool SetStatusLocked(AudioStatus next, bool forceEvent = false)
    {
        bool changed = !_status.Equals(next);
        _status = next;

        if ((changed || forceEvent) && !_events.IsAddingCompleted)
        {
            try
            {
                _events.Add(next);
            }
            catch (InvalidOperationException)
            {
                // Completed concurrently (dispose); nothing to dispatch.
            }
        }

        return changed;
    }

    private void EventLoop()
    {
        try
        {
            foreach (var status in _events.GetConsumingEnumerable())
            {
                var handlers = StatusChanged;
                if (handlers is null) continue;

                foreach (EventHandler<AudioStatus> handler in handlers.GetInvocationList())
                {
                    try
                    {
                        handler(this, status);
                    }
                    catch (Exception ex)
                    {
                        // A faulty subscriber must never bring down the audio/event thread.
                        TryLogError("处理音频状态变更事件时出错", ex);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            TryLogError("音频状态事件线程异常退出", ex);
        }
    }

    // ------------------------------------------------------------------------------------
    // Small helpers
    // ------------------------------------------------------------------------------------

    private static string SafeFriendlyName(MMDevice device)
    {
        try
        {
            return device.FriendlyName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string SafeDeviceId(MMDevice device)
    {
        try
        {
            return device.ID ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void DisposeDevice(MMDevice? device)
    {
        if (device is null) return;
        try
        {
            device.Dispose();
        }
        catch
        {
            // Best-effort COM cleanup.
        }
    }

    private static string FriendlyMessage(Exception exception)
    {
        string message = exception.Message;
        if (string.IsNullOrWhiteSpace(message)) message = exception.GetType().Name;
        return message.Trim();
    }

    private void TryLogInfo(string message)
    {
        try { _log.Info(message); } catch { }
    }

    private void TryLogWarn(string message)
    {
        try { _log.Warn(message); } catch { }
    }

    private void TryLogError(string message, Exception exception)
    {
        try { _log.Error(message, exception); } catch { }
    }

    // ------------------------------------------------------------------------------------
    // Pipeline state
    // ------------------------------------------------------------------------------------

    private sealed record PipelineFault(bool FromOutput, string Message, Exception? Exception);

    private sealed class Pipeline
    {
        private readonly WasapiAudioEngine _engine;
        private readonly WasapiCapture _capture;
        private readonly WasapiOut _output;
        private readonly MediaFoundationResampler? _resampler;
        private volatile PipelineFault? _fault;
        private Timer? _statusTimer;
        private int _disposed;

        public Pipeline(
            WasapiAudioEngine engine,
            WasapiCapture capture,
            WasapiOut output,
            MediaFoundationResampler? resampler,
            CaptureRingBuffer ring,
            OutputWaveProvider outputProvider,
            FrameCounter frames,
            AudioSettingsSnapshot settings,
            string inputName,
            string outputName,
            WaveFormat outputFormat)
        {
            _engine = engine;
            _capture = capture;
            _output = output;
            _resampler = resampler;
            Ring = ring;
            OutputProvider = outputProvider;
            Frames = frames;
            Settings = settings;
            InputName = inputName;
            OutputName = outputName;
            OutputFormat = outputFormat;
        }

        public CaptureRingBuffer Ring { get; }
        public OutputWaveProvider OutputProvider { get; }
        public FrameCounter Frames { get; }
        public AudioSettingsSnapshot Settings { get; set; }
        public string InputName { get; }
        public string OutputName { get; }
        public WaveFormat OutputFormat { get; }

        /// <summary>Set before an intentional stop; callbacks then return without touching the engine.</summary>
        public volatile bool Stopping;

        /// <summary>First unexpected-stop details recorded by a stopped callback, if any.</summary>
        public PipelineFault? Fault => _fault;

        public bool IsAlive
        {
            get
            {
                try
                {
                    return !Stopping && _fault is null && _capture.CaptureState != CaptureState.Stopped;
                }
                catch
                {
                    return false;
                }
            }
        }

        public void Subscribe()
        {
            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;
            _output.PlaybackStopped += OnPlaybackStopped;
        }

        public void StartStatusTimer()
        {
            _statusTimer = new Timer(_engine.OnStatusTick, this, StatusIntervalMs, StatusIntervalMs);
        }

        public void StopStatusTimer()
        {
            Interlocked.Exchange(ref _statusTimer, null)?.Dispose();
        }

        public void RecordFault(bool fromOutput, Exception? exception)
        {
            if (Stopping || _fault is not null) return;

            string message;
            if (fromOutput)
            {
                message = exception is null
                    ? "音频播放已停止（输出设备可能已断开）"
                    : "音频播放已中断：" + FriendlyMessage(exception);
            }
            else
            {
                message = exception is null
                    ? "音频采集已停止（输入设备可能已断开）"
                    : "音频采集中断：" + FriendlyMessage(exception);
            }

            _fault = new PipelineFault(fromOutput, message, exception);
        }

        /// <summary>Stops and disposes every resource exactly once. Safe from any thread.</summary>
        public void DisposeResources()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            Stopping = true;
            StopStatusTimer();

            // Unsubscribe first so tearing the pipeline down cannot call back into the engine.
            try { _capture.DataAvailable -= OnDataAvailable; } catch { }
            try { _capture.RecordingStopped -= OnRecordingStopped; } catch { }
            try { _output.PlaybackStopped -= OnPlaybackStopped; } catch { }

            // Stop playback first so the speakers are silenced as quickly as possible.
            try { _output.Stop(); } catch (Exception ex) { _engine.TryLogError("停止音频输出失败", ex); }
            try { _output.Dispose(); } catch (Exception ex) { _engine.TryLogError("释放音频输出失败", ex); }
            try { _capture.Dispose(); } catch (Exception ex) { _engine.TryLogError("释放音频采集失败", ex); }
            try { _resampler?.Dispose(); } catch (Exception ex) { _engine.TryLogError("释放音频重采样器失败", ex); }
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs e) => _engine.HandleCaptureData(this, e);

        private void OnRecordingStopped(object? sender, StoppedEventArgs e) =>
            _engine.OnPipelineStopped(this, fromOutput: false, e.Exception);

        private void OnPlaybackStopped(object? sender, StoppedEventArgs e) =>
            _engine.OnPipelineStopped(this, fromOutput: true, e.Exception);
    }
}
