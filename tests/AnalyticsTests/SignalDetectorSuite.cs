using Usb3Video.Core.Analytics;

namespace Usb3Video.AnalyticsTests;

internal static class SignalDetectorSuite
{
    private const int W = TestFrames.Width;
    private const int H = TestFrames.Height;
    private const double Dt = 1.0 / 60.0;
    private const string AbsentBlankReason = "持续无信号画面（全黑）";

    public static void Run(TestHarness t)
    {
        TestInitialAndActivity(t);
        TestShortBlackAndRecovery(t);
        TestStrictTrueBlackOnly(t);
        TestDarkLoadingScenesAndOsd(t);
        TestFrameStall(t);
        TestTimestampMonotonicity(t);
        TestResetAndInvalidInput(t);
        TestOptionsAndOnSampledFrame(t);
    }

    private static bool DoesNotThrow(Action action, out string? error)
    {
        try
        {
            action();
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    private static double BlackFraction(byte[] bgra, int width, int height, double maxLuma = 16.0)
    {
        int black = 0;
        int pixels = width * height;
        for (int p = 0, i = 0; p < pixels; p++, i += 4)
        {
            int y = (29 * bgra[i + 2] + 150 * bgra[i + 1] + 77 * bgra[i] + 128) >> 8;
            if (y <= maxLuma) black++;
        }
        return black / (double)pixels;
    }

    /// <summary>
    /// Synthetic dark game loading picture: very dark blue space with compression-like noise, a large dim planet
    /// (varied terrain/clouds), stars and bright HUD strips; matches the distribution that used to be misclassified
    /// as blank by the old dominant-colour / flat-background heuristics.
    /// </summary>
    private static byte[] DarkLoadingScene(int width, int height)
    {
        var buffer = TestFrames.Solid(2, 3, 7, width, height);
        var rng = new Random(20261217);
        for (int i = 0; i < buffer.Length; i += 4)
        {
            int n = rng.Next(-2, 3);
            buffer[i] = (byte)Math.Clamp(buffer[i] + n, 0, 255);
            buffer[i + 1] = (byte)Math.Clamp(buffer[i + 1] + n, 0, 255);
            buffer[i + 2] = (byte)Math.Clamp(buffer[i + 2] + n, 0, 255);
        }

        // Dim Earth-like disc (varied brown/blue/cloud pixels), centre around 50% / 56%.
        double cx = width * 0.50, cy = height * 0.56, rx = width * 0.235, ry = height * 0.385;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                double dx = (x - cx) / rx, dy = (y - cy) / ry;
                double d = dx * dx + dy * dy;
                if (d > 1.0) continue;
                int i = (y * width + x) * 4;
                int terrain = 14 + (int)(26 * (0.5 + 0.5 * Math.Sin(x * 0.07 + y * 0.05)));
                int cloud = (int)(22 * Math.Max(0.0, Math.Sin(x * 0.031 - y * 0.027 + 1.3)));
                int rim = d > 0.92 ? 18 : 0;
                int r = Math.Clamp(14 + terrain / 2 + cloud + rim, 0, 255);
                int g = Math.Clamp(12 + terrain / 2 + cloud + rim, 0, 255);
                int b = Math.Clamp(10 + terrain / 3 + cloud / 2 + rim, 0, 255);
                buffer[i] = (byte)b; buffer[i + 1] = (byte)g; buffer[i + 2] = (byte)r; buffer[i + 3] = 255;
            }
        }

        // Scattered stars and HUD bars.
        for (int k = 0; k < 90; k++)
        {
            int sx = rng.Next(0, width), sy = rng.Next(0, height);
            int i = (sy * width + sx) * 4;
            byte v = (byte)rng.Next(90, 220);
            buffer[i] = v; buffer[i + 1] = v; buffer[i + 2] = v; buffer[i + 3] = 255;
        }
        // Top-left FPS pill and bottom progress bar/text (bright pixels).
        FillRect(buffer, width, height, 14, 10, Math.Max(22, width / 15), 14, 190, 190, 190);
        FillRect(buffer, width, height, 24, height - 30, width - 48, 2, 210, 210, 210);
        FillRect(buffer, width, height, 28, height - 18, 44, 9, 235, 235, 235);
        return buffer;
    }

    private static void FillRect(byte[] bgra, int width, int height, int x0, int y0, int w, int h, byte r, byte g, byte b)
    {
        for (int y = Math.Max(0, y0); y < Math.Min(height, y0 + h); y++)
        {
            for (int x = Math.Max(0, x0); x < Math.Min(width, x0 + w); x++)
            {
                int i = (y * width + x) * 4;
                bgra[i] = b; bgra[i + 1] = g; bgra[i + 2] = r; bgra[i + 3] = 255;
            }
        }
    }

