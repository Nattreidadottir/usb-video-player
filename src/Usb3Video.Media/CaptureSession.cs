using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;
using Vortice.MediaFoundation;

namespace Usb3Video.Media;

public sealed record CaptureRuntimeInfo(
    CaptureMode Mode,
    string DecoderName,
    bool IsHardwareDecoding,
    FramePixelFormat FramePixelFormat,
    bool UsesGpuBuffers,
    int OutputWidth,
    int OutputHeight,
    string PipelineDescription);

/// <summary>
/// One live Media Foundation capture pipeline for a single mode. A session is single-use:
/// changing format, decoder or device creates a fresh session.
/// </summary>
public sealed class MediaFoundationCaptureSession : IDisposable
{
    private static readonly Lazy<DecoderCatalog> Decoders = new(LoadDecoderCatalog);

    private readonly GraphicsDeviceContext? _gfx;
    private readonly IVideoFrameSink _sink;
    private readonly IAppLog _log;
    private readonly CaptureDeviceInfo _device;
    private readonly CaptureMode _requestedMode;
    private readonly VideoSettings _settings;
    private readonly ManualResetEventSlim _openCompleted = new(false);
    private Thread? _thread;
    private volatile bool _stopRequested;
    private volatile bool _firstFrameRaised;
    private long _framesReceived;
    private long _framesRendered;
    private long _bitrateWindowBytes;
    private long _bitrateWindowStartTicks;
    private double _measuredBitsPerSecond;
    private CaptureRuntimeInfo? _runtimeInfo;
    private Exception? _openError;
    private bool _disposed;

    public event Action<CaptureRuntimeInfo>? FirstFrame;
    public event Action<Exception?>? Faulted;
    public event Action<CaptureRuntimeInfo>? PipelineOpened;

    public MediaFoundationCaptureSession(
        GraphicsDeviceContext? gfx,
        IVideoFrameSink sink,
        CaptureDeviceInfo device,
        CaptureMode requestedMode,
        VideoSettings settings,
        IAppLog log)
    {
        _gfx = gfx;
        _sink = sink;
        _device = device;
        _requestedMode = requestedMode;
        _settings = settings;
        _log = log;
    }

    public bool IsRunning => _thread is { IsAlive: true } && !_stopRequested;
    public CaptureRuntimeInfo? RuntimeInfo => _runtimeInfo;
    public long FramesReceived => Interlocked.Read(ref _framesReceived);
    public long FramesRendered => Interlocked.Read(ref _framesRendered);

    /// <summary>
    /// Smoothed data rate of frames delivered by the capture pipeline (bits per second), sampled
    /// over ~0.5 s windows. For decoded and GPU-buffer sources this is the (uncompressed) frame
    /// data rate; 0 until the first measurement window completes.
    /// </summary>
    public double MeasuredBitsPerSecond => _measuredBitsPerSecond;

