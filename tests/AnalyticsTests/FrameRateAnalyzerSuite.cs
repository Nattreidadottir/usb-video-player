using Usb3Video.Core.Analytics;
using Usb3Video.Core.Models;

namespace Usb3Video.AnalyticsTests;

internal static class FrameRateAnalyzerSuite
{
    private const int W = TestFrames.Width;
    private const int H = TestFrames.Height;
    private const double Dt = 1.0 / 60.0;
    private const double FrameMs = 1000.0 / 60.0;

    public static void Run(TestHarness t)
    {
        TestSixty(t);
        TestThirty(t);
        TestFortyFive(t);
        TestTwentyFour(t);
        TestVariableRate(t);
        TestStaticScene(t);
        TestBlackUniformAndNoise(t);
        TestSensitivity(t);
        TestTearing(t);
        TestInputRobustnessResetReconfigure(t);
        TestScaledSampleRaster(t);
    }

    private static void CheckAllNear(TestHarness t, IReadOnlyList<double> values, double expected, double tolerance, string name)
    {
        double worst = 0;
        bool ok = values.Count > 0;
        foreach (double v in values)
        {
            double d = Math.Abs(v - expected);
            if (d > worst) worst = d;
            if (d > tolerance) ok = false;
        }

        t.Check(ok, name, ok ? null : $"count={values.Count}, worst deviation={worst:0.####}");
    }

    private static void TestSixty(TestHarness t)
    {
        t.Section("FrameRateAnalyzer — 60 fps every capture sample @ 60 Hz");
        var a = new FrameRateAnalyzer();
        var r = a.Current;
        t.Equal(r.StateLabel, FrameRateAnalyzer.SamplingLabel, "60: initial StateLabel=采样中");
        t.Check(!r.HasEnoughData, "60: initial HasEnoughData=false");
        t.Equal(r.MeasuredFps, 0.0, "60: initial MeasuredFps=0");
        t.Equal(r.RecentFrameIntervalsMs.Count, 0, "60: initial Recent empty");
        t.Near(r.WindowSeconds, 3.0, 1e-9, "60: default WindowSeconds=3.0");

        for (int i = 0; i <= 240; i++)
        {
            r = a.ProcessFrame(TestFrames.RandomContent(100 + i), W, H, i * Dt);

            if (i == 0)
            {
                t.Check(!r.HasEnoughData && r.StateLabel == FrameRateAnalyzer.SamplingLabel, "60: first frame remains 采样中");
                t.Equal(r.MeasuredFps, 0.0, "60: first frame MeasuredFps=0");
                t.Equal(r.UniqueFrames, 0, "60: baseline frame not counted in window");
            }
            else if (i == 30)
            {
                t.Check(!r.HasEnoughData, "60: 0.5 s warm-up HasEnoughData=false");
                t.Equal(r.StateLabel, FrameRateAnalyzer.SamplingLabel, "60: 0.5 s label=采样中");
            }
            else if (i == 59)
            {
                t.Check(!r.HasEnoughData, "60: 0.983 s still warm-up");
            }
            else if (i == 60)
            {
                t.Check(r.HasEnoughData, "60: ~1 s data HasEnoughData=true");
                t.Equal(r.StateLabel, FrameRateAnalyzer.MeasuringLabel, "60: label=实时帧率 at 1 s");
                t.Near(r.MeasuredFps, 60.0, 0.1, "60: 1 s MeasuredFps≈60");
                t.Equal(r.UniqueFrames, 60, "60: 1 s UniqueFrames=60");
                t.Equal(r.TotalFrames, 60, "60: 1 s TotalFrames=60");
                t.Near(r.DuplicateFramePercent, 0.0, 0.1, "60: 1 s duplicate=0%");
                t.Near(r.SourceCaptureFps, 60.0, 0.1, "60: 1 s SourceCaptureFps≈60");
                t.Near(r.AverageFrameTimeMs, FrameMs, 0.05, "60: 1 s AverageFrameTimeMs≈16.667");
                t.Near(r.LastFrameIntervalMs, FrameMs, 0.05, "60: 1 s LastFrameIntervalMs≈16.667");
            }
        }

        t.Info($"  60@60Hz: fps={r.MeasuredFps:0.###}, unique={r.UniqueFrames}/{r.TotalFrames}, dup={r.DuplicateFramePercent:0.##}%, " +
               $"avg={r.AverageFrameTimeMs:0.###}ms, source={r.SourceCaptureFps:0.###}, recent={r.RecentFrameIntervalsMs.Count}");

        t.Check(r.HasEnoughData, "60: 4 s HasEnoughData=true");
        t.Equal(r.StateLabel, FrameRateAnalyzer.MeasuringLabel, "60: StateLabel=实时帧率");
        t.Check(!r.IsStaticScene, "60: not static");
        t.Near(r.MeasuredFps, 60.0, 0.5, "60: MeasuredFps≈60");
        t.Near(r.DuplicateFramePercent, 0.0, 0.5, "60: DuplicateFramePercent≈0");
        t.Near(r.SourceCaptureFps, 60.0, 0.3, "60: SourceCaptureFps≈60");
        t.Near(r.AverageFrameTimeMs, FrameMs, 0.05, "60: AverageFrameTimeMs≈16.667");
        t.Near(r.MedianFrameTimeMs, FrameMs, 0.05, "60: MedianFrameTimeMs≈16.667");
        t.Near(r.P95FrameTimeMs, FrameMs, 0.05, "60: P95FrameTimeMs≈16.667");
        t.Near(r.MinFrameIntervalMs, FrameMs, 0.05, "60: Min≈16.667");
        t.Near(r.MaxFrameIntervalMs, FrameMs, 0.05, "60: Max≈16.667");
        t.Near(r.LastFrameIntervalMs, FrameMs, 0.05, "60: LastFrameIntervalMs≈16.667");
        t.Near(r.LastValidFps, 60.0, 0.5, "60: LastValidFps≈60");
        t.Equal(r.UniqueFrames, 180, "60: steady-state 3 s window UniqueFrames=180");
        t.Equal(r.TotalFrames, 180, "60: steady-state 3 s window TotalFrames=180");
        t.Equal(r.TornFrames, 0, "60: TornFrames=0");
        t.Near(r.TornFramePercent, 0.0, 0.01, "60: TornFramePercent=0");
        t.Equal(r.RecentFrameIntervalsMs.Count, 120, "60: Recent has 120 intervals");
        CheckAllNear(t, r.RecentFrameIntervalsMs, FrameMs, 0.05, "60: all Recent intervals≈16.667 ms");
    }