    private static void TestInitialAndActivity(TestHarness t)
    {
        t.Section("SignalDetector — initial state and active picture");
        var d = new SignalDetector();
        var s = d.Status;
        t.Equal(s.Presence, SignalPresence.Initializing, "signal: initial Presence=Initializing");
        t.Equal(s.Reason, "等待视频帧", "signal: initial Reason=等待视频帧");
        t.Equal(s.SamplesSeen, 0L, "signal: initial SamplesSeen=0");
        t.Check(!s.IsBlankFrame, "signal: initial IsBlankFrame=false");
        t.Equal(s.BlackPixelFraction, 0.0, "signal: initial BlackPixelFraction=0");

        var active = TestFrames.RandomContent(101);
        s = d.ProcessFrame(active, W, H, 0.0);
        t.Equal(s.Presence, SignalPresence.Present, "signal: obvious active frame → Present immediately");
        t.Equal(s.Reason, "检测到活动画面", "signal: active reason");
        t.Check(!s.IsBlankFrame, "signal: active frame IsBlankFrame=false");
        t.Equal(s.SamplesSeen, 1L, "signal: SamplesSeen=1");
        t.Equal(s.SecondsSinceLastFrame, 0.0, "signal: SecondsSinceLastFrame=0 on frame");
        var stats = TestFrames.LumaStats(active);
        t.Near(s.MeanLuma, stats.Mean, 0.05, "signal: MeanLuma matches integer-luma computation");
        t.Near(s.LumaStdDev, stats.Std, 0.05, "signal: LumaStdDev matches integer-luma computation");
        t.Check(s.BlackPixelFraction < 0.25, "signal: active random picture far below true-black coverage");

        s = d.ProcessFrame(TestFrames.RandomContent(102), W, H, Dt);
        t.Equal(s.Presence, SignalPresence.Present, "signal: continued active frames stay Present");
        t.Equal(s.SamplesSeen, 2L, "signal: SamplesSeen increments");

        var snapshot = s;
        s = d.ProcessFrame(TestFrames.RandomContent(103), W, H, 2 * Dt);
        t.Equal(snapshot.SamplesSeen, 2L, "signal: old status snapshot is immutable after later calls");
        t.Equal(snapshot.Presence, SignalPresence.Present, "signal: old snapshot keeps its presence");

        IVideoFrameObserver observer = d;
        observer.OnSampledFrame(active, W, H, 3 * Dt);
        t.Equal(d.Status.Presence, SignalPresence.Present, "signal: OnSampledFrame forwards to ProcessFrame");
        t.Equal(d.Status.SamplesSeen, 4L, "signal: OnSampledFrame counted a sample");
    }

