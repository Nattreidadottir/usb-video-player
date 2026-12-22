using System.Diagnostics;
using Usb3Video.Core.Analytics;

namespace Usb3Video.AnalyticsTests;

internal static class PerformanceSuite
{
    public static void Run(TestHarness t)
    {
        t.Section("Performance — 600 frames (60×10) at 160×90");
        const int W = TestFrames.Width;
        const int H = TestFrames.Height;
        const int FrameCount = 600;
        const double Dt = 1.0 / 60.0;

        var frames = new byte[FrameCount][];
        for (int i = 0; i < FrameCount; i++) frames[i] = TestFrames.RandomContent(50000 + i);

        // Warm up JIT/tiering paths before timing.
        var warmAnalyzer = new FrameRateAnalyzer();
        for (int i = 0; i < 60; i++) warmAnalyzer.ProcessFrame(frames[i], W, H, i * Dt);
        var warmDetector = new SignalDetector();
        for (int i = 0; i < 60; i++) warmDetector.ProcessFrame(frames[i], W, H, i * Dt);

        var analyzer = new FrameRateAnalyzer();
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        FrameRateReading reading = analyzer.Current;
        for (int i = 0; i < FrameCount; i++)
        {
            reading = analyzer.ProcessFrame(frames[i], W, H, i * Dt);
        }

        sw.Stop();
        long analyzerAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        double analyzerMs = sw.Elapsed.TotalMilliseconds;
        t.Info($"  FrameRateAnalyzer: {FrameCount} frames in {analyzerMs:0.##} ms — {analyzerMs / FrameCount * 1000.0:0.##} µs/frame, " +
               $"{analyzerMs * 1000.0 / FrameCount:0.#} µs/frame, {analyzerMs / FrameCount * 60.0:0.##} ms per 60-frame second, " +
               $"alloc={analyzerAlloc / 1024.0:0.#} KB, fps={reading.MeasuredFps:0.###}");

        t.Check(analyzerMs < 5000.0, "perf: FrameRateAnalyzer 600 frames finishes well under 5 s", $"{analyzerMs:0.##} ms");
        t.Near(reading.MeasuredFps, 60.0, 0.5, "perf: 600-frame analyzer run still measures ≈60 fps");
        t.Equal(reading.TotalFrames, 180, "perf: 3 s window at the end of the run holds 180 samples");
        t.Check(reading.HasEnoughData && !reading.IsStaticScene, "perf: analyzer state valid after 600 frames");
        t.Check(reading.RecentFrameIntervalsMs.Count == 120, "perf: Recent array capped at 120 intervals");

        var detector = new SignalDetector();
        allocBefore = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        SignalStatus status = detector.Status;
        for (int i = 0; i < FrameCount; i++)
        {
            status = detector.ProcessFrame(frames[i], W, H, i * Dt);
        }

        sw.Stop();
        long detectorAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        double detectorMs = sw.Elapsed.TotalMilliseconds;
        t.Info($"  SignalDetector: {FrameCount} frames in {detectorMs:0.##} ms — {detectorMs / FrameCount * 1000.0:0.##} µs/frame, " +
               $"alloc={detectorAlloc / 1024.0:0.#} KB, presence={status.Presence}, samples={status.SamplesSeen}");

        t.Check(detectorMs < 5000.0, "perf: SignalDetector 600 frames finishes well under 5 s", $"{detectorMs:0.##} ms");
        t.Equal(status.Presence, SignalPresence.Present, "perf: detector reads Present after 600 active frames");
        t.Equal(status.SamplesSeen, 600L, "perf: detector counted 600 samples");

        t.Info($"  budget reference: real-time 60 fps requires < 16.67 ms per frame; analyzer uses {analyzerMs / FrameCount:0.###} ms/frame at this test raster.");
    }
}