    private static void TestThirty(TestHarness t)
    {
        t.Section("FrameRateAnalyzer — 30 fps repeated twice @ 60 Hz");
        var a = new FrameRateAnalyzer();
        FrameRateReading r = a.Current;
        for (int i = 0; i <= 240; i++)
        {
            r = a.ProcessFrame(TestFrames.RandomContent(2000 + i / 2), W, H, i * Dt);
            if (i == 60)
            {
                t.Check(r.HasEnoughData, "30: 1 s HasEnoughData=true");
                t.Near(r.MeasuredFps, 30.0, 0.1, "30: 1 s MeasuredFps≈30");
                t.Equal(r.UniqueFrames, 30, "30: 1 s UniqueFrames=30");
                t.Equal(r.TotalFrames, 60, "30: 1 s TotalFrames=60");
                t.Near(r.DuplicateFramePercent, 50.0, 0.1, "30: 1 s duplicate≈50%");
            }
        }

        t.Info($"  30@60Hz: fps={r.MeasuredFps:0.###}, unique={r.UniqueFrames}/{r.TotalFrames}, dup={r.DuplicateFramePercent:0.##}%, " +
               $"avg={r.AverageFrameTimeMs:0.###}ms, median={r.MedianFrameTimeMs:0.###}ms, p95={r.P95FrameTimeMs:0.###}ms, source={r.SourceCaptureFps:0.###}");

        t.Check(r.HasEnoughData, "30: HasEnoughData=true");
        t.Check(!r.IsStaticScene, "30: not static");
        t.Near(r.MeasuredFps, 30.0, 0.3, "30: MeasuredFps≈30");
        t.Near(r.DuplicateFramePercent, 50.0, 0.5, "30: DuplicateFramePercent≈50");
        t.Near(r.AverageFrameTimeMs, 2 * FrameMs, 0.05, "30: AverageFrameTimeMs≈33.333");
        t.Near(r.MedianFrameTimeMs, 2 * FrameMs, 0.05, "30: MedianFrameTimeMs≈33.333");
        t.Near(r.P95FrameTimeMs, 2 * FrameMs, 0.05, "30: P95FrameTimeMs≈33.333");
        t.Near(r.MinFrameIntervalMs, 2 * FrameMs, 0.05, "30: Min≈33.333");
        t.Near(r.MaxFrameIntervalMs, 2 * FrameMs, 0.05, "30: Max≈33.333");
        t.Near(r.LastFrameIntervalMs, 2 * FrameMs, 0.05, "30: LastFrameIntervalMs≈33.333");
        t.Near(r.SourceCaptureFps, 60.0, 0.3, "30: SourceCaptureFps≈60");
        t.Near(r.LastValidFps, 30.0, 0.3, "30: LastValidFps≈30");
        t.Equal(r.UniqueFrames, 90, "30: steady-state UniqueFrames=90");
        t.Equal(r.TotalFrames, 180, "30: steady-state TotalFrames=180");
        t.Equal(r.TornFrames, 0, "30: TornFrames=0");
        CheckAllNear(t, r.RecentFrameIntervalsMs, 2 * FrameMs, 0.05, "30: all Recent intervals≈33.333 ms");
    }

    private static void TestFortyFive(TestHarness t)
    {
        t.Section("FrameRateAnalyzer — 45 fps (3 unique, 1 duplicate per 4 capture frames)");
        var a = new FrameRateAnalyzer();
        int content = 0;
        FrameRateReading r = a.Current;
        for (int i = 0; i <= 240; i++)
        {
            if (i > 0 && i % 4 != 3) content++;
            r = a.ProcessFrame(TestFrames.RandomContent(3000 + content), W, H, i * Dt);
            if (i == 60)
            {
                t.Check(r.HasEnoughData, "45: 1 s HasEnoughData=true");
                t.Near(r.MeasuredFps, 45.0, 0.2, "45: 1 s MeasuredFps≈45");
                t.Near(r.DuplicateFramePercent, 25.0, 0.2, "45: 1 s duplicate≈25%");
                t.Equal(r.UniqueFrames, 45, "45: 1 s UniqueFrames=45");
                t.Equal(r.TotalFrames, 60, "45: 1 s TotalFrames=60");
            }
        }

        t.Info($"  45@60Hz: fps={r.MeasuredFps:0.###}, unique={r.UniqueFrames}/{r.TotalFrames}, dup={r.DuplicateFramePercent:0.##}%, " +
               $"avg={r.AverageFrameTimeMs:0.###}ms, median={r.MedianFrameTimeMs:0.###}ms, p95={r.P95FrameTimeMs:0.###}ms, " +
               $"min={r.MinFrameIntervalMs:0.###}, max={r.MaxFrameIntervalMs:0.###}, source={r.SourceCaptureFps:0.###}");

        t.Check(r.HasEnoughData, "45: HasEnoughData=true");
        t.Check(!r.IsStaticScene, "45: not static");
        t.Near(r.MeasuredFps, 45.0, 0.4, "45: MeasuredFps≈45");
        t.Near(r.DuplicateFramePercent, 25.0, 0.5, "45: DuplicateFramePercent≈25");
        t.Near(r.AverageFrameTimeMs, 1000.0 / 45.0, 0.15, "45: AverageFrameTimeMs≈22.222");
        t.Near(r.MedianFrameTimeMs, FrameMs, 0.05, "45: MedianFrameTimeMs≈16.667");
        t.Near(r.P95FrameTimeMs, 2 * FrameMs, 0.05, "45: P95FrameTimeMs≈33.333");
        t.Near(r.MinFrameIntervalMs, FrameMs, 0.05, "45: Min=16.667");
        t.Near(r.MaxFrameIntervalMs, 2 * FrameMs, 0.05, "45: Max=33.333");
        t.Near(r.LastFrameIntervalMs, 2 * FrameMs, 0.05, "45: LastFrameIntervalMs≈33.333");
        t.Near(r.SourceCaptureFps, 60.0, 0.3, "45: SourceCaptureFps≈60");
        t.Equal(r.UniqueFrames, 135, "45: steady-state UniqueFrames=135");
        t.Equal(r.TotalFrames, 180, "45: steady-state TotalFrames=180");
        t.Near(r.TornFramePercent, 0.0, 0.01, "45: no false tears");
        t.Equal(r.RecentFrameIntervalsMs.Count, 120, "45: Recent has 120 intervals");
    }