    private static void TestShortBlackAndRecovery(TestHarness t)
    {
        t.Section("SignalDetector — short blackout keeps Present; sustained true black → Absent; immediate recovery");
        var d = new SignalDetector();
        var active = TestFrames.RandomContent(500);
        var black = TestFrames.Solid(0, 0, 0);

        SignalStatus s = d.Status;
        for (int i = 0; i <= 60; i++) s = d.ProcessFrame(active, W, H, i * Dt);
        t.Equal(s.Presence, SignalPresence.Present, "short black: active input establishes Present");

        // 0.5 s of pure black (30 frames at 60 Hz).
        for (int k = 1; k <= 30; k++) s = d.ProcessFrame(black, W, H, 60 * Dt + k * Dt);
        t.Equal(s.Presence, SignalPresence.Present, "short black: 0.5 s black keeps Present");
        t.Check(s.IsBlankFrame, "short black: black frame itself flagged IsBlankFrame");
        t.Near(s.BlankForSeconds, 0.5, 0.02, "short black: BlankForSeconds≈0.5");
        t.Check(s.Reason.Contains("观察中"), "short black: reason mentions observation, not absent");
        t.Near(s.MeanLuma, 0.0, 1e-6, "short black: MeanLuma=0 for pure black");
        t.Near(s.LumaStdDev, 0.0, 1e-6, "short black: LumaStdDev=0 for pure black");
        t.Near(s.BlackPixelFraction, 1.0, 1e-9, "short black: all pixels black");

        // An active frame restores/confirms Present and clears the black timer.
        s = d.ProcessFrame(active, W, H, 91 * Dt);
        t.Equal(s.Presence, SignalPresence.Present, "short black: active frame after black stays Present");
        t.Check(!s.IsBlankFrame, "short black: active frame clears IsBlankFrame");
        t.Equal(s.BlankForSeconds, 0.0, "short black: active frame resets BlankForSeconds");
        t.Equal(s.Reason, "检测到活动画面", "short black: active reason restored");

        // One active-looking blue frame after Present is NOT black and does not start a blackout observation.
        s = d.ProcessFrame(TestFrames.Solid(0, 0, 180), W, H, 92 * Dt);
        t.Equal(s.Presence, SignalPresence.Present, "blue onset: single blue frame keeps Present");
        t.Check(!s.IsBlankFrame, "blue onset: blue frame is NOT a black frame");

        // Sustained pure black for 2 s → Absent.
        s = d.ProcessFrame(black, W, H, 93 * Dt);
        double blackStart = 93 * Dt;
        for (int k = 1; k <= 130; k++) s = d.ProcessFrame(black, W, H, blackStart + k * Dt);
        t.Equal(s.Presence, SignalPresence.Absent, "sustained black: ≥2 s true black → Absent");
        t.Equal(s.Reason, AbsentBlankReason, "sustained black: exact absence reason");
        t.Check(s.IsBlankFrame, "sustained black: IsBlankFrame=true");
        t.Check(s.BlankForSeconds >= 2.0, "sustained black: BlankForSeconds≥2.0");
        t.Near(s.BlackPixelFraction, 1.0, 1e-9, "sustained black: BlackPixelFraction=1.0");

        // Single active frame after Absent restores Present immediately.
        double recoveryTime = blackStart + 131 * Dt;
        s = d.ProcessFrame(TestFrames.RandomContent(501), W, H, recoveryTime);
        t.Equal(s.Presence, SignalPresence.Present, "recovery: one active frame after Absent → Present immediately");
        t.Equal(s.Reason, "检测到活动画面", "recovery: active reason");
        t.Check(!s.IsBlankFrame, "recovery: active frame not black");
        t.Equal(s.BlankForSeconds, 0.0, "recovery: BlankForSeconds reset to 0");

        s = d.ProcessFrame(black, W, H, recoveryTime + Dt);
        t.Equal(s.Presence, SignalPresence.Present, "recovery: single black frame after recovery keeps Present");
        t.Check(s.IsBlankFrame, "recovery: that black frame is still flagged black");
        s = d.ProcessFrame(TestFrames.RandomContent(502), W, H, recoveryTime + 2 * Dt);
        t.Equal(s.Presence, SignalPresence.Present, "recovery: next active frame keeps Present");
        t.Equal(s.BlankForSeconds, 0.0, "recovery: black timer cleared again");
    }

    private static void TestStrictTrueBlackOnly(TestHarness t)
    {
        t.Section("SignalDetector — strict true-black only: black / dark-noise flag, colours & mid-dark frames stay Present");

        // Truly black and near-black uniform screens become Absent after 2 s.
        foreach ((string name, byte[] frame) in new (string, byte[])[]
                 {
                     ("pure black", TestFrames.Solid(0, 0, 0)),
                     ("dark no-signal grey 7", TestFrames.Solid(7, 7, 7)),
                     ("near-black RGB(4,3,2)", TestFrames.Solid(4, 3, 2)),
                 })
        {
            var fd = new SignalDetector();
            SignalStatus fs = fd.Status;
            for (int i = 0; i <= 120; i++) fs = fd.ProcessFrame(frame, W, H, i * Dt);
            t.Equal(fs.Presence, SignalPresence.Absent, $"true-black {name}: sustained 2 s → Absent");
            t.Equal(fs.Reason, AbsentBlankReason, $"true-black {name}: absence reason");
            t.Check(fs.IsBlankFrame, $"true-black {name}: flagged black");
            t.Check(fs.BlackPixelFraction >= 0.999, $"true-black {name}: black pixel fraction ≥ 0.999");
        }

        // Near-black with tiny ±1/±2 noise: still true black.
        {
            var d = new SignalDetector();
            SignalStatus s = d.Status;
            for (int i = 0; i <= 120; i++) s = d.ProcessFrame(TestFrames.WithNoise(TestFrames.Solid(0, 0, 0), 40000 + i, 2), W, H, i * Dt);
            t.Info($"  near-black ±2 noise: presence={s.Presence}, mean={s.MeanLuma:0.###}, blackFraction={s.BlackPixelFraction:0.####}");
            t.Equal(s.Presence, SignalPresence.Absent, "near-black±2: becomes Absent after 2 s");
            t.Check(s.IsBlankFrame, "near-black±2: flagged black");
        }

        // Any visible non-black solid colour is NOT no-signal anymore.
        foreach ((string name, byte[] frame) in new (string, byte[])[]
                 {
                     ("blue 180", TestFrames.Solid(0, 0, 180)),
                     ("white", TestFrames.Solid(255, 255, 255)),
                     ("grey 90", TestFrames.Solid(90, 90, 90)),
                     ("dark grey 20", TestFrames.Solid(20, 20, 20)),
                     ("dark grey 16", TestFrames.Solid(16, 16, 16)),
                 })
        {
            var fd = new SignalDetector();
            SignalStatus fs = fd.Status;
            for (int i = 0; i <= 150; i++) fs = fd.ProcessFrame(frame, W, H, i * Dt);
            t.Info($"  solid {name}: presence={fs.Presence}, mean={fs.MeanLuma:0.###}, blackFraction={fs.BlackPixelFraction:0.####}");
            t.Check(!fs.IsBlankFrame, $"non-black {name}: never flagged as black");
            t.Equal(fs.Presence, SignalPresence.Present, $"non-black {name}: stays Present (no standby)");
            t.Equal(fs.BlankForSeconds, 0.0, $"non-black {name}: no blackout timer");
        }

        // Threshold boundary: uniform 16 (luma 16) has 100% pixels <=16 but mean 16 > MaxMeanLuma 12 → active.
        {
            var fd = new SignalDetector();
            SignalStatus fs = fd.ProcessFrame(TestFrames.Solid(16, 16, 16), W, H, 0.0);
            t.Check(!fs.IsBlankFrame, "boundary grey16: mean exceeds 12 → not true black");
            t.Equal(fs.Presence, SignalPresence.Present, "boundary grey16: Present");
        }
    }

