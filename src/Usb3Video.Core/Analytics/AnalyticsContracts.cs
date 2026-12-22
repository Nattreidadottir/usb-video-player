using Usb3Video.Core.Models;

namespace Usb3Video.Core.Analytics;

/// <summary>
/// Receives small BGRA frames sampled from the capture presenter: 160×90 frames for frame-rate
/// analysis, and 480×270 signal frames for strict true-black signal detection.
/// The span is only valid for the duration of the call. timestampSeconds is a monotonic timestamp.
/// </summary>
public interface IVideoFrameObserver
{
    void OnSampledFrame(ReadOnlySpan<byte> bgra, int width, int height, double timestampSeconds);
}

public enum SignalPresence
{
    Initializing = 0,
    Present = 1,
    Absent = 2,
}

public sealed record SignalDetectorOptions
{
    /// <summary>How long strictly black frames must persist before the signal is considered absent.</summary>
    public double BlankThresholdSeconds { get; init; } = 2.0;
    /// <summary>How long without any capture frame before the signal is considered absent.</summary>
    public double FrameStallTimeoutSeconds { get; init; } = 2.5;
    /// <summary>Pixel luma (0..255) at or below which a pixel counts as black (default 16).</summary>
    public double BlackPixelMaxLuma { get; init; } = 16.0;
    /// <summary>Minimum fraction of pixels that must be at/below the black luma ceiling (default 0.999 = 99.9%).</summary>
    public double RequiredBlackPixelFraction { get; init; } = 0.999;
    /// <summary>Maximum whole-frame mean luma for a frame to count as true black (default 12.0).</summary>
    public double MaxMeanLuma { get; init; } = 12.0;
}

public sealed record SignalStatus
{
    public SignalPresence Presence { get; init; } = SignalPresence.Initializing;
    public string Reason { get; init; } = "等待视频帧";
    public double BlankForSeconds { get; init; }
    public double SecondsSinceLastFrame { get; init; }
    public double MeanLuma { get; init; }
    public double LumaStdDev { get; init; }
    /// <summary>Fraction of sampled pixels with luma at/below the detector's black luma ceiling.</summary>
    public double BlackPixelFraction { get; init; }
    public bool IsBlankFrame { get; init; }
    public long SamplesSeen { get; init; }
    public double TimestampSeconds { get; init; }
}

public sealed record FrameRateAnalyzerOptions
{
    public double WindowSeconds { get; init; } = 3.0;
    public FrameRateSensitivity Sensitivity { get; init; } = FrameRateSensitivity.Normal;
    /// <summary>When no new-content frame has been seen for this long, the scene is reported as static.</summary>
    public double StaticSceneSeconds { get; init; } = 1.25;
    /// <summary>Sampled frame width (default 160) and height (default 90), used for threshold normalization and tear bands.</summary>
    public int SampleWidth { get; init; } = 160;
    public int SampleHeight { get; init; } = 90;
}

/// <summary>
/// Live estimate of the real source frame rate from the capture stream, following the principle used by
/// Digital Foundry/TrDrop: count unique (non-duplicate) frames in a fixed-Hz capture over a sliding window;
/// duplicated frames reveal 30 fps-on-60 Hz / uneven pacing, and horizontal-band differences reveal tearing.
/// </summary>
public sealed record FrameRateReading
{
    public bool HasEnoughData { get; init; }
    public bool IsStaticScene { get; init; }
    public string StateLabel { get; init; } = "采样中";
    public double MeasuredFps { get; init; }
    public double AverageFrameTimeMs { get; init; }
    public double MedianFrameTimeMs { get; init; }
    public double P95FrameTimeMs { get; init; }
    public double MinFrameIntervalMs { get; init; }
    public double MaxFrameIntervalMs { get; init; }
    public double DuplicateFramePercent { get; init; }
    public double TornFramePercent { get; init; }
    public int UniqueFrames { get; init; }
    public int TotalFrames { get; init; }
    public int TornFrames { get; init; }
    public double WindowSeconds { get; init; }
    public double LastFrameIntervalMs { get; init; }
    public double SourceCaptureFps { get; init; }
    public double LastValidFps { get; init; }
    public double TimestampSeconds { get; init; }
    public IReadOnlyList<double> RecentFrameIntervalsMs { get; init; } = Array.Empty<double>();
}