    private static void TestTwentyFour(TestHarness t)
    {
        t.Section("FrameRateAnalyzer — 24 fps on 60 Hz (unique slots i%5 ∈ {0,3}; 2 unique per 5 capture frames = 3:2 cadence)");
        var a = new FrameRateAnalyzer();
        int content = 0;
        FrameRateReading r = a.Current;
        for (int i = 0; i <= 360; i++)
        {
            if (i > 0 && (i % 5 == 0 || i % 5 == 3)) content++;
            r = a.ProcessFrame(TestFrames.RandomContent(4000 + content), W, H, i * Dt);
            if (i == 60)
            {
                t.Check(r.HasEnoughData, "24: 1 s HasEnoughData=true");
                t.Near(r.MeasuredFps, 24.0, 0.2, "24: 1 s MeasuredFps≈24");
                t.Equal(r.UniqueFrames, 24, "24: 1 s UniqueFrames=24");
                t.Equal(r.TotalFrames, 60, "24: 1 s TotalFrames=60");
            }
        }

        t.Info($"  24@60Hz: fps={r.MeasuredFps:0.###}, unique={r.UniqueFrames}/{r.TotalFrames}, dup={r.DuplicateFramePercent:0.##}%, " +
               $"avg={r.AverageFrameTimeMs:0.###}ms, median={r.MedianFrameTimeMs:0.###}ms, p95={r.P95FrameTimeMs:0.###}ms, " +
               $"min={r.MinFrameIntervalMs:0.###}, max={r.MaxFrameIntervalMs:0.###}, source={r.SourceCaptureFps:0.###}");

        t.Check(r.HasEnoughData, "24: HasEnoughData=true");
        t.Check(!r.IsStaticScene, "24: not static");
        t.Near(r.MeasuredFps, 24.0, 0.4, "24: MeasuredFps≈24");
        t.Near(r.DuplicateFramePercent, 60.0, 0.5, "24: DuplicateFramePercent≈60");
        t.Near(r.AverageFrameTimeMs, 1000.0 / 24.0, 0.15, "24: AverageFrameTimeMs≈41.667");
        t.Near(r.MedianFrameTimeMs, 1000.0 / 24.0, 0.15, "24: MedianFrameTimeMs≈41.667");
        t.Near(r.P95FrameTimeMs, 3 * FrameMs, 0.05, "24: P95FrameTimeMs≈50");
        t.Near(r.MinFrameIntervalMs, 2 * FrameMs, 0.05, "24: Min=33.333");
        t.Near(r.MaxFrameIntervalMs, 3 * FrameMs, 0.05, "24: Max=50");
        t.Near(r.LastFrameIntervalMs, 2 * FrameMs, 0.05, "24: LastFrameIntervalMs≈33.333");
        t.Near(r.SourceCaptureFps, 60.0, 0.3, "24: SourceCaptureFps≈60");
        t.Equal(r.UniqueFrames, 72, "24: steady-state UniqueFrames=72");
        t.Equal(r.TotalFrames, 180, "24: steady-state TotalFrames=180");
        t.Near(r.TornFramePercent, 0.0, 0.01, "24: no false tears");
    }

    private static void TestVariableRate(TestHarness t)
    {
        t.Section("FrameRateAnalyzer — variable rate: 1.5 s @60 → 1.5 s @30 (3 s window)");
        var a = new FrameRateAnalyzer();
        int content = -1;
        FrameRateReading r = a.Current;
        for (int i = 0; i <= 270; i++)
        {
            bool freshSlot = i < 90 || i % 2 == 0;
            if (freshSlot) content++;
            r = a.ProcessFrame(TestFrames.RandomContent(5000 + content), W, H, i * Dt);

            if (i == 60)
            {
                t.Check(r.HasEnoughData, "variable: 1 s warm-up done at 60 fps");
                t.Near(r.MeasuredFps, 60.0, 0.2, "variable: 1 s ≈60 fps");
            }
            else if (i == 90)
            {
                t.Near(r.MeasuredFps, 60.0, 0.3, "variable: at transition (1.5 s) still ≈60 fps");
                t.Check(r.HasEnoughData, "variable: still has data at transition");
            }
            else if (i == 180)
            {
                t.Check(r.HasEnoughData, "variable: 3.0 s has enough data");
                t.Info($"  variable @3.0s (1.5s@60 + 1.5s@30): fps={r.MeasuredFps:0.###}, avg={r.AverageFrameTimeMs:0.###}ms, " +
                       $"unique={r.UniqueFrames}/{r.TotalFrames}, dup={r.DuplicateFramePercent:0.##}%");
                t.Near(r.MeasuredFps, 45.0, 1.0, "variable: 3 s window MeasuredFps≈45");
                t.InRange(r.MeasuredFps, 44.0, 46.0, "variable: 45 fps within [44,46]");
                t.Near(r.AverageFrameTimeMs, 1000.0 / 45.0, 0.5, "variable: AverageFrameTimeMs≈22.22");
                t.Near(r.DuplicateFramePercent, 25.0, 1.5, "variable: duplicates≈25% at 45 fps");
                t.Equal(r.UniqueFrames, 135, "variable: 3 s window unique=135");
                t.Equal(r.TotalFrames, 180, "variable: 3 s window total=180");
            }
            else if (i == 225)
            {
                t.Info($"  variable @3.75s (window sliding toward 30): fps={r.MeasuredFps:0.###}");
                t.InRange(r.MeasuredFps, 35.0, 40.0, "variable: window slides to ≈37.5 fps at 3.75 s");
            }
            else if (i == 270)
            {
                t.Info($"  variable @4.5s (window fully in 30 fps part): fps={r.MeasuredFps:0.###}, avg={r.AverageFrameTimeMs:0.###}ms, " +
                       $"unique={r.UniqueFrames}/{r.TotalFrames}, dup={r.DuplicateFramePercent:0.##}%");
                t.Near(r.MeasuredFps, 30.0, 0.5, "variable: after window rolls over MeasuredFps≈30");
                t.Near(r.AverageFrameTimeMs, 2 * FrameMs, 0.1, "variable: rolled-over AverageFrameTimeMs≈33.333");
                t.Near(r.DuplicateFramePercent, 50.0, 0.5, "variable: rolled-over duplicates≈50%");
                t.Equal(r.UniqueFrames, 90, "variable: rolled-over UniqueFrames=90");
                t.Equal(r.TotalFrames, 180, "variable: rolled-over TotalFrames=180");
                t.Near(r.SourceCaptureFps, 60.0, 0.3, "variable: SourceCaptureFps stays ≈60");
                t.Check(r.HasEnoughData && !r.IsStaticScene, "variable: still measuring at 4.5 s");
            }
        }
    }