    private static void TestDarkLoadingScenesAndOsd(TestHarness t)
    {
        t.Section("SignalDetector — dark game loading screen / blue OSD / black with visible OSD stay Present");

        // User-reported dark Earth loading screen synthetic equivalent at the production 480×270 signal raster.
        const int SW = 480, SH = 270;
        var dark = DarkLoadingScene(SW, SH);
        var stats = TestFrames.LumaStats(dark, SW, SH);
        double blackFraction = BlackFraction(dark, SW, SH);
        t.Info($"  synthetic dark loading 480×270: mean={stats.Mean:0.##}, std={stats.Std:0.##}, blackFraction={blackFraction:0.####}");
        t.Check(stats.Mean > 12.0, "dark loading: mean luma above true-black ceiling");
        t.Check(blackFraction < 0.99, "dark loading: far below 99.9% black coverage");
        t.Check(stats.Std > 5.0, "dark loading: rich picture variance");

        var d = new SignalDetector();
        SignalStatus s = d.Status;
        for (int i = 0; i <= 240; i++) s = d.ProcessFrame(dark, SW, SH, i * Dt);
        t.Check(!s.IsBlankFrame, "dark loading: never flagged black");
        t.Equal(s.Presence, SignalPresence.Present, "dark loading: Present for 4 s (never enters standby)");
        t.Equal(s.BlankForSeconds, 0.0, "dark loading: blank timer stays zero");
        t.Equal(s.SamplesSeen, 241L, "dark loading: samples counted");
        t.Near(s.BlackPixelFraction, blackFraction, 1e-9, "dark loading: BlackPixelFraction exposed");
        t.Near(s.MeanLuma, stats.Mean, 0.05, "dark loading: MeanLuma exposed");
        t.Near(s.LumaStdDev, stats.Std, 0.05, "dark loading: LumaStdDev exposed");

        // Dark scene onset after active content (loading screen appears): still Present, no blackout timer.
        var d2 = new SignalDetector();
        SignalStatus s2 = d2.Status;
        for (int i = 0; i <= 30; i++) s2 = d2.ProcessFrame(TestFrames.RandomContent(600), W, H, i * Dt);
        for (int k = 1; k <= 180; k++) s2 = d2.ProcessFrame(dark, SW, SH, 30 * Dt + k * Dt);
        t.Equal(s2.Presence, SignalPresence.Present, "dark loading after active: remains Present for 3 s");
        t.Check(!s2.IsBlankFrame, "dark loading after active: not black");
        t.Equal(s2.BlankForSeconds, 0.0, "dark loading after active: no blank timer");

        // Blue screen with or without OSD is not true black; also white/grey OSD on blue no longer triggers.
        foreach (int rows in new[] { 12, 15 })
        {
            var osd = TestFrames.BlueOsdScreen(rows);
            var fd = new SignalDetector();
            SignalStatus fs = fd.Status;
            for (int i = 0; i <= 150; i++) fs = fd.ProcessFrame(osd, W, H, i * Dt);
            t.Check(!fs.IsBlankFrame, $"blue OSD rows={rows}: not a true-black frame");
            t.Equal(fs.Presence, SignalPresence.Present, $"blue OSD rows={rows}: stays Present");
        }

        // A pure-black screen with a visible bright HUD/OSD label covering >0.1% is no longer auto-standby.
        var blackOsd = TestFrames.Solid(0, 0, 0);
        FillRect(blackOsd, W, H, 40, 36, 80, 5, 255, 255, 255); // 400 px / 14,400 = 2.78%
        double osdShare = 400.0 / (W * H);
        t.Check(osdShare > 0.001, "black+OSD: bright pixels exceed 0.1% allowance");
        var od = new SignalDetector();
        SignalStatus os = od.ProcessFrame(blackOsd, W, H, 0.0);
        t.Check(!os.IsBlankFrame, "black+OSD: visible label prevents true-black classification");
        t.Equal(os.Presence, SignalPresence.Present, "black+OSD: Present");

        // Near-black with only a tiny sparse set of hot pixels (<=0.05%) still counts as true black.
        var sparse = TestFrames.Solid(0, 0, 0);
        for (int k = 0; k < 5; k++) FillRect(sparse, W, H, 10 + k * 9, 10 + k * 7, 1, 1, 255, 255, 255); // 5/14400=0.035%
        double sparseBlack = BlackFraction(sparse, W, H);
        t.Check(sparseBlack >= 0.999, "sparse hot pixels: still ≥99.9% black", $"fraction={sparseBlack:0.#####}");
        SignalStatus ss = new SignalDetector().ProcessFrame(sparse, W, H, 0.0);
        t.Check(ss.IsBlankFrame, "sparse hot pixels: treated as true black frame");
    }

