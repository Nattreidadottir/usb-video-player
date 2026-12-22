using Usb3Video.Core.Models;

namespace Usb3Video.Core.Analytics;

/// <summary>
/// Estimates the real source frame rate of a fixed-rate (typically 60 Hz) capture stream.
/// </summary>
/// <remarks>
/// <para>
/// The principle follows Digital Foundry / TrDrop: a capture card samples the same source frame repeatedly, so
/// comparing each sampled frame with the previous one reveals duplicate frames. A 60 fps source changes every
/// sample, a 30 fps source repeats every second sample, 45 fps keeps 3 of every 4 samples unique and 24 fps on
/// 60 Hz keeps 2 of every 5 samples unique. The analyzer tracks these unique (new-content) frame timestamps in
/// a sliding window and reports the measured rate, frame-time distribution and duplicate / tear percentages.
/// </para>
/// <para>
/// Comparison is done on 8-bit luma. Per sampled frame the analyzer computes, for every 8×8-equivalent block
/// (block size is scaled by <see cref="FrameRateAnalyzerOptions.SampleWidth"/>/<see cref="FrameRateAnalyzerOptions.SampleHeight"/>
/// so other sample rasters use the same normalised block grid), the mean absolute luma difference and the share
/// of "significant" pixels. A block counts as changed when either its mean difference reaches the sensitivity
/// profile's block threshold (broad changes) or enough of its pixels changed strongly (small, high-contrast
/// movement). The frame is new content when the changed-block fraction reaches the profile's minimum, or when
/// tearing is detected. Small sensor / compression noise stays below the significant-pixel threshold and its
/// block mean remains well below the block threshold, so noisy static frames remain duplicates.
/// </para>
/// <para>
/// Tearing: the frame is split into 8 horizontal bands. A frame is reported as torn only when its bands cleanly
/// split into two groups across a boundary in the middle half of the picture — one end group (≥ 1/4 of the
/// picture height) is near-identical to the previous frame and every remaining band is strongly changed
/// (and vice versa, new content on top). The change on the changed side must also clearly dominate the quiet
/// side (at least 2× its mean difference + 1 and the profile's changed-band threshold). Ordinary full-frame
/// motion, scene cuts and small local motion / HUD updates do not have this two-group structure and are not
/// reported as tears. A torn frame is counted as new content (its interval still contributes to frame time).
/// </para>
/// <para>
/// Window accounting: the sliding window is the half-open interval (now − WindowSeconds, now]. Only new-content
/// frames carry a frame interval (time since the previous unique frame). MeasuredFps is the number of in-window
/// unique frames divided by the sum of their intervals — the actual time span those unique frames cover — which
/// is also 1000 / AverageFrameTimeMs. The very first frame of a measurement segment is the timing baseline and
/// is not itself counted in the window; at a full 3 s window the counts therefore stabilise at 180 / 90 / 135 /
/// 72 unique frames for 60 / 30 / 45 / 24 fps on a 60 Hz capture.
/// </para>
/// <para>
/// Static scene: when no new-content frame has been seen for <see cref="FrameRateAnalyzerOptions.StaticSceneSeconds"/>,
/// <see cref="FrameRateReading.IsStaticScene"/> becomes true, MeasuredFps is forced to 0 and the previous
/// measurement (statistics, intervals and LastValidFps) is frozen and reported with the static state label.
/// When movement resumes, the static gap is excluded from frame intervals: the resuming frame starts a fresh
/// measurement window and is reported as "采样中" until at least ~1 s of new data has accumulated. LastValidFps
/// and the RecentFrameIntervalsMs sparkline are retained across the gap.
/// </para>
/// <para>
/// Invalid dimensions / short spans are ignored safely and the current reading is returned. Timestamps that go
/// backwards (or are NaN / infinite) are clamped to the previous timestamp and never throw. All members are
/// thread-safe; readings are immutable snapshots (the Recent list is a detached array).
/// </para>
/// </remarks>
public sealed class FrameRateAnalyzer : IVideoFrameObserver
{
    /// <summary>State label while the window is still warming up (or after a static-scene restart).</summary>
    public const string SamplingLabel = "采样中";

    /// <summary>State label once at least ~1 s of data supports an estimate.</summary>
    public const string MeasuringLabel = "实时帧率";

    /// <summary>State label while the picture is static and no frame rate can be measured.</summary>
    public const string StaticLabel = "画面静止（无法测帧）";