    private static void TestStaticScene(TestHarness t)
    {
        t.Section("FrameRateAnalyzer — static scene freeze / resume");
        var a = new FrameRateAnalyzer();
        var staticFrame = TestFrames.RandomContent(9000);
        FrameRateReading r = a.Current;

        for (int i = 0; i <= 120; i++)
        {
            r = a.ProcessFrame(TestFrames.RandomContent(6000 + i), W, H, i * Dt);
        }

        t.Info($"  pre-static @2.0s: fps={r.MeasuredFps:0.###}, unique={r.UniqueFrames}/{r.TotalFrames}, lastValid={r.LastValidFps:0.###}, recent={r.RecentFrameIntervalsMs.Count}");
        t.Check(r.HasEnoughData && !r.IsStaticScene, "static: measuring before the freeze");
        t.Near(r.MeasuredFps, 60.0, 0.3, "static: pre-static fps≈60");
        t.Near(r.LastValidFps, 60.0, 0.3, "static: pre-static LastValidFps≈60");
        t.Equal(r.RecentFrameIntervalsMs.Count, 120, "static: Recent filled to 120 before freeze");

        FrameRateReading? atOnset = null;
        for (int i = 121; i <= 216; i++)
        {
            r = a.ProcessFrame(staticFrame, W, H, i * Dt);

            if (i == 195)
            {
                // Frame 121 is the first frame of the held picture: it is itself new content relative to
                // frame 120, so the 1.25 s static timer starts at 121/60 s and expires at frame 196.
                t.Check(!r.IsStaticScene, "static: 1.233 s of duplicates is not yet static");
                t.Near(r.MeasuredFps, 60.0, 0.5, "static: pre-freeze fps stays ≈60");
            }
            else if (i == 196)
            {
                atOnset = r;
                t.Check(r.IsStaticScene, "static: 1.25 s after last new frame → IsStaticScene=true");
                t.Equal(r.MeasuredFps, 0.0, "static: MeasuredFps=0");
                t.Equal(r.StateLabel, "画面静止（无法测帧）", "static: exact StateLabel");
                t.Near(r.LastValidFps, 60.0, 0.3, "static: LastValidFps≈60 retained");
                t.Near(r.AverageFrameTimeMs, FrameMs, 0.05, "static: AverageFrameTimeMs retained");
                t.Check(r.RecentFrameIntervalsMs.Count == 120, "static: Recent intervals retained");
                t.Check(r.HasEnoughData, "static: HasEnoughData frozen from prior data");
            }
        }

        t.Info($"  static @3.6s: static={r.IsStaticScene}, fps={r.MeasuredFps}, label={r.StateLabel}, lastValid={r.LastValidFps:0.###}, " +
               $"frozen unique={r.UniqueFrames}/{r.TotalFrames}, avg={r.AverageFrameTimeMs:0.###}, recent={r.RecentFrameIntervalsMs.Count}");

        t.Check(r.IsStaticScene, "static: still static at 3.6 s");
        t.Equal(r.MeasuredFps, 0.0, "static: MeasuredFps stays 0");
        t.Equal(r.StateLabel, "画面静止（无法测帧）", "static: label stays 画面静止（无法测帧）");
        t.Near(r.LastValidFps, 60.0, 0.3, "static: LastValidFps preserved through static wait");
        t.Near(r.AverageFrameTimeMs, FrameMs, 0.05, "static: AverageFrameTimeMs still retained");
        t.Near(r.MedianFrameTimeMs, FrameMs, 0.05, "static: MedianFrameTimeMs still retained");
        t.Near(r.MinFrameIntervalMs, FrameMs, 0.05, "static: MinFrameIntervalMs retained");
        t.Near(r.MaxFrameIntervalMs, FrameMs, 0.05, "static: MaxFrameIntervalMs retained");
        t.Equal(r.RecentFrameIntervalsMs.Count, 120, "static: Recent count retained at 120");
        CheckAllNear(t, r.RecentFrameIntervalsMs, FrameMs, 0.05, "static: Recent values retained (~16.667 ms)");
        t.Near(r.TimestampSeconds, 3.6, 0.01, "static: TimestampSeconds keeps advancing");
        t.Check(atOnset is not null && r.UniqueFrames == atOnset.UniqueFrames && r.TotalFrames == atOnset.TotalFrames,
            "static: window counts frozen at onset");
        t.Check(atOnset is not null && r.TornFrames == atOnset.TornFrames, "static: torn counts frozen");

        // ---- resume: new content every capture frame ----
        for (int i = 217; i <= 306; i++)
        {
            r = a.ProcessFrame(TestFrames.RandomContent(20000 + (i - 217)), W, H, i * Dt);

            if (i == 217)
            {
                t.Check(!r.IsStaticScene, "static: first new-content frame immediately clears IsStaticScene");
                t.Equal(r.StateLabel, FrameRateAnalyzer.SamplingLabel, "static: resume restarts in 采样中");
                t.Check(!r.HasEnoughData, "static: resume warm-up HasEnoughData=false");
                t.Equal(r.MeasuredFps, 0.0, "static: resume baseline has no interval yet");
                t.Near(r.LastValidFps, 60.0, 0.3, "static: LastValidFps retained across resume");
                t.Equal(r.RecentFrameIntervalsMs.Count, 120, "static: Recent sparkline retained across resume");
                t.Equal(r.UniqueFrames, 0, "static: resume window starts empty");
                t.Equal(r.TotalFrames, 0, "static: resume window starts empty (total)");
            }
            else if (i == 218)
            {
                t.Check(!r.IsStaticScene, "static: after 2 frames still not static");
                t.Near(r.MeasuredFps, 60.0, 0.5, "static: after 2 frames an interim ≈60 fps estimate exists");
                t.Check(!r.HasEnoughData, "static: after 2 frames not enough data yet");
                t.Near(r.LastFrameIntervalMs, FrameMs, 0.05, "static: first post-static interval≈16.667 (no static gap)");
            }
            else if (i == 277)
            {
                t.Check(r.HasEnoughData, "static: 1 s after resume HasEnoughData=true");
                t.Equal(r.StateLabel, FrameRateAnalyzer.MeasuringLabel, "static: 1 s after resume label=实时帧率");
                t.Near(r.MeasuredFps, 60.0, 0.5, "static: restored fps≈60");
                t.Near(r.LastValidFps, 60.0, 0.5, "static: LastValidFps updated back to 60");
                t.Near(r.AverageFrameTimeMs, FrameMs, 0.05, "static: restored AverageFrameTimeMs≈16.667");
                t.Near(r.DuplicateFramePercent, 0.0, 0.1, "static: restored duplicate=0%");
                t.Equal(r.UniqueFrames, 60, "static: 1 s after resume UniqueFrames=60");
                t.Equal(r.TotalFrames, 60, "static: 1 s after resume TotalFrames=60");
            }
        }

        t.Info($"  after resume @5.1s: static={r.IsStaticScene}, fps={r.MeasuredFps:0.###}, avg={r.AverageFrameTimeMs:0.###}ms, " +
               $"unique={r.UniqueFrames}/{r.TotalFrames}, dup={r.DuplicateFramePercent:0.##}%, lastValid={r.LastValidFps:0.###}, recent={r.RecentFrameIntervalsMs.Count}");
        t.Check(!r.IsStaticScene && r.HasEnoughData, "static: measuring again after resume");
        t.Near(r.MeasuredFps, 60.0, 0.5, "static: final restored fps≈60");
        t.Near(r.AverageFrameTimeMs, FrameMs, 0.05, "static: final AverageFrameTimeMs≈16.667");
        t.Near(r.MaxFrameIntervalMs, FrameMs, 0.05, "static: max interval excludes the 1.6 s static gap");
        CheckAllNear(t, r.RecentFrameIntervalsMs, FrameMs, 0.05, "static: Recent still contains only motion intervals");
    }