    private static void TestFrameStall(TestHarness t)
    {
        t.Section("SignalDetector — frame stall / ProcessNoFrame timing");
        var d = new SignalDetector();
        var activeA = TestFrames.RandomContent(701);

        SignalStatus s = d.ProcessNoFrame(10.0);
        t.Equal(s.Presence, SignalPresence.Initializing, "stall: first observation defines clock origin (Initializing)");
        t.Near(s.SecondsSinceLastFrame, 0.0, 1e-9, "stall: SecondsSinceLastFrame=0 at origin");

        s = d.ProcessNoFrame(11.0);
        t.Equal(s.Presence, SignalPresence.Initializing, "stall: 1.0 s without frames still Initializing");
        s = d.ProcessNoFrame(12.4);
        t.Equal(s.Presence, SignalPresence.Initializing, "stall: 2.4 s without frames still Initializing");

        s = d.ProcessNoFrame(12.5);
        t.Equal(s.Presence, SignalPresence.Absent, "stall: 2.5 s after initialization with no frame → Absent");
        t.Check(s.Reason.Contains("无视频帧"), "stall: reason mentions 无视频帧", s.Reason);
        t.Near(s.SecondsSinceLastFrame, 2.5, 1e-9, "stall: SecondsSinceLastFrame=2.5");
        t.Equal(s.SamplesSeen, 0L, "stall: SamplesSeen still 0");

        s = d.ProcessFrame(activeA, W, H, 12.8);
        t.Equal(s.Presence, SignalPresence.Present, "stall: first active frame → Present");
        t.Near(s.SecondsSinceLastFrame, 0.0, 1e-9, "stall: SecondsSinceLastFrame reset by frame");

        s = d.ProcessFrame(TestFrames.RandomContent(702), W, H, 13.0);
        t.Equal(s.Presence, SignalPresence.Present, "stall: active frames stay Present");
        s = d.ProcessNoFrame(13.5);
        t.Equal(s.Presence, SignalPresence.Present, "stall: 0.5 s gap without a frame keeps Present");
        t.Near(s.SecondsSinceLastFrame, 0.5, 1e-9, "stall: SecondsSinceLastFrame=0.5 after 0.5 s gap");
        s = d.ProcessNoFrame(15.4);
        t.Equal(s.Presence, SignalPresence.Present, "stall: 2.4 s gap still Present");
        t.Near(s.SecondsSinceLastFrame, 2.4, 1e-9, "stall: SecondsSinceLastFrame=2.4");
        s = d.ProcessNoFrame(15.5);
        t.Equal(s.Presence, SignalPresence.Absent, "stall: 2.5 s gap → Absent");
        t.Check(s.Reason.Contains("无视频帧"), "stall: gap reason mentions 无视频帧", s.Reason);

        // After a stall, a pure-black frame alone must not restore Present.
        s = d.ProcessFrame(TestFrames.Solid(0, 0, 0), W, H, 16.1);
        t.Equal(s.Presence, SignalPresence.Absent, "stall: black frame after stall does not restore Present");
        t.Check(s.IsBlankFrame, "stall: black frame after stall is flagged black");
        s = d.ProcessFrame(TestFrames.RandomContent(703), W, H, 16.2);
        t.Equal(s.Presence, SignalPresence.Present, "stall: active frame after stalled black → Present");
    }

