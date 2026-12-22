using Usb3Video.Core.Analytics;
using Usb3Video.Core.Models;
using Usb3Video.Core.Services;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var failures = new List<string>();
var passed = 0;
void Check(bool condition, string name, string? detail = null)
{
    if (condition) { passed++; return; }
    failures.Add(name + (detail is null ? "" : " — " + detail));
    Console.WriteLine("FAIL: " + name + (detail is null ? "" : " — " + detail));
}
void Equal<T>(T actual, T expected, string name)
{
    if (EqualityComparer<T>.Default.Equals(actual, expected)) { passed++; return; }
    failures.Add($"{name} (expected {expected}, got {actual})");
    Console.WriteLine($"FAIL: {name} (expected {expected}, got {actual})");
}
void Near(double actual, double expected, double eps, string name) => Check(Math.Abs(actual - expected) <= eps, $"{name} (expected {expected}, got {actual})");

CaptureMode Mode(int w, int h, int n, int d, string format, int idx = 0,
    ColorSpaceKind cs = ColorSpaceKind.Bt709, ColorRangeKind cr = ColorRangeKind.Full, int parN = 1, int parD = 1)
{
    var kind = Enum.Parse<VideoFormatKind>(format);
    return new CaptureMode
    {
        NativeIndex = idx, Width = w, Height = h, FrameRateNumerator = n, FrameRateDenominator = d,
        Format = kind, DetectedColorSpace = cs, DetectedColorRange = cr,
        PixelAspectNumerator = parN, PixelAspectDenominator = parD,
    };
}

// ---- CaptureMode helpers ----
var m4k60mjpg = Mode(3840, 2160, 60, 1, "Mjpeg", 127);
var m4k60nv12 = Mode(3840, 2160, 60, 1, "Nv12", 126);
var m4k30yuy2 = Mode(3840, 2160, 30, 1, "Yuy2", 40, cr: ColorRangeKind.Limited);
var m1080p240 = Mode(1920, 1080, 5000000, 20833, "Mjpeg", 52);
var m1080p60yuy2 = Mode(1920, 1080, 60, 1, "Yuy2", 0, cr: ColorRangeKind.Limited);
var m1080p60mjpg = Mode(1920, 1080, 60, 1, "Mjpeg", 56);
var m4096p60mjpg = Mode(4096, 2160, 60, 1, "Mjpeg", 146);
var msquare = new[]
{
    Mode(1600, 1200, 60, 1, "Yuy2", 5, cr: ColorRangeKind.Limited),
    Mode(800, 600, 60, 1, "Yuy2", 35, cr: ColorRangeKind.Limited),
};
var modes = new[] { m1080p60yuy2, m1080p60mjpg, m1080p240, m4k30yuy2, m4k60nv12, m4k60mjpg, m4096p60mjpg };

Near(m4k60mjpg.DisplayAspect, 16.0 / 9.0, 1e-9, "4K display aspect");
Equal(m4k60mjpg.Key, "3840x2160@60:Mjpeg", "mode key");
Equal(m4k60mjpg.DisplayName, "3840×2160 · 60 fps · MJPEG", "mode display name");
Equal(Math.Round(m1080p240.FrameRate, 3), 240.004, "240 fps rational");
Equal(m1080p240.FrameRateLabel, "240 fps", "240 label");
var parMode = Mode(800, 600, 60, 1, "Rgb24", 165, parN: 4, parD: 3);
Near(parMode.DisplayAspect, 16.0 / 9.0, 1e-9, "PAR 4:3 display aspect");

// ---- Recommended mode selection ----
Equal(ModeSelection.ChooseRecommended(modes).NativeIndex, 127, "recommended picks 4K60 MJPEG (not 4096, not 240fps)");
Equal(ModeSelection.ChooseRecommended(new[] { m4k30yuy2, m4k60nv12 }).NativeIndex, 126, "recommended prefers 60fps NV12 over 30fps YUY2");
Equal(ModeSelection.ChooseRecommended(new[] { m4k60nv12, m4k60mjpg }).NativeIndex, 127, "recommended prefers MJPEG over NV12 at same mode");
Equal(ModeSelection.ChooseRecommended(msquare).NativeIndex, 5, "4:3-only card picks largest 4:3");
Equal(ModeSelection.ChooseRecommended(new[] { m1080p240, m1080p60mjpg }).NativeIndex, 56, "recommended avoids >60fps if 60 exists");

var settings = AppSettings.CreateDefault();
Equal(ModeSelection.Resolve(settings, modes)!.NativeIndex, 127, "empty ModeKey resolves recommended");
settings.Video.ModeKey = "1920x1080@60:Mjpeg";
Equal(ModeSelection.Resolve(settings, modes)!.NativeIndex, 56, "explicit ModeKey resolves");
settings.Video.ModeKey = "999x999@1:Mjpeg";
Equal(ModeSelection.Resolve(settings, modes)!.NativeIndex, 127, "stale ModeKey falls back to recommended");