    private static void TestBlackUniformAndNoise(TestHarness t)
    {
        t.Section("FrameRateAnalyzer — pure black / flat colour / very low noise must not read as 60 fps");
        var black = TestFrames.Solid(0, 0, 0);
        var a = new FrameRateAnalyzer();
        FrameRateReading r = a.Current;
        double maxFps = 0;
        for (int i = 0; i <= 150; i++)
        {
            r = a.ProcessFrame(black, W, H, i * Dt);
            maxFps = Math.Max(maxFps, r.MeasuredFps);
            if (i == 60)
            {
                t.Check(!r.HasEnoughData, "black: 1 s HasEnoughData=false (no unique events)");
                t.Equal(r.MeasuredFps, 0.0, "black: 1 s MeasuredFps=0");
                t.Equal(r.UniqueFrames, 0, "black: 1 s UniqueFrames=0");
            }
            else if (i == 75)
            {
                t.Check(r.IsStaticScene, "black: static at 1.25 s");
                t.Equal(r.StateLabel, "画面静止（无法测帧）", "black: static label");
                t.Equal(r.MeasuredFps, 0.0, "black: static fps=0");
                t.Equal(r.LastValidFps, 0.0, "black: LastValidFps=0");
                t.Check(!r.HasEnoughData, "black: HasEnoughData=false");
            }
        }

        t.Info($"  pure black @2.5s: static={r.IsStaticScene}, fps={r.MeasuredFps}, maxFpsSeen={maxFps:0.###}, lastValid={r.LastValidFps}");
        t.Check(r.IsStaticScene, "black: remains static after 2.5 s");
        t.Equal(maxFps, 0.0, "black: never produced a non-zero frame-rate reading");
        t.Equal(r.LastValidFps, 0.0, "black: LastValidFps still 0");

        // Other flat colours (blue no-signal screen, white, mid-grey) should also just be static.
        foreach ((string name, byte[] frame) in new (string, byte[])[]
                 {
                     ("blue", TestFrames.Solid(0, 0, 180)),
                     ("white", TestFrames.Solid(255, 255, 255)),
                     ("grey", TestFrames.Solid(90, 90, 90)),
                 })
        {
            var ca = new FrameRateAnalyzer();
            FrameRateReading cr = ca.Current;
            double cMax = 0;
            for (int i = 0; i <= 120; i++)
            {
                cr = ca.ProcessFrame(frame, W, H, i * Dt);
                cMax = Math.Max(cMax, cr.MeasuredFps);
            }

            t.Check(cr.IsStaticScene, $"flat {name}: becomes static");
            t.Equal(cMax, 0.0, $"flat {name}: never reports a frame rate");
            t.Equal(cr.LastValidFps, 0.0, $"flat {name}: LastValidFps=0");
        }

        // Near-black frames with ±1 luma noise: still static, not 60 fps.
        {
            var na = new FrameRateAnalyzer();
            FrameRateReading nr = na.Current;
            double nMax = 0;
            for (int i = 0; i <= 120; i++)
            {
                nr = na.ProcessFrame(TestFrames.WithNoise(black, 30000 + i, 1), W, H, i * Dt);
                nMax = Math.Max(nMax, nr.MeasuredFps);
            }

            t.Check(nr.IsStaticScene, "black±1 noise: static (no false motion)");
            t.Equal(nMax, 0.0, "black±1 noise: never reports fps");
        }

        // Deterministic texture plus ±4 uniform per-pixel noise: Low and Normal must see only duplicates.
        var bg = TestFrames.Texture(7777);
        foreach (FrameRateSensitivity sensitivity in new[] { FrameRateSensitivity.Low, FrameRateSensitivity.Normal })
        {
            var na = new FrameRateAnalyzer(new FrameRateAnalyzerOptions { Sensitivity = sensitivity });
            FrameRateReading nr = na.Current;
            double noiseMaxFps = 0;
            for (int i = 0; i <= 180; i++)
            {
                nr = na.ProcessFrame(TestFrames.WithNoise(bg, 31000 + i, 4), W, H, i * Dt);
                noiseMaxFps = Math.Max(noiseMaxFps, nr.MeasuredFps);
                if (i == 60)
                {
                    t.Check(!nr.HasEnoughData, $"noise ±4 {sensitivity}: 1 s HasEnoughData=false");
                    t.Equal(nr.UniqueFrames, 0, $"noise ±4 {sensitivity}: 1 s UniqueFrames=0");
                }
            }

            t.Info($"  texture + ±4 noise, {sensitivity}: static={nr.IsStaticScene}, maxFpsSeen={noiseMaxFps:0.###}, unique={nr.UniqueFrames}, dup={nr.DuplicateFramePercent:0.##}%");
            t.Check(nr.IsStaticScene, $"noise ±4 {sensitivity}: static scene");
            t.Equal(noiseMaxFps, 0.0, $"noise ±4 {sensitivity}: never reports fps");
            t.Equal(nr.LastValidFps, 0.0, $"noise ±4 {sensitivity}: LastValidFps=0");
        }

        // High sensitivity is still expected to reject very low ±2 noise.
        {
            var ha = new FrameRateAnalyzer(new FrameRateAnalyzerOptions { Sensitivity = FrameRateSensitivity.High });
            FrameRateReading hr = ha.Current;
            double hMax = 0;
            for (int i = 0; i <= 120; i++)
            {
                hr = ha.ProcessFrame(TestFrames.WithNoise(bg, 32000 + i, 2), W, H, i * Dt);
                hMax = Math.Max(hMax, hr.MeasuredFps);
            }

            t.Info($"  texture + ±2 noise, High: static={hr.IsStaticScene}, maxFpsSeen={hMax:0.###}");
            t.Check(hr.IsStaticScene, "noise ±2 High: static scene");
            t.Equal(hMax, 0.0, "noise ±2 High: never reports fps");
        }
    }