    private static void TestTimestampMonotonicity(TestHarness t)
    {
        t.Section("SignalDetector — non-monotonic / NaN / infinite timestamps never throw");
        var d = new SignalDetector();
        var active = TestFrames.RandomContent(801);
        var active2 = TestFrames.RandomContent(802);
        SignalStatus s = d.ProcessFrame(active, W, H, 5.0);
        t.Equal(s.Presence, SignalPresence.Present, "timestamp: active at 5.0 → Present");

        s = d.ProcessNoFrame(4.0);
        t.Near(s.TimestampSeconds, 5.0, 1e-9, "timestamp: backwards NoFrame clamped to last timestamp");
        t.Equal(s.Presence, SignalPresence.Present, "timestamp: backwards NoFrame does not stall");
        s = d.ProcessFrame(active2, W, H, 4.5);
        t.Near(s.TimestampSeconds, 5.0, 1e-9, "timestamp: backwards frame clamped to last timestamp");
        t.Equal(s.Presence, SignalPresence.Present, "timestamp: backwards frame still accepted as a frame");

        s = d.ProcessFrame(active, W, H, 5.0 + Dt);
        t.Near(s.TimestampSeconds, 5.0 + Dt, 1e-9, "timestamp: forward time accepted after clamp");
        double last = 5.0 + Dt;

        s = d.ProcessNoFrame(double.NaN);
        t.Near(s.TimestampSeconds, last, 1e-9, "timestamp: NaN NoFrame clamped, no exception");
        s = d.ProcessNoFrame(double.PositiveInfinity);
        t.Near(s.TimestampSeconds, last, 1e-9, "timestamp: +Infinity NoFrame clamped, no exception");
        s = d.ProcessFrame(active, W, H, double.NegativeInfinity);
        t.Near(s.TimestampSeconds, last, 1e-9, "timestamp: -Infinity frame clamped, no exception");
        t.Equal(s.Presence, SignalPresence.Present, "timestamp: infinite-timestamp frame still processed");

        s = d.ProcessNoFrame(last + 0.5);
        t.Near(s.SecondsSinceLastFrame, 0.5, 1e-9, "timestamp: SecondsSinceLastFrame=0.5");
        t.Equal(s.Presence, SignalPresence.Present, "timestamp: still Present after 0.5 s gap");

        var nd = new SignalDetector();
        s = nd.ProcessFrame(active, W, H, -2.0);
        t.Equal(s.Presence, SignalPresence.Present, "timestamp: negative first timestamp accepted");
        t.Near(s.TimestampSeconds, -2.0, 1e-9, "timestamp: negative timestamp recorded");
        s = nd.ProcessFrame(active2, W, H, -1.5);
        t.Near(s.TimestampSeconds, -1.5, 1e-9, "timestamp: negative monotonic advance accepted");
        s = nd.ProcessNoFrame(-1.4);
        t.Near(s.SecondsSinceLastFrame, 0.1, 1e-9, "timestamp: negative elapsed works");

        var nanD = new SignalDetector();
        s = nanD.ProcessNoFrame(double.NaN);
        t.Near(s.TimestampSeconds, 0.0, 1e-9, "timestamp: NaN first observation becomes t=0");
        s = nanD.ProcessNoFrame(double.PositiveInfinity);
        t.Near(s.TimestampSeconds, 0.0, 1e-9, "timestamp: infinity first observation clamped to t=0");
        t.Equal(s.Presence, SignalPresence.Initializing, "timestamp: NaN/infinity do not affect presence");
        t.Near(s.SecondsSinceLastFrame, 0.0, 1e-9, "timestamp: NaN/infinity do not advance elapsed");
    }

