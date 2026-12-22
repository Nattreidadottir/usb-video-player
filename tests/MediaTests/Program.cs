using System.Diagnostics;
using System.Runtime.InteropServices;
using Usb3Video.Core.Analytics;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;
using Usb3Video.Core.Services;
using Usb3Video.Media;
using Vortice.Direct3D11;
using Vortice.DXGI;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var failures = new List<string>();
var passed = 0;
var log = new ConsoleLog();
void Check(bool condition, string name, string? detail = null)
{
    if (condition) { passed++; Console.WriteLine("PASS: " + name); return; }
    failures.Add(name + (detail is null ? "" : " — " + detail));
    Console.WriteLine("FAIL: " + name + (detail is null ? "" : " — " + detail));
}

var hwnd = CreateWindowEx(0, "STATIC", "Usb3VideoMediaTests", 0x80000000u | 0x10000000u, -10000, -10000, 960, 540, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
if (hwnd == IntPtr.Zero) { Console.Error.WriteLine("Could not create hidden host window"); return 2; }

try
{
    using var mfLease = MediaFoundationRuntime.Acquire();
    var devices = MediaFoundationDeviceCatalog.EnumerateDevices();
    Check(devices.Count > 0, "enumerates at least one video capture device");
    // Default selection must not depend on any specific product name ("USB3 Video" is just one
    // reference card's device name): it chooses an external USB video input instead.
    var syntheticNonUsbTested = new[]
    {
        new CaptureDeviceInfo { Name = "USB3 Video", SymbolicLink = "pci#ven_0001", IsUsb = false, IsTestedDevice = true },
        new CaptureDeviceInfo { Name = "Generic USB Capture", SymbolicLink = "usb#vid_0002", IsUsb = true, IsTestedDevice = false },
    };
    var syntheticPick = MediaFoundationDeviceCatalog.PickDevice(syntheticNonUsbTested, new VideoSettings());
    Check(syntheticPick?.Name == "Generic USB Capture", "default selection chooses external USB input, not a tested product name", syntheticPick?.Name);
    var syntheticWithWebcam = new[]
    {
        new CaptureDeviceInfo { Name = "Integrated Webcam", SymbolicLink = "usb#vid_0003", IsUsb = true, IsTestedDevice = false },
        new CaptureDeviceInfo { Name = "HDMI Capture", SymbolicLink = "usb#vid_0004", IsUsb = true, IsTestedDevice = false },
    };
    var webcamPick = MediaFoundationDeviceCatalog.PickDevice(syntheticWithWebcam, new VideoSettings());
    Check(webcamPick?.Name == "HDMI Capture", "default selection skips a built-in webcam when another USB video input exists", webcamPick?.Name);

    var autoPicked = MediaFoundationDeviceCatalog.PickDevice(devices, new VideoSettings());
    Check(autoPicked is not null && autoPicked.IsUsb, "automatic device pick chooses an external USB video input", autoPicked?.Name);
    Check(devices.All(d => d.IsExperimental == !d.IsTestedDevice), "devices other than the tested reference are marked experimental");
    var device = autoPicked ?? devices.First();
    log.Info("device=" + device.Name);

    var probe = MediaFoundationDeviceCatalog.ProbeModes(device, log);
    Check(probe.RawTypeCount >= 100, "raw native media types discovered", probe.RawTypeCount.ToString());
    Check(probe.Modes.Count >= 100, "unique capture modes enumerated", probe.Modes.Count.ToString());
    var formats = probe.Modes.Select(m => m.Format).Distinct().ToList();
    Check(formats.Contains(VideoFormatKind.Mjpeg), "format MJPEG detected");
    Check(formats.Contains(VideoFormatKind.Nv12), "format NV12 detected");
    Check(formats.Contains(VideoFormatKind.Yuy2), "format YUY2 detected");
    Check(formats.Contains(VideoFormatKind.Rgb24), "format RGB24 detected");
    var resolutions = probe.Modes.Select(m => $"{m.Width}x{m.Height}").Distinct().ToList();
    Check(resolutions.Contains("3840x2160") && resolutions.Contains("1920x1080") && resolutions.Contains("1280x720"), "common resolutions detected");
    Check(resolutions.Contains("2560x1440") && resolutions.Contains("4096x2160") && resolutions.Contains("800x600"), "full resolution set detected");
    var frameRates = probe.Modes.Select(m => Math.Round(m.FrameRate, 1)).Distinct().ToList();
    Check(frameRates.Contains(60) && frameRates.Contains(30) && frameRates.Contains(50), "30/50/60 fps detected");
    Check(frameRates.Contains(120) && frameRates.Any(f => Math.Abs(f - 240) < 0.1), "120/240 fps detected");
    var recommended = ModeSelection.ChooseRecommended(probe.Modes);
    Console.WriteLine("  native average bitrate (recommended): " + (recommended.AverageBitrate?.ToString() ?? "not reported"));
    Check(recommended.Key == "3840x2160@60:Mjpeg", "recommended mode is 3840x2160@60 MJPEG", recommended.Key);
    Check(recommended.DetectedColorSpace == ColorSpaceKind.Bt709 && recommended.DetectedColorRange == ColorRangeKind.Full, "recommended mode carries detected BT.709/full colour metadata", $"{recommended.DetectedColorSpace}/{recommended.DetectedColorRange}");

    using var gfx = GraphicsDeviceContext.Create(log);
    Check(gfx.AdapterName.Length > 0, "D3D11 hardware device created", gfx.AdapterName);
    using var presenter = new D3D11VideoPresenter(gfx, hwnd, BufferProfile.LowLatency, log);

    // --- Native-resolution 512x512 centre-crop sampler (CPU path) ---
    {
        var cropObserver = new CropFrameObserver();
        presenter.ResolutionIntervalMs = 100;
        presenter.ResolutionObserver = cropObserver;
        var synthetic = new byte[640 * 480 * 4];
        for (var y = 0; y < 480; y++)
            for (var x = 0; x < 640; x++)
            {
                var o = (y * 640 + x) * 4;
                var v = (byte)((x * 3 + y * 5) & 0xFF);
                synthetic[o] = v; synthetic[o + 1] = v; synthetic[o + 2] = v; synthetic[o + 3] = 255;
            }
        var renderedCrop = presenter.RenderCpu(synthetic, 640 * 4, new VideoFrameInfo(640, 480, FramePixelFormat.Bgra32));
        Check(renderedCrop, "synthetic CPU frame rendered for crop sampler");
        Check(cropObserver.Frame is not null && cropObserver.Width == 512 && cropObserver.Height == 512,
            "native-resolution crop observer receives 512x512 frame", $"{cropObserver.Width}x{cropObserver.Height}");
        Check(cropObserver.Frame is not null && cropObserver.Frame.Any(b => b != 0 && b != 255),
            "native-resolution crop frame contains image data");
        presenter.ResolutionObserver = null;
    }

    // --- Native-resolution mosaic sampler (GPU path) must be independent of the player window size ---
    {
        var cropObserver = new CropFrameObserver();
        presenter.ResolutionIntervalMs = 100; // property clamps to >= 100 ms
        presenter.ResolutionObserver = cropObserver;

        var texDesc = new Texture2DDescription
        {
            Width = 512, Height = 512, MipLevels = 1, ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Dynamic, BindFlags = BindFlags.ShaderResource, CPUAccessFlags = CpuAccessFlags.Write,
        };
        using var source = gfx.Device.CreateTexture2D(texDesc);
        var pattern = new byte[512 * 512 * 4];
        for (var y = 0; y < 512; y++)
            for (var x = 0; x < 512; x++)
            {
                var o = (y * 512 + x) * 4;
                var v = (byte)(((x / 4) * 37 + (y / 4) * 53 + (x < 256 ? 0 : 70) + (y < 256 ? 0 : 140)) & 0xFF);
                pattern[o] = v; pattern[o + 1] = (byte)(v ^ 0x55); pattern[o + 2] = (byte)(v ^ 0xAA); pattern[o + 3] = 255;
            }
        var mapped = gfx.Context.Map(source, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        unsafe
        {
            fixed (byte* srcBase = pattern)
            {
                var dstBase = (byte*)mapped.DataPointer;
                for (var y = 0; y < 512; y++)
                    Buffer.MemoryCopy(srcBase + (long)y * 512 * 4, dstBase + (long)y * mapped.RowPitch, 512 * 4, 512 * 4);
            }
        }
        gfx.Context.Unmap(source, 0);

        byte[]? SampleAt(int w, int h)
        {
            Thread.Sleep(140);
            SetWindowPos(hwnd, IntPtr.Zero, -10000, -10000, w, h, 0x0004 | 0x0010);
            cropObserver.Frame = null;
            // RenderGpu wraps the pointer in a COM wrapper and releases it when done; add a reference so
            // the test-owned texture survives multiple samples.
            source.AddRef();
            var ok = presenter.RenderGpu(source.NativePointer, 0, new VideoFrameInfo(512, 512, FramePixelFormat.Bgra32));
            Check(ok, $"synthetic GPU frame rendered at window {w}x{h}");
            return cropObserver.Frame;
        }
        var small = SampleAt(320, 180);
        var medium = SampleAt(960, 540);
        var large = SampleAt(1600, 900);
        Check(small is not null && small.Length == 512 * 512 * 4, "GPU crop produces 512x512 mosaic");
        Check(small is not null && medium is not null && small.AsSpan().SequenceEqual(medium), "GPU crop identical at 320x180 and 960x540 windows");
        Check(small is not null && large is not null && small.AsSpan().SequenceEqual(large), "GPU crop identical at 320x180 and 1600x900 windows");
        Check(small is not null && small.Any(b => b != 0 && b != 255), "GPU mosaic contains sampled pixel data");
        presenter.ResolutionObserver = null;
        SetWindowPos(hwnd, IntPtr.Zero, -10000, -10000, 960, 540, 0x0004 | 0x0010);
    }

    CaptureRuntimeInfo? RunMode(string label, CaptureMode mode, DecoderPreference decoder, FramePixelFormat expectedFormat,
        int waitMs, int minFrames, bool? expectHardware = null, string? expectedDecoderContains = null, int timeoutMs = 20000)
    {
        Console.WriteLine($"\n--- {label}: {mode.DisplayName}, decoder={decoder}, expecting {expectedFormat} ---");
        var settings = new VideoSettings { Decoder = decoder, Buffering = BufferProfile.LowLatency };
        using var session = new MediaFoundationCaptureSession(gfx, presenter, device, mode, settings, log);
        using var firstFrame = new ManualResetEventSlim(false);
        Exception? fault = null;
        CaptureRuntimeInfo? runtime = null;
        session.FirstFrame += info =>
        {
            runtime = info;
            firstFrame.Set();
        };
        session.Faulted += ex =>
        {
            fault = ex ?? new Exception("unknown fault");
            firstFrame.Set();
        };
        session.Start();
        var signaled = firstFrame.Wait(timeoutMs);
        if (!signaled)
        {
            Check(false, label + " first frame within timeout", $"no first frame in {timeoutMs} ms; received={session.FramesReceived}");
            session.Stop();
            return null;
        }
        if (runtime is null)
        {
            Check(false, label + " opened and decoded", fault is null ? "no runtime info" : MediaFoundationDeviceCatalog.DescribeError(fault));
            session.Stop();
            return null;
        }

        var renderedBefore = presenter.RenderedFrames;
        var receivedBefore = session.FramesReceived;
        Thread.Sleep(waitMs);
        var runtimeFrames = session.FramesRendered;
        var received = session.FramesReceived - receivedBefore;
        var renderedDelta = presenter.RenderedFrames - renderedBefore;
        session.Stop();
        Thread.Sleep(350);

        Check(runtime.FramePixelFormat == expectedFormat, label + " output pixel format", $"{runtime.FramePixelFormat} vs {expectedFormat}");
        Check(received >= minFrames, label + " frames flowing", $"received {received} in {waitMs} ms (need {minFrames})");
        Check(renderedDelta >= Math.Min(minFrames, 3), label + " frames presented through D3D11", $"presented {renderedDelta} in {waitMs} ms");
        if (expectHardware is not null)
            Check(runtime.IsHardwareDecoding == expectHardware.Value, label + " hardware-decode flag", $"{runtime.IsHardwareDecoding} ({runtime.DecoderName})");
        if (expectedDecoderContains is not null)
            Check(runtime.DecoderName.Contains(expectedDecoderContains, StringComparison.OrdinalIgnoreCase), label + " decoder label contains " + expectedDecoderContains, runtime.DecoderName);
        Check(runtime.OutputWidth == mode.Width && runtime.OutputHeight == mode.Height, label + " output size matches mode", $"{runtime.OutputWidth}x{runtime.OutputHeight}");
        Console.WriteLine($"  frames received={received}, rendered={renderedDelta}, totalRendered={runtimeFrames}, hardware={runtime.IsHardwareDecoding}, decoder={runtime.DecoderName}");
        return runtime;
    }

    CaptureMode Find(Func<IReadOnlyList<CaptureMode>, CaptureMode?> selector, string label)
    {
        var m = selector(probe.Modes);
        if (m is null) throw new InvalidOperationException("Mode not found: " + label);
        return m;
    }

    // 1) Default: 4K60 MJPEG -> NV12 GPU, hardware decode
    var r1 = RunMode("4K60 MJPEG hardware", recommended, DecoderPreference.Auto, FramePixelFormat.Nv12, 1800, 30, true, "NVIDIA");
    if (r1 is not null)
    {
        // Simulate a user resize: presenter must resize lazily on the next frame without stopping capture.
        using var resizeSession = new MediaFoundationCaptureSession(gfx, presenter, device, recommended, new VideoSettings { Decoder = DecoderPreference.Auto, Buffering = BufferProfile.LowLatency }, log);
        using var firstFrame = new ManualResetEventSlim(false);
        resizeSession.FirstFrame += _ => firstFrame.Set();
        resizeSession.Start();
        if (firstFrame.Wait(15000))
        {
            var before = presenter.RenderedFrames;
            SetWindowPos(hwnd, IntPtr.Zero, -10000, -10000, 1280, 720, 0x0004 | 0x0010);
            Thread.Sleep(900);
            var after = presenter.RenderedFrames;
            Check(after - before >= 12, "presentation continues after HWND resize (960x540 -> 1280x720)", $"{after - before} frames in 900 ms");
            SetWindowPos(hwnd, IntPtr.Zero, -10000, -10000, 960, 540, 0x0004 | 0x0010);
            Thread.Sleep(250);
        }
        else
        {
            Check(false, "resize session first frame");
        }
        resizeSession.Stop();
        Thread.Sleep(350);
    }

    // 2) YUY2 GPU RGB32 fallback path
    var yuy2 = Find(ms => ms.FirstOrDefault(m => m.Key == "1920x1080@60:Yuy2"), "1080p60 YUY2");
    RunMode("1080p60 YUY2 GPU conversion", yuy2, DecoderPreference.Auto, FramePixelFormat.Bgra32, 1400, 20, false);

    // 3) RGB24 via GPU RGB32 conversion
    var rgb24 = Find(ms => ms.FirstOrDefault(m => m.Width == 1280 && m.Height == 720 && m.Format == VideoFormatKind.Rgb24 && Math.Abs(m.FrameRate - 60) < 0.1), "720p60 RGB24");
    RunMode("720p60 RGB24 GPU conversion", rgb24, DecoderPreference.Auto, FramePixelFormat.Bgra32, 1200, 12, false);

    // 4) 1080p240 MJPEG
    var m240 = Find(ms => ms.FirstOrDefault(m => m.Width == 1920 && m.Height == 1080 && m.Format == VideoFormatKind.Mjpeg && Math.Abs(m.FrameRate - 240) < 0.1), "1080p240 MJPEG");
    RunMode("1080p240 MJPEG hardware", m240, DecoderPreference.Auto, FramePixelFormat.Nv12, 1500, 30, true, "NVIDIA");

    // 5) DCI 4K 4096x2160 MJPEG
    var m4096 = Find(ms => ms.FirstOrDefault(m => m.Width == 4096 && m.Height == 2160 && m.Format == VideoFormatKind.Mjpeg && Math.Abs(m.FrameRate - 60) < 0.1), "4096x2160@60 MJPEG");
    RunMode("4096x2160@60 MJPEG hardware", m4096, DecoderPreference.Auto, FramePixelFormat.Nv12, 1200, 10, true, "NVIDIA");

    // 6) Native NV12 pass-through
    var nv12 = Find(ms => ms.FirstOrDefault(m => m.Width == 3840 && m.Height == 2160 && m.Format == VideoFormatKind.Nv12 && Math.Abs(m.FrameRate - 60) < 0.1), "4K60 NV12");
    RunMode("4K60 native NV12 GPU", nv12, DecoderPreference.Auto, FramePixelFormat.Nv12, 1400, 8, false);

    // 7) Explicit software decode -> CPU BGRA upload
    var m1080p60mjpeg = Find(ms => ms.FirstOrDefault(m => m.Key == "1920x1080@60:Mjpeg"), "1080p60 MJPEG");
    RunMode("1080p60 MJPEG software CPU fallback", m1080p60mjpeg, DecoderPreference.SoftwareOnly, FramePixelFormat.Bgra32, 1800, 6, false, "软件", 25000);

    Console.WriteLine($"\nMediaTests: {passed} passed, {failures.Count} failed");
}
catch (Exception ex)
{
    Console.Error.WriteLine("FATAL: " + ex);
    failures.Add("fatal: " + ex.Message);
}
finally
{
    DestroyWindow(hwnd);
}

if (failures.Count > 0)
{
    foreach (var f in failures) Console.WriteLine("  - " + f);
    return 1;
}
return 0;

[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

[DllImport("user32.dll")]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool DestroyWindow(IntPtr hwnd);

[DllImport("user32.dll")]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

sealed class CropFrameObserver : IVideoFrameObserver
{
    public byte[]? Frame { get; set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    public void OnSampledFrame(ReadOnlySpan<byte> bgra, int width, int height, double timestampSeconds)
    {
        Width = width;
        Height = height;
        Frame = bgra.ToArray();
    }
}

sealed class ConsoleLog : IAppLog
{
    public string LogDirectory => Path.GetTempPath();
    public void Info(string message) => Console.WriteLine("  [log] " + message);
    public void Warn(string message) => Console.WriteLine("  [log:WARN] " + message);
    public void Error(string message, Exception? exception = null) => Console.WriteLine("  [log:ERROR] " + message + (exception is null ? "" : " :: " + exception.Message));
}