    public void Start()
    {
        if (_thread is not null) throw new InvalidOperationException("采集会话只能启动一次。");
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "Usb3Video-Capture",
        };
        _thread.Start();
    }

    /// <summary>Waits briefly for the pipeline to open (diagnostics / deterministic switch ordering).</summary>
    public bool WaitForOpen(TimeSpan timeout) => _openCompleted.Wait(timeout);

    public Exception? OpenError => _openError;

    private void Run()
    {
        IMFMediaSource? source = null;
        IMFSourceReader? reader = null;
        Exception? failure = null;
        CaptureRuntimeInfo? runtime = null;
        try
        {
            using var mfLease = MediaFoundationRuntime.Acquire();
            var opened = OpenWithFallbacks();
            source = opened.Source;
            reader = opened.Reader;
            runtime = opened.Info;
            _runtimeInfo = runtime;
            _openCompleted.Set();
            PipelineOpened?.Invoke(runtime);

            var frameInfo = new VideoFrameInfo(runtime.OutputWidth, runtime.OutputHeight, runtime.FramePixelFormat);
            while (!_stopRequested)
            {
                IMFSample? sample;
                SourceReaderFlag flags;
                try
                {
                    sample = reader.ReadSample(
                        SourceReaderIndex.FirstVideoStream,
                        SourceReaderControlFlag.None,
                        out _,
                        out flags,
                        out _);
                }
                catch (Exception ex)
                {
                    failure = ex;
                    break;
                }

                if (sample is null)
                {
                    if ((flags & SourceReaderFlag.Error) != 0)
                    {
                        failure = new InvalidOperationException("采集卡报告视频流错误（设备可能已断开）。");
                        break;
                    }
                    continue;
                }

                if (_stopRequested)
                {
                    sample.Dispose();
                    break;
                }

                using (sample)
                {
                    Interlocked.Increment(ref _framesReceived);
                    RecordBitrate(sample, runtime);
                    var rendered = DeliverSample(sample, runtime, frameInfo);
                    if (rendered) Interlocked.Increment(ref _framesRendered);
                }

                if (!_firstFrameRaised)
                {
                    _firstFrameRaised = true;
                    FirstFrame?.Invoke(runtime);
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            _openError = ex;
            _openCompleted.Set();
        }
        finally
        {
            _openCompleted.Set();
            try { reader?.Dispose(); } catch { }
            try { source?.Shutdown(); } catch { }
            try { source?.Dispose(); } catch { }
            if (!_stopRequested && failure is not null)
            {
                _log.Warn($"视频采集会话结束：{MediaFoundationDeviceCatalog.DescribeError(failure)}");
                Faulted?.Invoke(failure);
            }
        }
    }

    private void RecordBitrate(IMFSample sample, CaptureRuntimeInfo runtime)
    {
        try
        {
            long bytes;
            try { bytes = sample.TotalLength; }
            catch { bytes = 0; }
            if (bytes <= 0) bytes = EstimateFrameBytes(runtime);

            var now = Stopwatch.GetTimestamp();
            if (_bitrateWindowStartTicks == 0)
            {
                _bitrateWindowStartTicks = now;
                _bitrateWindowBytes = 0;
            }
            _bitrateWindowBytes += bytes;
            var elapsed = (now - _bitrateWindowStartTicks) / (double)Stopwatch.Frequency;
            if (elapsed >= 0.5)
            {
                double bps = _bitrateWindowBytes * 8.0 / elapsed;
                _measuredBitsPerSecond = _measuredBitsPerSecond <= 0
                    ? bps
                    : _measuredBitsPerSecond * 0.35 + bps * 0.65;
                _bitrateWindowBytes = 0;
                _bitrateWindowStartTicks = now;
            }
        }
        catch
        {
            // Bitrate is informational only; never disturb capture.
        }
    }

    private static long EstimateFrameBytes(CaptureRuntimeInfo runtime)
    {
        long pixels = (long)runtime.OutputWidth * runtime.OutputHeight;
        if (pixels <= 0) return 0;
        return runtime.FramePixelFormat == FramePixelFormat.Nv12 ? pixels * 3 / 2 : pixels * 4;
    }

    private bool DeliverSample(IMFSample sample, CaptureRuntimeInfo runtime, VideoFrameInfo frameInfo)
    {
        try
        {
            using var buffer = sample.ConvertToContiguousBuffer();
            if (runtime.UsesGpuBuffers)
            {
                using var dxgiBuffer = buffer.QueryInterfaceOrNull<IMFDXGIBuffer>();
                if (dxgiBuffer is not null)
                {
                    var texturePtr = dxgiBuffer.GetResource(typeof(Vortice.Direct3D11.ID3D11Texture2D).GUID);
                    if (texturePtr == IntPtr.Zero) return false;
                    return _sink.RenderGpu(texturePtr, dxgiBuffer.SubresourceIndex, frameInfo);
                }

                _log.Warn("解码器返回了 CPU 缓冲区而非 GPU 纹理，当前帧无法直接呈现。");
                return false;
            }

            using var buffer2D = buffer.QueryInterfaceOrNull<IMF2DBuffer>();
            if (buffer2D is not null)
            {
                buffer2D.Lock2D(out var scanline0, out var pitch);
                try
                {
                    if (scanline0 == IntPtr.Zero || pitch == 0) return false;
                    var absPitch = Math.Abs(pitch);
                    var length = checked(absPitch * frameInfo.Height);
                    unsafe
                    {
                        var span = new ReadOnlySpan<byte>((void*)scanline0, length);
                        return _sink.RenderCpu(span, absPitch, frameInfo);
                    }
                }
                finally
                {
                    buffer2D.Unlock2D();
                }
            }

            buffer.Lock(out var data, out _, out var currentLength);
            try
            {
                if (data == IntPtr.Zero) return false;
                unsafe
                {
                    var span = new ReadOnlySpan<byte>((void*)data, currentLength);
                    return _sink.RenderCpu(span, frameInfo.Width * 4, frameInfo);
                }
            }
            finally
            {
                buffer.Unlock();
            }
        }
        catch (Exception ex)
        {
            _log.Error("处理视频帧时出错", ex);
            return false;
        }
    }

    private OpenedPipeline OpenWithFallbacks()
    {
        var attempts = new List<PipelineAttempt>();
        if (_settings.Decoder == DecoderPreference.Auto && _gfx is not null)
        {
            attempts.Add(new PipelineAttempt(UseGpuBuffers: true));
        }
        attempts.Add(new PipelineAttempt(UseGpuBuffers: false));

        Exception? last = null;
        foreach (var attempt in attempts)
        {
            for (var retry = 0; retry < 4; retry++)
            {
                try
                {
                    var opened = OpenPipeline(attempt);
                    _log.Info($"已打开采集管线：{opened.Info.Mode.DisplayName}，{opened.Info.DecoderName}，输出 {opened.Info.OutputWidth}×{opened.Info.OutputHeight} {opened.Info.FramePixelFormat}，{(attempt.UseGpuBuffers ? "GPU 缓冲区" : "CPU 缓冲区")}。");
                    return opened;
                }
                catch (Exception ex)
                {
                    last = ex;
                    if (!MediaFoundationDeviceCatalog.IsTransientOpenError(ex) || retry == 3) break;
                    _log.Info($"打开采集管线暂时失败，正在重试（{retry + 1}/4）：{MediaFoundationDeviceCatalog.DescribeError(ex)}");
                    Thread.Sleep(250 * (retry + 1));
                }
            }
            _log.Warn($"{(attempt.UseGpuBuffers ? "GPU" : "软件")}采集管线不可用，尝试下一种方式：{(last is null ? "未知错误" : MediaFoundationDeviceCatalog.DescribeError(last))}");
        }

        throw new InvalidOperationException(last is null ? "无法打开采集卡。" : MediaFoundationDeviceCatalog.DescribeError(last), last);
    }

    private OpenedPipeline OpenPipeline(PipelineAttempt attempt)
    {
        IMFActivateCollection? devices = null;
        IMFMediaSource? source = null;
        IMFSourceReader? reader = null;
        try
        {
            devices = MediaFactory.MFEnumVideoDeviceSources();
            var activate = MediaFoundationDeviceCatalog.FindActivate(devices, _device)
                ?? throw new InvalidOperationException("采集卡当前未连接。");
            source = activate.ActivateObject<IMFMediaSource>();

            IMFAttributes attributes;
            if (attempt.UseGpuBuffers)
            {
                attributes = MediaFactory.MFCreateAttributes(4);
                attributes.Set(SourceReaderAttributeKeys.D3DManager, _gfx!.DeviceManager);
                attributes.Set(SinkWriterAttributeKeys.ReadwriteEnableHardwareTransforms, true);
                attributes.Set(SourceReaderAttributeKeys.EnableAdvancedVideoProcessing, true);
                attributes.Set(SourceReaderAttributeKeys.DisableDxva, false);
            }
            else
            {
                attributes = MediaFactory.MFCreateAttributes(1);
                // NB: Media Foundation rejects EnableVideoProcessing together with a D3D manager.
                attributes.Set(SourceReaderAttributeKeys.EnableVideoProcessing, true);
            }

            var stageWatch = Stopwatch.StartNew();
            using (attributes)
                reader = MediaFactory.MFCreateSourceReaderFromMediaSource(source, attributes);
            var readerMs = stageWatch.ElapsedMilliseconds;
            reader.SetStreamSelection(SourceReaderIndex.AllStreams, false);
            reader.SetStreamSelection(SourceReaderIndex.FirstVideoStream, true);

            using var nativeType = ResolveNativeType(reader, _requestedMode);
            var nativeMode = MediaFoundationDeviceCatalog.Parse(nativeType, _requestedMode.NativeIndex) ?? _requestedMode;
            stageWatch.Restart();
            reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, nativeType);
            var nativeMs = stageWatch.ElapsedMilliseconds;

            var nv12Eligible = nativeMode.Format is VideoFormatKind.Mjpeg or VideoFormatKind.H264 or VideoFormatKind.Hevc or VideoFormatKind.Nv12;
            var outputCandidates = new List<OutputCandidate>();
            if (attempt.UseGpuBuffers)
            {
                if (nv12Eligible) outputCandidates.Add(new OutputCandidate(FramePixelFormat.Nv12));
                outputCandidates.Add(new OutputCandidate(FramePixelFormat.Bgra32));
            }
            else
            {
                outputCandidates.Add(new OutputCandidate(FramePixelFormat.Bgra32));
            }

            Exception? lastOutputError = null;
            foreach (var candidate in outputCandidates)
            {
                using var outputType = CreateOutputType(candidate.PixelFormat, nativeMode);
                stageWatch.Restart();
                try
                {
                    reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, outputType);
                }
                catch (Exception ex)
                {
                    lastOutputError = ex;
                    _log.Info($"输出类型 {candidate.PixelFormat} 不可用，继续尝试：{MediaFoundationDeviceCatalog.DescribeError(ex)}");
                    continue;
                }

                using var current = reader.GetCurrentMediaType(SourceReaderIndex.FirstVideoStream);
                MediaFactory.MFGetAttributeSize(current, MediaTypeAttributeKeys.FrameSize, out var outW, out var outH);
                var width = outW > 0 ? (int)outW : nativeMode.Width;
                var height = outH > 0 ? (int)outH : nativeMode.Height;
                var decoder = InspectDecoder(reader, nativeMode.Format, attempt.UseGpuBuffers, _log);
                var outputMs = stageWatch.ElapsedMilliseconds;
                if (readerMs + nativeMs + outputMs > 700)
                    _log.Info($"采集管线建立耗时：读取器 {readerMs} ms，选择原生格式 {nativeMs} ms，协商输出格式 {outputMs} ms。");
                var info = new CaptureRuntimeInfo(
                    nativeMode,
                    decoder.Name,
                    decoder.IsHardware,
                    candidate.PixelFormat,
                    attempt.UseGpuBuffers,
                    width,
                    height,
                    attempt.UseGpuBuffers
                        ? (candidate.PixelFormat == FramePixelFormat.Nv12 ? "Media Foundation → D3D11 NV12 纹理 → HLSL 色彩转换" : "Media Foundation → D3D11 BGRA 纹理 → 全屏呈现")
                        : "Media Foundation → CPU BGRA → D3D11 动态纹理");
                var result = new OpenedPipeline(source, reader, info);
                source = null;
                reader = null;
                return result;
            }

            throw lastOutputError ?? new InvalidOperationException("没有可用的视频输出类型。");
        }
        catch
        {
            try { reader?.Dispose(); } catch { }
            try { source?.Shutdown(); } catch { }
            try { source?.Dispose(); } catch { }
            throw;
        }
        finally
        {
            try { devices?.Dispose(); } catch { }
        }
    }

    private static IMFMediaType ResolveNativeType(IMFSourceReader reader, CaptureMode requested)
    {
        var count = 0;
        while (true)
        {
            try { using var t = reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, count); count++; }
            catch { break; }
        }

        if (requested.NativeIndex >= 0 && requested.NativeIndex < count)
        {
            var candidate = reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, requested.NativeIndex);
            var parsed = MediaFoundationDeviceCatalog.Parse(candidate, requested.NativeIndex);
            if (parsed is not null && string.Equals(parsed.Key, requested.Key, StringComparison.OrdinalIgnoreCase))
                return candidate;
            candidate.Dispose();
        }

        for (var i = 0; i < count; i++)
        {
            var candidate = reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, i);
            var parsed = MediaFoundationDeviceCatalog.Parse(candidate, i);
            if (parsed is not null && string.Equals(parsed.Key, requested.Key, StringComparison.OrdinalIgnoreCase))
                return candidate;
            candidate.Dispose();
        }

        throw new InvalidOperationException($"采集卡不再支持模式 {requested.DisplayName}，请重新探测采集卡。");
    }

    private static IMFMediaType CreateOutputType(FramePixelFormat format, CaptureMode native)
    {
        var outputType = MediaFactory.MFCreateMediaType();
        outputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        outputType.Set(
            MediaTypeAttributeKeys.Subtype,
            format == FramePixelFormat.Nv12 ? VideoFormatGuids.NV12 : VideoFormatGuids.Rgb32);
        MediaFactory.MFSetAttributeSize(outputType, MediaTypeAttributeKeys.FrameSize, (uint)native.Width, (uint)native.Height);
        MediaFactory.MFSetAttributeRatio(
            outputType,
            MediaTypeAttributeKeys.FrameRate,
            (uint)Math.Max(1, native.FrameRateNumerator),
            (uint)Math.Max(1, native.FrameRateDenominator));
        return outputType;
    }

    private static DecoderDescription InspectDecoder(IMFSourceReader reader, VideoFormatKind format, bool gpuPipeline, IAppLog log)
    {
        var compressed = format is VideoFormatKind.Mjpeg or VideoFormatKind.H264 or VideoFormatKind.Hevc;
        if (!compressed)
        {
            return gpuPipeline
                ? new DecoderDescription("GPU 视频处理器（源生格式，无需解码）", false)
                : new DecoderDescription("CPU 源生格式（无需解码）", false);
        }

        string? name = null;
        string? friendlyName = null;
        var clsid = Guid.Empty;
        var d3dAware = false;
        var transformAsync = false;
        try
        {
            // Windows 11's camera source exposes the top-level async transform for the whole media
            // source (MF_SOURCE_READER_MEDIASOURCE). Older readers expose it per video stream.
            nint ptr = IntPtr.Zero;
            Exception? lastError = null;
            foreach (var streamIndex in new[] { SourceReaderIndex.MediaSource, SourceReaderIndex.FirstVideoStream })
            {
                try
                {
                    ptr = reader.GetServiceForStream(streamIndex, Guid.Empty, typeof(IMFTransform).GUID);
                    if (ptr != IntPtr.Zero) break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }

            if (ptr != IntPtr.Zero)
            {
                using var transform = new IMFTransform(ptr);
                using var attrs = transform.Attributes;
                try { clsid = attrs.GetGUID(TransformAttributeKeys.MftTransformClsidAttribute); } catch { }
                try { friendlyName = attrs.GetString(TransformAttributeKeys.MftFriendlyNameAttribute); } catch { }
                try { d3dAware = attrs.GetUInt32(TransformAttributeKeys.D3D11Aware) != 0; } catch { }
                try { transformAsync = attrs.GetUInt32(TransformAttributeKeys.TransformAsync) != 0; } catch { }
            }
            else
            {
                log.Info("解码器探测：Source Reader 未公开内部解码 MFT" +
                         (lastError is not null ? "（" + lastError.Message.Split('\n')[0] + "）" : "。"));
            }
        }
        catch (Exception ex)
        {
            log.Info("解码器探测失败（仅诊断信息）：" + ex.Message);
        }

        var catalog = Decoders.Value;
        if (clsid != Guid.Empty && catalog.NamesByClsid.TryGetValue(clsid, out var byClsid)) name = byClsid;
        if (name is null && !string.IsNullOrWhiteSpace(friendlyName)) name = friendlyName.Trim();
        var hardwareFallback = gpuPipeline ? FindHardwareName(catalog, format) : null;
        if (name is null && gpuPipeline && transformAsync && d3dAware && hardwareFallback is not null) name = hardwareFallback;
        if (name is null && gpuPipeline && transformAsync && d3dAware) name = "Media Foundation 异步 GPU 解码器";
        if (name is null) name = gpuPipeline ? "Media Foundation GPU 解码管线" : "Media Foundation 软件解码器";

        var vendorHardware = name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Intel", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Hardware", StringComparison.OrdinalIgnoreCase);
        var standaloneSoftwareMjpeg = name.Equals("MJPEG Decoder MFT", StringComparison.OrdinalIgnoreCase);
        var hardwareByCatalog = (clsid != Guid.Empty && catalog.HardwareClsids.Contains(clsid))
            || catalog.HardwareNames.Contains(name)
            || (hardwareFallback is not null && string.Equals(name, hardwareFallback, StringComparison.OrdinalIgnoreCase));
        var isHardware = gpuPipeline && !standaloneSoftwareMjpeg && (hardwareByCatalog || vendorHardware
            || (d3dAware && transformAsync && hardwareFallback is not null)
            || (d3dAware && (name.Contains("H264", StringComparison.OrdinalIgnoreCase) || name.Contains("H.264", StringComparison.OrdinalIgnoreCase) || name.Contains("HEVC", StringComparison.OrdinalIgnoreCase))));
        log.Info($"解码器探测：CLSID={(clsid == Guid.Empty ? "<未公开>" : clsid.ToString())}，FriendlyName={friendlyName ?? "<无>"}，D3D11Aware={d3dAware}，Async={transformAsync}，硬件解码 MFT={(hardwareFallback ?? "<无>")}，GPU管线={gpuPipeline}，采用={(isHardware ? "硬件解码" : "软件解码")}。");
        return new DecoderDescription(
            name + (isHardware ? "（硬件解码）" : gpuPipeline ? "（GPU 管线）" : "（软件解码）"),
            isHardware);
    }

    private static string? FindHardwareName(DecoderCatalog catalog, VideoFormatKind format)
    {
        var aliases = format switch
        {
            VideoFormatKind.Mjpeg => new[] { "MJPEG", "JPEG" },
            VideoFormatKind.H264 => new[] { "H264", "H.264", "AVC" },
            VideoFormatKind.Hevc => new[] { "HEVC", "H.265", "H265" },
            _ => Array.Empty<string>(),
        };
        if (aliases.Length == 0) return null;
        foreach (var hardwareName in catalog.HardwareNames)
        {
            if (aliases.Any(alias => hardwareName.Contains(alias, StringComparison.OrdinalIgnoreCase)))
                return hardwareName;
        }
        return null;
    }

    private static DecoderCatalog LoadDecoderCatalog()
    {
        var names = new Dictionary<Guid, string>();
        var hardwareClsids = new HashSet<Guid>();
        var hardwareNames = new List<string>();
        try
        {
            using var lease = MediaFoundationRuntime.Acquire();
            using var activations = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoDecoder, 0x3F, null, null);
            foreach (var item in activations)
            {
                try
                {
                    var clsid = item.GetGUID(TransformAttributeKeys.MftTransformClsidAttribute);
                    var name = item.GetString(TransformAttributeKeys.MftFriendlyNameAttribute);
                    if (clsid != Guid.Empty && !string.IsNullOrWhiteSpace(name)) names[clsid] = name;
                }
                catch { }
            }

            using var hardware = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoDecoder, 0x4, null, null);
            foreach (var item in hardware)
            {
                try
                {
                    var clsid = item.GetGUID(TransformAttributeKeys.MftTransformClsidAttribute);
                    var name = item.GetString(TransformAttributeKeys.MftFriendlyNameAttribute);
                    if (clsid != Guid.Empty) hardwareClsids.Add(clsid);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        hardwareNames.Add(name);
                        if (clsid != Guid.Empty) names[clsid] = name;
                    }
                }
                catch { }
            }
        }
        catch { }
        return new DecoderCatalog(names, hardwareClsids, hardwareNames);
    }

    public void Stop()
    {
        _stopRequested = true;
        var thread = _thread;
        if (thread is not null && thread != Thread.CurrentThread)
        {
            if (!thread.Join(5000))
                _log.Warn("停止采集线程超时；该会话将在下一帧或设备断开后自行退出。");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _openCompleted.Dispose();
    }

    private readonly record struct PipelineAttempt(bool UseGpuBuffers);
    private sealed record OutputCandidate(FramePixelFormat PixelFormat);
    private readonly record struct DecoderDescription(string Name, bool IsHardware);
    private sealed record OpenedPipeline(IMFMediaSource Source, IMFSourceReader Reader, CaptureRuntimeInfo Info);
    private sealed record DecoderCatalog(
        IReadOnlyDictionary<Guid, string> NamesByClsid,
        IReadOnlySet<Guid> HardwareClsids,
        IReadOnlyList<string> HardwareNames);
}