    private static void TestResetAndInvalidInput(TestHarness t)
    {
        t.Section("SignalDetector — Reset, invalid input safety");
        var d = new SignalDetector();
        var active = TestFrames.RandomContent(901);
        SignalStatus s = d.Status;
        for (int i = 0; i <= 10; i++) s = d.ProcessFrame(active, W, H, i * Dt);
        t.Equal(s.Presence, SignalPresence.Present, "reset: setup Present");
        t.Equal(s.SamplesSeen, 11L, "reset: setup SamplesSeen=11");

        d.Reset();
        var reset = d.Status;
        t.Equal(reset.Presence, SignalPresence.Initializing, "Reset: Presence=Initializing");
        t.Equal(reset.Reason, "等待视频帧", "Reset: Reason=等待视频帧");
        t.Equal(reset.SamplesSeen, 0L, "Reset: SamplesSeen=0");
        t.Equal(reset.BlackPixelFraction, 0.0, "Reset: BlackPixelFraction=0");

        s = d.ProcessFrame(active, W, H, 0.0);
        t.Equal(s.Presence, SignalPresence.Present, "Reset: usable again, timestamp origin reset");
        t.Equal(s.SamplesSeen, 1L, "Reset: SamplesSeen restarts at 1");

        long samplesBefore = s.SamplesSeen;
        double timestampBefore = s.TimestampSeconds;
        SignalStatus r1 = s;
        bool ok;
        string? err;

        ok = DoesNotThrow(() => { r1 = d.ProcessFrame(ReadOnlySpan<byte>.Empty, W, H, timestampBefore + 10.0); }, out err);
        t.Check(ok, "invalid: empty span valid dims does not throw", err);
        t.Equal(r1.SamplesSeen, samplesBefore, "invalid: empty span leaves SamplesSeen unchanged");

        ok = DoesNotThrow(() => { r1 = d.ProcessFrame(new byte[W * H * 4 - 1], W, H, timestampBefore + 20.0); }, out err);
        t.Check(ok, "invalid: span one byte short does not throw", err);
        t.Equal(r1.SamplesSeen, samplesBefore, "invalid: short span leaves SamplesSeen unchanged");

        ok = DoesNotThrow(() => { r1 = d.ProcessFrame(ReadOnlySpan<byte>.Empty, 0, 0, timestampBefore + 30.0); }, out err);
        t.Check(ok, "invalid: 0×0 does not throw", err);
        ok = DoesNotThrow(() => { r1 = d.ProcessFrame(new byte[64], -4, 10, timestampBefore + 30.0); }, out err);
        t.Check(ok, "invalid: negative width does not throw", err);
        ok = DoesNotThrow(() => { r1 = d.ProcessFrame(new byte[64], 10, -4, timestampBefore + 30.0); }, out err);
        t.Check(ok, "invalid: negative height does not throw", err);
        ok = DoesNotThrow(() => { r1 = d.ProcessFrame(ReadOnlySpan<byte>.Empty, int.MaxValue, int.MaxValue, timestampBefore + 30.0); }, out err);
        t.Check(ok, "invalid: huge dimensions do not overflow/throw", err);
        t.Equal(d.Status.SamplesSeen, samplesBefore, "invalid: state not mutated by invalid calls");

        // A properly sized tiny frame at a forward timestamp is accepted; RGB(10,20,30) has luma 22 → not black.
        double tNext = timestampBefore + 1.0;
        var tiny = d.ProcessFrame(TestFrames.Solid(10, 20, 30, 2, 2), 2, 2, tNext);
        t.Equal(tiny.SamplesSeen, samplesBefore + 1, "valid: 2×2 tiny frame accepted");
        t.Near(tiny.TimestampSeconds, tNext, 1e-9, "valid: timestamp advances after invalid calls");
        t.Equal(tiny.Presence, SignalPresence.Present, "valid: tiny non-black frame keeps Present");

        ok = DoesNotThrow(() => { d.ProcessNoFrame(double.NaN); d.ProcessNoFrame(double.PositiveInfinity); }, out err);
        t.Check(ok, "invalid: NaN/infinite ProcessNoFrame does not throw", err);

        var fresh = new SignalDetector();
        ok = DoesNotThrow(() => { fresh.ProcessNoFrame(double.NaN); fresh.ProcessFrame(ReadOnlySpan<byte>.Empty, 0, 0, double.NaN); }, out err);
        t.Check(ok, "invalid: fresh NaN calls do not throw", err);
    }