    private static void TestSensitivity(TestHarness t)
    {
        t.Section("FrameRateAnalyzer — sensitivity mapping: faint HUD, tiny motion, normal local motion");
        // Faint HUD: +6 luma on two blocks, flickering every capture frame. High sees 60 fps; Normal/Low ignore it.
        foreach (FrameRateSensitivity sensitivity in new[] { FrameRateSensitivity.Low, FrameRateSensitivity.Normal, FrameRateSensitivity.High })
        {
            var a = new FrameRateAnalyzer(new FrameRateAnalyzerOptions { Sensitivity = sensitivity });
            FrameRateReading r = a.Current;
            double maxFps = 0;
            for (int i = 0; i <= 240; i++)
            {
                r = a.ProcessFrame(TestFrames.FaintHud(i), W, H, i * Dt);
                maxFps = Math.Max(maxFps, r.MeasuredFps);
            }

            t.Info($"  FaintHud (+6 luma, 2 blocks) {sensitivity}: measured={r.MeasuredFps:0.###}, static={r.IsStaticScene}, maxSeen={maxFps:0.###}");
            if (sensitivity == FrameRateSensitivity.High)
            {
                t.Check(r.HasEnoughData && !r.IsStaticScene, "FaintHud High: detects the faint HUD as motion");
                t.Near(r.MeasuredFps, 60.0, 0.5, "FaintHud High: fps≈60");
                t.Near(r.DuplicateFramePercent, 0.0, 0.5, "FaintHud High: no duplicates");
            }
            else
            {
                t.Check(r.IsStaticScene, $"FaintHud {sensitivity}: treated as static (too faint)");
                t.Equal(maxFps, 0.0, $"FaintHud {sensitivity}: no false 60 fps");
                t.Equal(r.LastValidFps, 0.0, $"FaintHud {sensitivity}: LastValidFps=0");
            }
        }

        // Tiny 8×8 box moving 1 px per capture frame (block-aligned at y=32): only High is sensitive enough.
        foreach (FrameRateSensitivity sensitivity in new[] { FrameRateSensitivity.Low, FrameRateSensitivity.Normal, FrameRateSensitivity.High })
        {
            var a = new FrameRateAnalyzer(new FrameRateAnalyzerOptions { Sensitivity = sensitivity });
            FrameRateReading r = a.Current;
            double maxFps = 0;
            for (int i = 0; i <= 240; i++)
            {
                var frame = TestFrames.MovingBox(i, boxWidth: 8, boxHeight: 8, speed: 1, fixedY: 32);
                r = a.ProcessFrame(frame, W, H, i * Dt);
                maxFps = Math.Max(maxFps, r.MeasuredFps);
            }

            t.Info($"  TinyBox 8×8, 1 px/frame {sensitivity}: measured={r.MeasuredFps:0.###}, static={r.IsStaticScene}, maxSeen={maxFps:0.###}");
            if (sensitivity == FrameRateSensitivity.High)
            {
                t.Check(r.HasEnoughData && !r.IsStaticScene, "TinyBox High: detects small local motion");
                t.Near(r.MeasuredFps, 60.0, 0.5, "TinyBox High: fps≈60");
                t.Equal(r.TornFrames, 0, "TinyBox High: not torn");
            }
            else
            {
                t.Check(r.IsStaticScene, $"TinyBox {sensitivity}: too small for this sensitivity");
                t.Equal(maxFps, 0.0, $"TinyBox {sensitivity}: no false 60 fps");
            }
        }

        // Normal sensitivity does detect a clearly visible small object moving across a static background.
        {
            var a = new FrameRateAnalyzer();
            FrameRateReading r = a.Current;
            bool anyTear = false;
            for (int i = 0; i <= 180; i++)
            {
                var frame = TestFrames.MovingBox(i, boxWidth: 24, boxHeight: 16, speed: 4);
                r = a.ProcessFrame(frame, W, H, i * Dt);
                if (r.TornFrames > 0) anyTear = true;
            }

            t.Info($"  MovingBox 24×16, 4 px/frame Normal: fps={r.MeasuredFps:0.###}, unique={r.UniqueFrames}/{r.TotalFrames}, static={r.IsStaticScene}, torn={r.TornFramePercent:0.##}%");
            t.Check(r.HasEnoughData && !r.IsStaticScene, "MovingBox Normal: counts local motion as new content");
            t.Near(r.MeasuredFps, 60.0, 0.5, "MovingBox Normal: fps≈60");
            t.Near(r.DuplicateFramePercent, 0.0, 0.5, "MovingBox Normal: no duplicates");
            t.Check(!anyTear, "MovingBox Normal: ordinary local motion is never flagged as tearing");
        }
    }