// ---- Format navigation ----
Equal(ModeSelection.WithResolution(modes, m4k60mjpg, 1920, 1080)!.NativeIndex, 56, "resolution switch keeps format+fps");
Equal(ModeSelection.WithResolution(modes, m4k60mjpg, 1920, 1080)!.Format, VideoFormatKind.Mjpeg, "resolution switch format");
Equal(ModeSelection.WithFrameRate(modes, m1080p60mjpg, 5000000, 20833)!.NativeIndex, 52, "frame rate switch to 240");
Equal(ModeSelection.WithFormat(modes, m1080p60mjpg, VideoFormatKind.Yuy2)!.NativeIndex, 0, "format switch to YUY2");
Equal(ModeSelection.WithFormat(modes, m4k60mjpg, VideoFormatKind.Nv12)!.NativeIndex, 126, "format switch to NV12");
Check(ModeSelection.FilterFormats(modes, 1920, 1080).Select(m => m.Format).Distinct().Count() == 2, "formats at 1080p");
Check(ModeSelection.FilterFrameRates(modes, 1920, 1080, VideoFormatKind.Mjpeg).Count == 2, "fps at 1080p MJPEG");

// ---- Colour resolver ----
var autoColor = ColorResolver.Resolve(m4k60mjpg, ColorSpacePreference.Auto, ColorRangePreference.Auto);
Equal(autoColor.Space, ColorSpaceKind.Bt709, "auto color space from driver");
Equal(autoColor.Range, ColorRangeKind.Full, "auto color range from driver");
Check(!autoColor.IsManualOverride, "auto is not override");
var manualColor = ColorResolver.Resolve(m4k60mjpg, ColorSpacePreference.Bt601, ColorRangePreference.Limited);
Equal(manualColor.Space, ColorSpaceKind.Bt601, "manual color space");
Equal(manualColor.Range, ColorRangeKind.Limited, "manual color range");
Check(manualColor.IsManualOverride, "manual override flag");
Near(manualColor.Kr, 0.299, 1e-12, "BT.601 Kr");
Near(manualColor.Kb, 0.114, 1e-12, "BT.601 Kb");
var full709 = new ColorTransform(ColorSpaceKind.Bt709, ColorRangeKind.Full, false).GetShaderCoefficients();
Near(full709[0], 1.0, 1e-6, "full range Y scale");
Near(full709[1], 0.0, 1e-7, "full range Y offset");
Near(full709[2], 2 * (1 - 0.2126), 1e-5, "BT.709 R from Cr");
var limited709 = new ColorTransform(ColorSpaceKind.Bt709, ColorRangeKind.Limited, false).GetShaderCoefficients();
Near(limited709[0], 255.0 / 219.0, 1e-6, "limited range Y scale");
Near(limited709[1], 16.0 / 255.0, 1e-6, "limited range Y offset");
Near(limited709[5], 2 * (1 - 0.0722) * 255 / 224, 1e-5, "limited BT.709 B from Cb");
Near(new ColorTransform(ColorSpaceKind.Bt2020, ColorRangeKind.Full, false).Kr, 0.2627, 1e-12, "BT.2020 Kr");
// White (limited Y=235, C=128) must map to RGB≈1
var white = new ColorTransform(ColorSpaceKind.Bt709, ColorRangeKind.Limited, false).GetShaderCoefficients();
var y = (235.0 / 255.0 - white[1]) * white[0];
Near(y, 1.0, 1e-6, "limited white maps to 1.0");

// ---- Aspect math ----
var fit = AspectMath.FitInside(1920 * 0.86, 1080 * 0.86, 16.0 / 9.0);
Near(fit.Width / fit.Height, 16.0 / 9.0, 1e-9, "fit keeps aspect");
Check(fit.Width <= 1920 * 0.86 + 1e-6 && fit.Height <= 1080 * 0.86 + 1e-6, "fit fits inside");
Check(AspectMath.Matches(1920, 1080, 16.0 / 9.0), "aspect matches");
Check(!AspectMath.Matches(1920, 1200, 16.0 / 9.0), "aspect mismatch detected");
var fit43 = AspectMath.FitInside(1920, 1080, 4.0 / 3.0);
Near(fit43.Width / fit43.Height, 4.0 / 3.0, 1e-9, "4:3 fit");