    private const double DefaultWindowSeconds = 3.0;
    private const double DefaultStaticSceneSeconds = 1.25;
    private const int DefaultSampleWidth = 160;
    private const int DefaultSampleHeight = 90;

    /// <summary>Minimum observation span before <see cref="FrameRateReading.HasEnoughData"/> becomes true.</summary>
    private const double MinDataSeconds = 1.0;

    private const int MinUniqueEventsForData = 2;
    private const int MaxRecentIntervals = 120;
    private const int TearBandCount = 8;
    private const int MinHeightForTear = 16;

    private readonly object _gate = new();
    private FrameRateAnalyzerOptions _options;
    private DiffProfile _profile;
    private FrameRateReading _current;

    private readonly Queue<FrameRecord> _frames = new();
    private readonly Queue<double> _recentIntervals = new();
    private readonly List<double> _scratchIntervals = new();
    private double[] _recentSnapshot = Array.Empty<double>();

    private byte[] _curLuma = Array.Empty<byte>();
    private byte[] _prevLuma = Array.Empty<byte>();
    private int _frameWidth;
    private int _frameHeight;
    private bool _hasPrev;

    private readonly long[] _bandSum = new long[TearBandCount];
    private readonly int[] _bandSig = new int[TearBandCount];
    private readonly int[] _bandPixels = new int[TearBandCount];

    private bool _hasClock;
    private double _lastTimestamp;

    private bool _hasSegment;
    private double _segmentStartTimestamp;
    private bool _hasLastUnique;
    private double _lastUniqueTimestamp;

    private bool _staticActive;
    private FrameRateReading? _staticReading;
    private double _lastValidFps;

    /// <summary>Creates an analyzer in the "采样中" state. The supplied options are normalised/clamped.</summary>
    public FrameRateAnalyzer(FrameRateAnalyzerOptions? options = null)
    {
        _options = NormalizeOptions(options);
        _profile = ProfileFor(_options.Sensitivity);
        _current = new FrameRateReading { WindowSeconds = _options.WindowSeconds };
    }

    /// <summary>Current immutable snapshot (also updated by <see cref="ProcessNoFrame"/>).</summary>
    public FrameRateReading Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>
    /// Feeds one tightly packed BGRA32 sampled capture frame. Returns the updated reading. Invalid
    /// dimensions or short spans are ignored and leave the current reading untouched.
    /// </summary>
    public FrameRateReading ProcessFrame(ReadOnlySpan<byte> bgra, int width, int height, double timestampSeconds)
    {
        lock (_gate)
        {
            if (width <= 0 || height <= 0) return _current;
            long pixels64 = (long)width * height;
            if (pixels64 > bgra.Length / 4 || pixels64 > int.MaxValue) return _current;
            int pixelCount = (int)pixels64;

            double now = AdvanceClock(timestampSeconds);

            if (!_hasPrev || width != _frameWidth || height != _frameHeight)
            {
                if (_hasPrev)
                {
                    // Resolution / geometry changed: previous comparison data is meaningless. Start over,
                    // but keep the clock at the current timestamp.
                    ResetCore();
                    _lastTimestamp = now;
                    _hasClock = true;
                }

                _frameWidth = width;
                _frameHeight = height;
                EnsureLumaBuffers(pixelCount);
                ComputeLuma(bgra, pixelCount, _curLuma);
                _hasPrev = true;
                SwapLumaBuffers();

                BeginSegment(now);
                Recompute(now);
                return _current;
            }

            ComputeLuma(bgra, pixelCount, _curLuma);
            DiffVerdict verdict = AnalyzeDiff(width, height);
            bool isNewContent = verdict.NewContent;
            bool isTorn = verdict.Torn;

            if (_staticActive)
            {
                SwapLumaBuffers();
                if (!isNewContent)
                {
                    // Still static: keep the frozen measurement, only advance the clock.
                    _current = _staticReading! with { TimestampSeconds = now };
                    return _current;
                }

                // Movement resumed: the static gap is not a frame interval. Start a fresh measurement
                // segment with this frame as the baseline; LastValidFps and the Recent sparkline persist.
                BeginSegment(now);
                Recompute(now);
                return _current;
            }

            if (isNewContent)
            {
                double intervalMs = (now - _lastUniqueTimestamp) * 1000.0;
                if (intervalMs > 0.0 && double.IsFinite(intervalMs))
                {
                    EnqueueRecord(now, isNewContent: true, isTorn: isTorn, intervalMs: intervalMs);
                    _lastUniqueTimestamp = now;
                    AppendRecentInterval(intervalMs);
                }
                else
                {
                    // Identical timestamps cannot define a frame interval; keep the frame as a duplicate
                    // for measurement purposes (it still becomes the comparison baseline below).
                    isNewContent = false;
                    isTorn = false;
                    EnqueueRecord(now, isNewContent: false, isTorn: false, intervalMs: 0.0);
                }
            }
            else
            {
                EnqueueRecord(now, isNewContent: false, isTorn: false, intervalMs: 0.0);
            }

            SwapLumaBuffers();
            Recompute(now);

            double sinceUnique = now - _lastUniqueTimestamp;
            if (_hasLastUnique && sinceUnique > AnalyticsMath.TimeEpsilon &&
                sinceUnique + AnalyticsMath.TimeEpsilon >= _options.StaticSceneSeconds)
            {
                EnterStatic(now);
            }

            return _current;
        }
    }