    private static void TestTearing(TestHarness t)
    {
        t.Section("FrameRateAnalyzer — tearing detection (top old/bottom new, bottom old/top new, no false positives)");
        var a = new FrameRateAnalyzer();
        byte[] previous = TestFrames.RandomContent(7000);
        FrameRateReading r = a.ProcessFrame(previous, W, H, 0.0);
        bool anyTorn = r.TornFrames > 0;

        for (int i = 1; i <= 119; i++)
        {
            var frame = TestFrames.RandomContent(7000 + i);
            r = a.ProcessFrame(frame, W, H, i * Dt);
            if (r.TornFrames != 0) anyTorn = true;
            previous = frame;
        }

        t.Check(!anyTorn, "tear: clean 60 fps random content never flagged");
        t.Near(r.MeasuredFps, 60.0, 0.5, "tear: clean fps≈60");
        t.Equal(r.TornFrames, 0, "tear: TornFrames=0 before injection");
        t.Near(r.TornFramePercent, 0.0, 0.01, "tear: TornFramePercent=0 before injection");

        // Tear frame: top half is the previous frame, bottom half is the new frame (boundary between bands 3 and 4).
        var nextContent = TestFrames.RandomContent(7000 + 120);
        var tornTopOld = TestFrames.Composite(previous, nextContent, 45);
        r = a.ProcessFrame(tornTopOld, W, H, 120 * Dt);
        t.Info($"  torn(top old) @2.0s: torn={r.TornFrames}, tornPct={r.TornFramePercent:0.##}%, fps={r.MeasuredFps:0.###}, unique={r.UniqueFrames}/{r.TotalFrames}");
        t.Equal(r.TornFrames, 1, "tear: top-old/bottom-new frame counted as torn");
        t.Check(r.TornFramePercent > 0.0 && r.TornFramePercent < 2.0, "tear: TornFramePercent >0 (<2% for 1 of ~120)");
        t.Near(r.MeasuredFps, 60.0, 0.5, "tear: torn frame keeps fps≈60 (counted as new content)");
        t.Equal(r.UniqueFrames, 120, "tear: torn frame counted as a unique/new-content frame");
        t.Near(r.LastFrameIntervalMs, FrameMs, 0.1, "tear: torn frame interval still enters frame time");
        t.Equal(r.TotalFrames, 120, "tear: torn frame counted in total frames");
        previous = tornTopOld;

        // Keep clean content going; the tear must remain in the window until it slides out at t=5.0 s.
        bool tornAgedOut = false;
        bool tornStillAt299 = false;
        for (int i = 121; i <= 330; i++)
        {
            var frame = TestFrames.RandomContent(8000 + i);
            r = a.ProcessFrame(frame, W, H, i * Dt);
            previous = frame;
            if (i == 299) tornStillAt299 = r.TornFrames == 1;
            if (i == 300)
            {
                tornAgedOut = r.TornFrames == 0 && r.TornFramePercent == 0.0;
                t.Info($"  @5.0s (3 s after tear): torn={r.TornFrames}, tornPct={r.TornFramePercent:0.##}%, fps={r.MeasuredFps:0.###}");
            }
        }

        t.Check(tornStillAt299, "tear: torn count still in window just before 3 s after tear");
        t.Check(tornAgedOut, "tear: torn count ages out of the 3 s window");
        t.Equal(r.TornFrames, 0, "tear: TornFrames=0 after tear expires");
        t.Near(r.MeasuredFps, 60.0, 0.5, "tear: fps≈60 after tear expires");

        // Mirror case: top half new, bottom half old.
        var next2 = TestFrames.RandomContent(8500);
        var tornBottomOld = TestFrames.Composite(next2, previous, 45);
        r = a.ProcessFrame(tornBottomOld, W, H, 331 * Dt);
        t.Info($"  torn(bottom old) @5.517s: torn={r.TornFrames}, tornPct={r.TornFramePercent:0.##}%, fps={r.MeasuredFps:0.###}");
        t.Equal(r.TornFrames, 1, "tear: bottom-old/top-new frame counted as torn");
        t.Near(r.MeasuredFps, 60.0, 0.5, "tear: mirror torn frame keeps fps≈60");
        t.Equal(r.TornFramePercent > 0.0, true, "tear: mirror torn percent >0");

        // Scene cut from a held frame to a completely different picture is not a tear.
        {
            var sc = new FrameRateAnalyzer();
            var frameA = TestFrames.RandomContent(8100);
            FrameRateReading sr = sc.Current;
            for (int i = 0; i <= 24; i++) sr = sc.ProcessFrame(frameA, W, H, i * Dt);
            sr = sc.ProcessFrame(TestFrames.RandomContent(8200), W, H, 25 * Dt);
            t.Check(!sr.IsStaticScene, "scene cut: is new content (not static)");
            t.Equal(sr.TornFrames, 0, "scene cut: full-frame cut is not flagged torn");
            t.Equal(sr.UniqueFrames, 1, "scene cut: abrupt change counted as a unique frame");
            t.Equal(sr.TotalFrames, 25, "scene cut: window total frames=25");
        }
    }