// ---- WM_SIZING aspect lock (all edges) ----
void CheckSizing(string name, PixelRect start, int edge, double aspect, int minW, int minH,
    int expectedLeft, int expectedTop, int expectedRight, int expectedBottom)
{
    var r = start;
    AspectSizing.Enforce(ref r, edge, aspect, minW, minH);
    Check(r.Left == expectedLeft && r.Top == expectedTop && r.Right == expectedRight && r.Bottom == expectedBottom,
        name, $"got ({r.Left},{r.Top},{r.Right},{r.Bottom}) expected ({expectedLeft},{expectedTop},{expectedRight},{expectedBottom})");
    var w = r.Right - r.Left;
    var h = r.Bottom - r.Top;
    Near(w / (double)h, aspect, Math.Max(1.5 / Math.Max(1, h), 0.001), name + " ratio locked");
}
var startRect = new PixelRect(100, 100, 2100, 1100); // 2000x1000 requested
CheckSizing("bottom-right 16:9", startRect, AspectSizing.BottomRight, 16.0 / 9.0, 320, 180, 100, 100, 2100, 1225);
CheckSizing("right 16:9", startRect, AspectSizing.Right, 16.0 / 9.0, 320, 180, 100, 100, 2100, 1225);
CheckSizing("left 16:9 anchors right", new PixelRect(500, 100, 2500, 1100), AspectSizing.Left, 16.0 / 9.0, 320, 180, 500, 100, 2500, 1225);
CheckSizing("bottom 16:9 anchors top", new PixelRect(100, 100, 600, 600), AspectSizing.Bottom, 16.0 / 9.0, 320, 180, 100, 100, 989, 600);
CheckSizing("top 16:9 anchors bottom", new PixelRect(100, 100, 600, 700), AspectSizing.Top, 16.0 / 9.0, 320, 180, 100, 100, 1167, 700);
CheckSizing("top-left 16:9 anchors right/bottom", new PixelRect(100, 100, 2100, 1200), AspectSizing.TopLeft, 16.0 / 9.0, 320, 180, 100, 75, 2100, 1200);
CheckSizing("top-right 16:9 anchors left/bottom", new PixelRect(100, 100, 2100, 1200), AspectSizing.TopRight, 16.0 / 9.0, 320, 180, 100, 75, 2100, 1200);
CheckSizing("bottom-left 16:9 anchors right/top", new PixelRect(100, 100, 2100, 1200), AspectSizing.BottomLeft, 16.0 / 9.0, 320, 180, 100, 100, 2100, 1225);
CheckSizing("4:3 mode right edge locks to 4:3", new PixelRect(50, 50, 1650, 950), AspectSizing.Right, 4.0 / 3.0, 320, 180, 50, 50, 1650, 1250);
CheckSizing("min size respected for 21:9", new PixelRect(0, 0, 100, 100), AspectSizing.BottomRight, 21.0 / 9.0, 320, 180, 0, 0, 420, 180);
CheckSizing("portrait 9:16 right edge", new PixelRect(0, 0, 900, 1600), AspectSizing.Right, 9.0 / 16.0, 320, 180, 0, 0, 900, 1600);
CheckSizing("16:10 mode locks to 1.6", new PixelRect(0, 0, 1600, 1200), AspectSizing.BottomRight, 16.0 / 10.0, 320, 180, 0, 0, 1600, 1000);

// ---- Settings normalize / store ----
var dirty = AppSettings.CreateDefault();
dirty.Audio.Volume = 3.5;
dirty.Audio.InputDeviceId = null!;
dirty.Video.Decoder = (DecoderPreference)99;
dirty.Window.Width = -50;
dirty.Window.Left = 10;
dirty.Normalize();
Equal(dirty.Audio.Volume, 1.0, "volume clamped/normalized");
Equal(dirty.Audio.InputDeviceId, "", "null audio input device id normalized");
Equal(dirty.Video.Decoder, DecoderPreference.Auto, "invalid enum reset");
Check(dirty.Window.Width is null && dirty.Window.Left is null, "partial invalid bounds cleared");
Check(!new CaptureDeviceInfo { Name = "USB3 Video", IsTestedDevice = true }.IsExperimental, "tested reference device is not experimental");
Check(new CaptureDeviceInfo { Name = "Other Capture Card", IsTestedDevice = false }.IsExperimental, "other capture devices are marked experimental");