    /// <summary>
    /// Advances time without a new frame (timeout / idle tick). The sliding window is aged and, once
    /// <see cref="FrameRateAnalyzerOptions.StaticSceneSeconds"/> has elapsed since the last new-content frame,
    /// the analyzer reports the frozen static-scene reading. Never throws and never loses previous statistics.
    /// </summary>
    public FrameRateReading ProcessNoFrame(double timestampSeconds)
    {
        lock (_gate)
        {
            double now = AdvanceClock(timestampSeconds);

            if (!_hasSegment)
            {
                _current = _current with { TimestampSeconds = now };
                return _current;
            }

            if (_staticActive)
            {
                _current = _staticReading! with { TimestampSeconds = now };
                return _current;
            }

            Recompute(now);

            double sinceUnique = now - _lastUniqueTimestamp;
            if (_hasLastUnique && sinceUnique > AnalyticsMath.TimeEpsilon &&
                sinceUnique + AnalyticsMath.TimeEpsilon >= _options.StaticSceneSeconds)
            {
                EnterStatic(now);
            }

            return _current;
        }
    }

    /// <summary>Forwards an observer sample to <see cref="ProcessFrame"/>.</summary>
    public void OnSampledFrame(ReadOnlySpan<byte> bgra, int width, int height, double timestampSeconds)
    {
        ProcessFrame(bgra, width, height, timestampSeconds);
    }