    private static void TestInputRobustnessResetReconfigure(TestHarness t)
    {
        t.Section("FrameRateAnalyzer — invalid input, timestamp clamping, Reset, Reconfigure, OnSampledFrame");
        var a = new FrameRateAnalyzer();
        var initial = a.Current;
        var empty = Array.Empty<byte>();

        var afterEmpty = a.ProcessFrame(empty, 0, 0, 0.1);
        t.Equal(afterEmpty.TimestampSeconds, initial.TimestampSeconds, "invalid: zero dims ignored, status unchanged");
        t.Equal(afterEmpty.StateLabel, initial.StateLabel, "invalid: label unchanged after zero dims");
        t.Equal(a.ProcessFrame(empty, -5, 90, 0.2).TimestampSeconds, 0.0, "invalid: negative width ignored");
        t.Equal(a.ProcessFrame(new byte[20], W, H, 0.3).TimestampSeconds, 0.0, "invalid: short span ignored");
        t.Equal(a.ProcessFrame(empty, int.MaxValue, int.MaxValue, 0.4).TimestampSeconds, 0.0, "invalid: huge dims do not overflow");
        t.Equal(a.ProcessFrame(new byte[8], 2, 2, 0.5).TimestampSeconds, 0.0, "invalid: span one byte short ignored");
        t.Equal(a.Current.TimestampSeconds, 0.0, "invalid: Current timestamp untouched");

        // Valid tiny frame (2×2) must still be accepted.
        var tiny = a.ProcessFrame(TestFrames.Solid(10, 20, 30, 2, 2), 2, 2, 0.6);
        t.Near(tiny.TimestampSeconds, 0.6, 1e-9, "valid 2×2 frame accepted");
        t.Equal(tiny.StateLabel, FrameRateAnalyzer.SamplingLabel, "valid 2×2 frame returns sampling reading");

        // Fresh analyzer for the rest.
        var b = new FrameRateAnalyzer();
        FrameRateReading r = b.Current;
        for (int i = 0; i <= 60; i++)
            r = b.ProcessFrame(TestFrames.RandomContent(9200 + i), W, H, i * Dt);
        t.Check(r.HasEnoughData, "robust: 1 s 60 fps reading ready");
        t.Near(r.MeasuredFps, 60.0, 0.2, "robust: 1 s fps≈60");

        double lastValidTimestamp = 60 * Dt;
        // Backwards timestamp is clamped to the last one: no exception, no time going backwards.
        r = b.ProcessFrame(TestFrames.RandomContent(9999), W, H, lastValidTimestamp - 0.5);
        t.Near(r.TimestampSeconds, lastValidTimestamp, 1e-9, "timestamp: backwards frame clamped to last timestamp");
        t.Near(r.MeasuredFps, 60.0, 0.5, "timestamp: clamped frame does not corrupt fps");
        t.Check(r.TimestampSeconds >= lastValidTimestamp, "timestamp: never goes backwards");

        r = b.ProcessNoFrame(double.NaN);
        t.Near(r.TimestampSeconds, lastValidTimestamp, 1e-9, "timestamp: NaN NoFrame clamped, timestamp stays finite");
        r = b.ProcessNoFrame(double.NegativeInfinity);
        t.Near(r.TimestampSeconds, lastValidTimestamp, 1e-9, "timestamp: -Infinity NoFrame clamped");

        r = b.ProcessFrame(TestFrames.RandomContent(10000), W, H, lastValidTimestamp + Dt);
        t.Near(r.TimestampSeconds, lastValidTimestamp + Dt, 1e-9, "timestamp: next valid timestamp accepted after clamping");
        t.Near(r.MeasuredFps, 60.0, 0.5, "timestamp: fps≈60 after clamped frame");

        // Reset returns to a brand-new analyzer state.
        b.Reset();
        var afterReset = b.Current;
        t.Check(!afterReset.HasEnoughData, "Reset: HasEnoughData=false");
        t.Equal(afterReset.MeasuredFps, 0.0, "Reset: MeasuredFps=0");
        t.Equal(afterReset.StateLabel, FrameRateAnalyzer.SamplingLabel, "Reset: StateLabel=采样中");
        t.Equal(afterReset.UniqueFrames, 0, "Reset: UniqueFrames=0");
        t.Equal(afterReset.TotalFrames, 0, "Reset: TotalFrames=0");
        t.Equal(afterReset.RecentFrameIntervalsMs.Count, 0, "Reset: Recent empty");
        t.Equal(afterReset.LastValidFps, 0.0, "Reset: LastValidFps=0");
        t.Equal(afterReset.TimestampSeconds, 0.0, "Reset: TimestampSeconds=0");
        t.Check(!afterReset.IsStaticScene, "Reset: not static");

        // After Reset, an earlier time origin is accepted again.
        for (int i = 0; i <= 60; i++)
            r = b.ProcessFrame(TestFrames.RandomContent(1100 + i), W, H, i * Dt);
        t.Check(r.HasEnoughData, "Reset: reusable after reset");
        t.Near(r.MeasuredFps, 60.0, 0.2, "Reset: fps≈60 after restarting from t=0");

        // Reconfigure clears history and applies the new window / sensitivity.
        b.Reconfigure(new FrameRateAnalyzerOptions
        {
            WindowSeconds = 1.5,
            Sensitivity = FrameRateSensitivity.High,
            StaticSceneSeconds = 0.75,
            SampleWidth = 160,
            SampleHeight = 90,
        });
        var afterReconfigure = b.Current;
        t.Check(!afterReconfigure.HasEnoughData, "Reconfigure: cleared (HasEnoughData=false)");
        t.Equal(afterReconfigure.StateLabel, FrameRateAnalyzer.SamplingLabel, "Reconfigure: StateLabel=采样中");
        t.Equal(afterReconfigure.MeasuredFps, 0.0, "Reconfigure: MeasuredFps=0");
        t.Near(afterReconfigure.WindowSeconds, 1.5, 1e-9, "Reconfigure: WindowSeconds updated");
        t.Equal(afterReconfigure.LastValidFps, 0.0, "Reconfigure: LastValidFps cleared");

        for (int i = 0; i <= 120; i++)
            r = b.ProcessFrame(TestFrames.RandomContent(1300 + i), W, H, i * Dt);
        t.Near(r.WindowSeconds, 1.5, 1e-9, "Reconfigure: reading reports new WindowSeconds");
        t.Check(r.HasEnoughData, "Reconfigure: data after new 1.5 s window");
        t.Near(r.MeasuredFps, 60.0, 0.5, "Reconfigure: fps≈60 with 1.5 s window");
        t.Equal(r.UniqueFrames, 90, "Reconfigure: 1.5 s @60 window holds 90 unique frames");
        t.Equal(r.TotalFrames, 90, "Reconfigure: 1.5 s @60 window holds 90 total frames");

        b.Reconfigure(new FrameRateAnalyzerOptions { WindowSeconds = 2.5, Sensitivity = FrameRateSensitivity.Low });
        t.Equal(b.Current.WindowSeconds, 2.5, "Reconfigure: second call applies values immediately");
        t.Equal(b.Current.StateLabel, FrameRateAnalyzer.SamplingLabel, "Reconfigure: second call clears again");

        // IVideoFrameObserver forwarding.
        IVideoFrameObserver observer = new FrameRateAnalyzer();
        for (int i = 0; i <= 60; i++)
            observer.OnSampledFrame(TestFrames.RandomContent(1500 + i), W, H, i * Dt);
        var forwarded = ((FrameRateAnalyzer)observer).Current;
        t.Check(forwarded.HasEnoughData, "OnSampledFrame: forwarded frames produce measurement data");
        t.Near(forwarded.MeasuredFps, 60.0, 0.2, "OnSampledFrame: forwarded fps≈60");
    }

    private static void TestScaledSampleRaster(TestHarness t)
    {
        t.Section("FrameRateAnalyzer — 320×180 sample raster (block grid normalised via SampleWidth/Height)");
        const int w = 320;
        const int h = 180;
        var a = new FrameRateAnalyzer();
        FrameRateReading r = a.Current;
        for (int i = 0; i <= 180; i++)
            r = a.ProcessFrame(TestFrames.RandomContent(17000 + i, w, h), w, h, i * Dt);

        t.Info($"  320×180 60 fps: fps={r.MeasuredFps:0.###}, unique={r.UniqueFrames}/{r.TotalFrames}, dup={r.DuplicateFramePercent:0.##}%, torn={r.TornFrames}");
        t.Check(r.HasEnoughData & !r.IsStaticScene, "320×180: measuring");
        t.Near(r.MeasuredFps, 60.0, 0.5, "320×180: fps≈60");
        t.Near(r.DuplicateFramePercent, 0.0, 0.5, "320×180: duplicate≈0%");
        t.Equal(r.TornFrames, 0, "320×180: no false tears");

        // 30 fps on the larger raster.
        var b = new FrameRateAnalyzer();
        FrameRateReading rb = b.Current;
        for (int i = 0; i <= 180; i++)
            rb = b.ProcessFrame(TestFrames.RandomContent(18000 + i / 2, w, h), w, h, i * Dt);
        t.Info($"  320×180 30 fps: fps={rb.MeasuredFps:0.###}, unique={rb.UniqueFrames}/{rb.TotalFrames}, dup={rb.DuplicateFramePercent:0.##}%");
        t.Near(rb.MeasuredFps, 30.0, 0.4, "320×180: 30 fps repeated twice reads ≈30");
        t.Near(rb.DuplicateFramePercent, 50.0, 0.5, "320×180: duplicates≈50%");
    }
}