    private static void TestOptionsAndOnSampledFrame(TestHarness t)
    {
        t.Section("SignalDetector — custom black thresholds, options and OnSampledFrame");

        // Custom short thresholds: black threshold 0.5 s, stall timeout 0.8 s.
        var d = new SignalDetector(new SignalDetectorOptions { BlankThresholdSeconds = 0.5, FrameStallTimeoutSeconds = 0.8 });
        SignalStatus s = d.Status;
        var black = TestFrames.Solid(0, 0, 0);
        for (int i = 0; i <= 30; i++) s = d.ProcessFrame(black, W, H, i * Dt);
        t.Equal(s.Presence, SignalPresence.Absent, "options: custom 0.5 s black threshold → Absent at 0.5 s");
        t.Equal(s.Reason, AbsentBlankReason, "options: custom black absence reason");
        t.Near(s.BlankForSeconds, 0.5, 0.02, "options: BlankForSeconds≈0.5");

        s = d.ProcessFrame(TestFrames.RandomContent(1001), W, H, 31 * Dt);
        t.Equal(s.Presence, SignalPresence.Present, "options: active frame restores Present");
        double lastFrameTime = 31 * Dt;
        s = d.ProcessNoFrame(lastFrameTime + 0.79);
        t.Equal(s.Presence, SignalPresence.Present, "options: gap 0.79 s < custom 0.8 s timeout keeps Present");
        s = d.ProcessNoFrame(lastFrameTime + 0.81);
        t.Equal(s.Presence, SignalPresence.Absent, "options: gap 0.81 s ≥ custom 0.8 s timeout → Absent");
        t.Check(s.Reason.Contains("无视频帧"), "options: stall reason when timeout is custom", s.Reason);

        // 1.11% bright pixels on black: default 99.9% coverage rejects as non-black; a looser 98% requirement accepts.
        var oneRowWhite = TestFrames.Solid(0, 0, 0);
        TestFrames.DrawBox(oneRowWhite, W, 0, 0, W, 1, 255, 255, 255);
        double frac = BlackFraction(oneRowWhite, W, H);
        var stats = TestFrames.LumaStats(oneRowWhite);
        t.Check(frac > 0.988 && frac < 0.9895, "options: 1-row white over black gives ~98.89% black pixels", $"frac={frac:0.####}");
        t.Check(stats.Mean <= 12.0, "options: 1-row white over black mean stays below 12", $"mean={stats.Mean:0.###}");
        var defaultDetector = new SignalDetector();
        t.Check(!defaultDetector.ProcessFrame(oneRowWhite, W, H, 0.0).IsBlankFrame,
            "options: 1% bright content rejects true-black at default 99.9% coverage");
        var looserCoverage = new SignalDetector(new SignalDetectorOptions { RequiredBlackPixelFraction = 0.98 });
        t.Check(looserCoverage.ProcessFrame(oneRowWhite, W, H, 0.0).IsBlankFrame,
            "options: same frame is black when RequiredBlackPixelFraction=0.98");

        // Mean luma ceiling: uniform luma 16 is 100% below BlackPixelMaxLuma but mean 16 > default MaxMeanLuma 12.
        var grey16 = TestFrames.Solid(16, 16, 16);
        var meanDefault = new SignalDetector();
        t.Check(!meanDefault.ProcessFrame(grey16, W, H, 0.0).IsBlankFrame,
            "options: uniform luma16 is not black at default MaxMeanLuma=12");
        var meanLoose = new SignalDetector(new SignalDetectorOptions { MaxMeanLuma = 20.0 });
        t.Check(meanLoose.ProcessFrame(grey16, W, H, 0.0).IsBlankFrame,
            "options: uniform luma16 becomes black when MaxMeanLuma=20");

        // Black luma ceiling: uniform luma 20 is not black at default ceiling 16, but black at ceiling 24 (mean 20 <= 24).
        var grey20 = TestFrames.Solid(20, 20, 20);
        t.Check(!new SignalDetector().ProcessFrame(grey20, W, H, 0.0).IsBlankFrame,
            "options: uniform luma20 not black at default BlackPixelMaxLuma=16");
        var ceilingLoose = new SignalDetector(new SignalDetectorOptions { BlackPixelMaxLuma = 24.0, MaxMeanLuma = 24.0 });
        t.Check(ceilingLoose.ProcessFrame(grey20, W, H, 0.0).IsBlankFrame,
            "options: uniform luma20 becomes black with BlackPixelMaxLuma=24 / MaxMeanLuma=24");

        // OnSampledFrame forwarding on a fresh detector.
        IVideoFrameObserver observer = new SignalDetector();
        observer.OnSampledFrame(TestFrames.RandomContent(1002), W, H, 0.0);
        t.Equal(((SignalDetector)observer).Status.Presence, SignalPresence.Present,
            "options: SignalDetector.OnSampledFrame forwards to ProcessFrame");
        t.Equal(((SignalDetector)observer).Status.SamplesSeen, 1L, "options: OnSampledFrame sample counted");

        var nullOptions = new SignalDetector(null);
        t.Equal(nullOptions.Status.Presence, SignalPresence.Initializing, "options: null options accepted");
    }
}