    /// <summary>Clears all measurement state (window, intervals, LastValidFps, static state).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            ResetCore();
        }
    }

    /// <summary>Clears measurement state and applies the new options (normalised/clamped).</summary>
    public void Reconfigure(FrameRateAnalyzerOptions options)
    {
        lock (_gate)
        {
            _options = NormalizeOptions(options);
            _profile = ProfileFor(_options.Sensitivity);
            ResetCore();
        }
    }

    private static FrameRateAnalyzerOptions NormalizeOptions(FrameRateAnalyzerOptions? options)
    {
        var o = options ?? new FrameRateAnalyzerOptions();
        double window = AnalyticsMath.FiniteOr(o.WindowSeconds, DefaultWindowSeconds);
        window = window > 0.0 ? Math.Clamp(window, 0.1, 3600.0) : DefaultWindowSeconds;

        double staticSeconds = AnalyticsMath.FiniteOr(o.StaticSceneSeconds, DefaultStaticSceneSeconds);
        staticSeconds = Math.Clamp(staticSeconds, 0.0, 3600.0);

        int sampleWidth = o.SampleWidth > 0 ? Math.Min(o.SampleWidth, 16384) : DefaultSampleWidth;
        int sampleHeight = o.SampleHeight > 0 ? Math.Min(o.SampleHeight, 16384) : DefaultSampleHeight;

        FrameRateSensitivity sensitivity = Enum.IsDefined(typeof(FrameRateSensitivity), o.Sensitivity)
            ? o.Sensitivity
            : FrameRateSensitivity.Normal;

        return new FrameRateAnalyzerOptions
        {
            WindowSeconds = window,
            Sensitivity = sensitivity,
            StaticSceneSeconds = staticSeconds,
            SampleWidth = sampleWidth,
            SampleHeight = sampleHeight,
        };
    }

    private static DiffProfile ProfileFor(FrameRateSensitivity sensitivity) => sensitivity switch
    {
        FrameRateSensitivity.Low => new DiffProfile(
            BlockMadThreshold: 16.0,
            SignificantDelta: 32,
            SignificantBlockFraction: 0.35,
            MinChangedBlockFraction: 0.030,
            TearQuietBandMad: 4.0,
            TearQuietBandSigFraction: 0.02,
            TearChangedBandMad: 10.0,
            TearChangedBandSigFraction: 0.25),
        FrameRateSensitivity.High => new DiffProfile(
            BlockMadThreshold: 4.0,
            SignificantDelta: 8,
            SignificantBlockFraction: 0.05,
            MinChangedBlockFraction: 0.004,
            TearQuietBandMad: 1.5,
            TearQuietBandSigFraction: 0.02,
            TearChangedBandMad: 3.0,
            TearChangedBandSigFraction: 0.06),
        _ => new DiffProfile(
            BlockMadThreshold: 8.0,
            SignificantDelta: 16,
            SignificantBlockFraction: 0.15,
            MinChangedBlockFraction: 0.012,
            TearQuietBandMad: 3.0,
            TearQuietBandSigFraction: 0.02,
            TearChangedBandMad: 5.0,
            TearChangedBandSigFraction: 0.15),
    };

    private void ResetCore()
    {
        _frames.Clear();
        _recentIntervals.Clear();
        _recentSnapshot = Array.Empty<double>();
        _scratchIntervals.Clear();

        _hasPrev = false;
        _frameWidth = 0;
        _frameHeight = 0;
        _hasClock = false;
        _lastTimestamp = 0.0;

        _hasSegment = false;
        _segmentStartTimestamp = 0.0;
        _hasLastUnique = false;
        _lastUniqueTimestamp = 0.0;

        _staticActive = false;
        _staticReading = null;
        _lastValidFps = 0.0;

        _current = new FrameRateReading { WindowSeconds = _options.WindowSeconds };
    }

    /// <summary>
    /// Clamps the caller timestamp to the previous one; the first observation defines the clock origin.
    /// NaN / infinity are treated as "no advance".
    /// </summary>
    private double AdvanceClock(double timestampSeconds)
    {
        double now;
        if (_hasClock)
        {
            now = double.IsFinite(timestampSeconds) && timestampSeconds > _lastTimestamp
                ? timestampSeconds
                : _lastTimestamp;
        }
        else
        {
            now = double.IsFinite(timestampSeconds) ? timestampSeconds : 0.0;
            _hasClock = true;
        }

        _lastTimestamp = now;
        return now;
    }

    private void BeginSegment(double now)
    {
        _frames.Clear();
        _hasSegment = true;
        _segmentStartTimestamp = now;
        _hasLastUnique = true;
        _lastUniqueTimestamp = now;
        _staticActive = false;
        _staticReading = null;
    }

    private void EnterStatic(double now)
    {
        _staticActive = true;
        _staticReading = _current with
        {
            IsStaticScene = true,
            StateLabel = StaticLabel,
            MeasuredFps = 0.0,
            LastValidFps = _lastValidFps,
            TimestampSeconds = now,
        };
        _current = _staticReading;
        _frames.Clear();
        _scratchIntervals.Clear();
    }

    private void EnsureLumaBuffers(int pixelCount)
    {
        if (_prevLuma.Length == pixelCount) return;
        _prevLuma = new byte[pixelCount];
        _curLuma = new byte[pixelCount];
    }

    private static void ComputeLuma(ReadOnlySpan<byte> bgra, int pixelCount, byte[] destination)
    {
        for (int p = 0, i = 0; p < pixelCount; p++, i += 4)
        {
            destination[p] = (byte)((29 * bgra[i + 2] + 150 * bgra[i + 1] + 77 * bgra[i] + 128) >> 8);
        }
    }

    private void SwapLumaBuffers()
    {
        (_prevLuma, _curLuma) = (_curLuma, _prevLuma);
    }

    private void EnqueueRecord(double timestamp, bool isNewContent, bool isTorn, double intervalMs)
    {
        _frames.Enqueue(new FrameRecord
        {
            Timestamp = timestamp,
            IsNewContent = isNewContent,
            IsTorn = isTorn,
            IntervalMs = intervalMs,
        });
    }

    private void AppendRecentInterval(double intervalMs)
    {
        if (_recentIntervals.Count >= MaxRecentIntervals) _recentIntervals.Dequeue();
        _recentIntervals.Enqueue(intervalMs);
        var snapshot = new double[_recentIntervals.Count];
        _recentIntervals.CopyTo(snapshot, 0);
        _recentSnapshot = snapshot;
    }

    private DiffVerdict AnalyzeDiff(int width, int height)
    {
        DiffProfile p = _profile;
        byte[] cur = _curLuma;
        byte[] prev = _prevLuma;

        Array.Clear(_bandSum, 0, _bandSum.Length);
        Array.Clear(_bandSig, 0, _bandSig.Length);
        Array.Clear(_bandPixels, 0, _bandPixels.Length);

        // Normalise the block raster to the configured sample size: 8 px at 90 px sample height, 16 px at
        // 180 px, etc. The block grid stays ~20×12 for a 16:9 sample and thresholds are fractions of it.
        int blockW = Math.Max(4, (int)Math.Round(8.0 * width / _options.SampleWidth, MidpointRounding.AwayFromZero));
        int blockH = Math.Max(4, (int)Math.Round(8.0 * height / _options.SampleHeight, MidpointRounding.AwayFromZero));
        int blockCols = (width + blockW - 1) / blockW;
        int blockRows = (height + blockH - 1) / blockH;
        int changedBlocks = 0;

        for (int by = 0; by < blockRows; by++)
        {
            int y0 = by * blockH;
            int y1 = Math.Min(height, y0 + blockH);
            for (int bx = 0; bx < blockCols; bx++)
            {
                int x0 = bx * blockW;
                int x1 = Math.Min(width, x0 + blockW);
                int rowWidth = x1 - x0;
                int sum = 0;
                int sig = 0;
                int count = 0;

                for (int y = y0; y < y1; y++)
                {
                    int rowBase = y * width;
                    int rowSum = 0;
                    int rowSig = 0;
                    for (int x = x0; x < x1; x++)
                    {
                        int d = cur[rowBase + x] - prev[rowBase + x];
                        if (d < 0) d = -d;
                        rowSum += d;
                        if (d >= p.SignificantDelta) rowSig++;
                    }

                    sum += rowSum;
                    sig += rowSig;
                    count += rowWidth;

                    int band = y * TearBandCount / height;
                    _bandSum[band] += rowSum;
                    _bandSig[band] += rowSig;
                    _bandPixels[band] += rowWidth;
                }

                double mad = sum / (double)count;
                if (mad >= p.BlockMadThreshold ||
                    (sig > 0 && sig / (double)count >= p.SignificantBlockFraction))
                {
                    changedBlocks++;
                }
            }
        }

        int blockCount = blockCols * blockRows;
        int minChangedBlocks = Math.Max(1, (int)Math.Ceiling(p.MinChangedBlockFraction * blockCount - 1e-9));
        bool newByBlocks = changedBlocks >= minChangedBlocks;
        bool torn = height >= MinHeightForTear && DetectTear(p);
        return new DiffVerdict(newByBlocks || torn, torn);
    }

    private bool DetectTear(in DiffProfile p)
    {
        const int bands = TearBandCount;
        Span<double> mad = stackalloc double[bands];
        Span<double> sigFraction = stackalloc double[bands];

        for (int b = 0; b < bands; b++)
        {
            int px = _bandPixels[b];
            mad[b] = px > 0 ? _bandSum[b] / (double)px : 0.0;
            sigFraction[b] = px > 0 ? _bandSig[b] / (double)px : 0.0;
        }

        // At least 1/4 of the picture height on each side; the boundary therefore sits between 25% and 75%.
        int minEnd = Math.Max(2, bands / 4);
        int maxEnd = bands - minEnd;

        for (int k = minEnd; k <= maxEnd; k++)
        {
            // Top end duplicated, bottom changed.
            if (TearSplit(mad, sigFraction, 0, k, k, bands, p)) return true;
            // Bottom end duplicated, top changed.
            if (TearSplit(mad, sigFraction, bands - k, bands, 0, bands - k, p)) return true;
        }

        return false;
    }

    private static bool TearSplit(
        ReadOnlySpan<double> mad,
        ReadOnlySpan<double> sigFraction,
        int quietStart,
        int quietEnd,
        int changedStart,
        int changedEnd,
        in DiffProfile p)
    {
        double maxQuietMad = 0.0;
        for (int b = quietStart; b < quietEnd; b++)
        {
            if (mad[b] > p.TearQuietBandMad || sigFraction[b] > p.TearQuietBandSigFraction) return false;
            if (mad[b] > maxQuietMad) maxQuietMad = mad[b];
        }

        double requiredChangedMad = Math.Max(p.TearChangedBandMad, 2.0 * maxQuietMad + 1.0);
        for (int b = changedStart; b < changedEnd; b++)
        {
            if (mad[b] < requiredChangedMad || sigFraction[b] < p.TearChangedBandSigFraction) return false;
        }

        return true;
    }

    private void Recompute(double now)
    {
        if (!_hasSegment)
        {
            _current = _current with { TimestampSeconds = now, WindowSeconds = _options.WindowSeconds };
            return;
        }

        double window = _options.WindowSeconds;
        double cutoff = now - window;
        if (cutoff < _segmentStartTimestamp) cutoff = _segmentStartTimestamp;

        while (_frames.Count > 0 && _frames.Peek().Timestamp <= cutoff + AnalyticsMath.TimeEpsilon)
        {
            _frames.Dequeue();
        }

        int total = 0;
        int unique = 0;
        int torn = 0;
        double intervalSumMs = 0.0;
        double lastIntervalMs = 0.0;
        _scratchIntervals.Clear();

        foreach (FrameRecord record in _frames)
        {
            total++;
            if (!record.IsNewContent) continue;
            unique++;
            if (record.IsTorn) torn++;
            intervalSumMs += record.IntervalMs;
            lastIntervalMs = record.IntervalMs;
            _scratchIntervals.Add(record.IntervalMs);
        }

        double measuredFps = 0.0;
        double average = 0.0;
        double median = 0.0;
        double p95 = 0.0;
        double min = 0.0;
        double max = 0.0;

        if (unique > 0 && intervalSumMs > 0.0)
        {
            measuredFps = unique * 1000.0 / intervalSumMs;
            average = intervalSumMs / unique;
            _scratchIntervals.Sort();
            min = _scratchIntervals[0];
            max = _scratchIntervals[^1];
            median = PercentileSorted(_scratchIntervals, 50.0);
            p95 = PercentileSorted(_scratchIntervals, 95.0);
        }

        double effectiveSpan = Math.Max(0.0, now - cutoff);
        double sourceCaptureFps = total > 0 && effectiveSpan > 1e-9 ? total / effectiveSpan : 0.0;
        bool hasEnough = unique >= MinUniqueEventsForData
            && effectiveSpan + AnalyticsMath.TimeEpsilon >= MinDataSeconds
            && measuredFps > 0.0;

        if (hasEnough) _lastValidFps = measuredFps;

        _current = new FrameRateReading
        {
            HasEnoughData = hasEnough,
            IsStaticScene = false,
            StateLabel = hasEnough ? MeasuringLabel : SamplingLabel,
            MeasuredFps = measuredFps,
            AverageFrameTimeMs = average,
            MedianFrameTimeMs = median,
            P95FrameTimeMs = p95,
            MinFrameIntervalMs = min,
            MaxFrameIntervalMs = max,
            DuplicateFramePercent = total > 0 ? (total - unique) * 100.0 / total : 0.0,
            TornFramePercent = total > 0 ? torn * 100.0 / total : 0.0,
            UniqueFrames = unique,
            TotalFrames = total,
            TornFrames = torn,
            WindowSeconds = window,
            LastFrameIntervalMs = lastIntervalMs,
            SourceCaptureFps = sourceCaptureFps,
            LastValidFps = _lastValidFps,
            TimestampSeconds = now,
            RecentFrameIntervalsMs = _recentSnapshot,
        };
    }

    private static double PercentileSorted(IReadOnlyList<double> sorted, double percentile)
    {
        int n = sorted.Count;
        if (n == 0) return 0.0;
        if (n == 1) return sorted[0];
        double rank = percentile / 100.0 * (n - 1);
        int lo = (int)Math.Floor(rank);
        int hi = (int)Math.Ceiling(rank);
        if (lo == hi) return sorted[lo];
        double fraction = rank - lo;
        return sorted[lo] + (sorted[hi] - sorted[lo]) * fraction;
    }

    private readonly record struct DiffVerdict(bool NewContent, bool Torn);

    private readonly record struct DiffProfile(
        double BlockMadThreshold,
        int SignificantDelta,
        double SignificantBlockFraction,
        double MinChangedBlockFraction,
        double TearQuietBandMad,
        double TearQuietBandSigFraction,
        double TearChangedBandMad,
        double TearChangedBandSigFraction);

    private struct FrameRecord
    {
        public double Timestamp;
        public bool IsNewContent;
        public bool IsTorn;
        public double IntervalMs;
    }
}