// ---- SignalInfo banner labels ----
var bannerInfo = new SignalInfo
{
    Width = 3840, Height = 2160, FrameRate = 59.94, FormatLabel = "MJPEG",
    BitrateBitsPerSecond = 5_971_660_800, IsBitrateEstimated = true,
};
Equal(bannerInfo.ResolutionLabel, "3840×2160", "signal banner resolution label");
Equal(bannerInfo.FrameRateLabel, "59.94 fps", "signal banner fractional fps label");
Equal(bannerInfo.BitrateLabel, "≈ 5.97 Gbps", "signal banner estimated Gbps label");
Equal(new SignalInfo { Width = 1920, Height = 1080, FrameRate = 60 }.FrameRateLabel, "60 fps", "signal banner integer fps label");
Equal(SignalInfo.FormatBitrate(150_000_000), "150 Mbps", "bitrate Mbps");
Equal(SignalInfo.FormatBitrate(750_000), "750 Kbps", "bitrate Kbps");
Equal(SignalInfo.FormatBitrate(4_000), "4 Kbps", "bitrate integer Kbps");
Equal(SignalInfo.FormatBitrate(null), "—", "missing bitrate placeholder");
Equal(SignalInfo.FormatBitrate(0), "—", "zero bitrate placeholder");
Equal(new SignalInfo().ResolutionLabel, "—", "missing resolution placeholder");

// ---- Native resolution reading labels & settings ----
{
    var estimated = new NativeResolutionReading { HasEstimate = true, EstimatedWidth = 1920, EstimatedHeight = 1080, Confidence = 0.72, Samples = 3 };
    Equal(estimated.EstimateLabel, "≈ 1920×1080", "native resolution estimate label");
    Equal(estimated.ConfidenceLabel, "高", "native resolution high confidence label");
    var output = new NativeResolutionReading { HasEstimate = true, IsOutputResolution = true, EstimatedWidth = 3840, EstimatedHeight = 2160, Confidence = 0.5, Samples = 4 };
    Equal(output.EstimateLabel, "3840×2160", "native resolution output-resolution label");
    Equal(output.ConfidenceLabel, "中", "native resolution medium confidence label");
    var pending = new NativeResolutionReading { IsInsufficientDetail = true };
    Equal(pending.EstimateLabel, "细节不足", "native resolution insufficient-detail label");
    Check(AppSettings.CreateDefault().FrameRate.NativeResolutionEnabled, "native resolution analysis enabled by default");
    var cloned = AppSettings.CreateDefault();
    cloned.FrameRate.NativeResolutionEnabled = false;
    Check(!cloned.Clone().FrameRate.NativeResolutionEnabled, "native resolution setting cloned");
}

var tempDir = Path.Combine(Path.GetTempPath(), "Usb3VideoCoreTests-" + Guid.NewGuid().ToString("N"));
try
{
    var store = new SettingsStore(Path.Combine(tempDir, "settings.json"));
    var missing = store.Load();
    Check(!missing.WasRecovered && missing.Settings.Video.ModeKey == "", "missing config uses defaults");
    var s = AppSettings.CreateDefault();
    s.Video.ModeKey = "3840x2160@60:Mjpeg";
    s.Video.Decoder = DecoderPreference.SoftwareOnly;
    s.Video.ColorSpace = ColorSpacePreference.Bt601;
    s.Video.Buffering = BufferProfile.Smooth;
    s.Audio.Enabled = false;
    s.Audio.InputDeviceId = "{0.0.1.00000000}.{test-input-endpoint}";
    s.Audio.Volume = 0.42;
    s.Window.Topmost = true;
    s.Window.Left = 100; s.Window.Top = 80; s.Window.Width = 960; s.Window.Height = 540;
    store.Save(s);
    var json = File.ReadAllText(store.FilePath);
    Check(json.Contains("\"modeKey\": \"3840x2160@60:Mjpeg\""), "settings JSON uses camelCase + readable enum");
    var loaded = store.Load();
    Check(!loaded.WasRecovered, "saved config loads");
    Equal(loaded.Settings.Video.ModeKey, s.Video.ModeKey, "roundtrip mode key");
    Equal(loaded.Settings.Video.Decoder, DecoderPreference.SoftwareOnly, "roundtrip decoder");
    Equal(loaded.Settings.Audio.Volume, 0.42, "roundtrip volume");
    Equal(loaded.Settings.Audio.InputDeviceId, "{0.0.1.00000000}.{test-input-endpoint}", "roundtrip audio input device id");
    Equal(loaded.Settings.Window.Width, 960d, "roundtrip bounds");
    File.WriteAllText(store.FilePath, "{ this is not valid json");
    var corrupt = store.Load();
    Check(corrupt.WasRecovered && corrupt.Message is not null, "corrupt config is recovered");
    Check(Directory.GetFiles(tempDir, "settings.json.corrupt-*").Length == 1, "corrupt config backed up");
    Equal(corrupt.Settings.Video.ModeKey, "", "recovery returns defaults");
}
finally
{
    try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
}

Console.WriteLine($"CoreTests: {passed} passed, {failures.Count} failed");
if (failures.Count > 0)
{
    foreach (var f in failures) Console.WriteLine("  - " + f);
    return 1;
}
return 0;
