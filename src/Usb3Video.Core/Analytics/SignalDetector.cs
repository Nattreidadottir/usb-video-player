using System.Globalization;
using Usb3Video.Core.Models;

namespace Usb3Video.Core.Analytics;

/// <summary>
/// Decides whether the capture card currently delivers a usable video signal.
/// </summary>
/// <remarks>
/// <para>
/// The detector distinguishes three presence states: <see cref="SignalPresence.Initializing"/> until the first
/// usable evidence arrives, <see cref="SignalPresence.Present"/> while frames carry real picture content and
/// <see cref="SignalPresence.Absent"/> when frames stop arriving or a truly black screen persists.
/// </para>
/// <para>
/// The screen-content test is deliberately strict: a frame is considered black only when at least
/// <see cref="SignalDetectorOptions.RequiredBlackPixelFraction"/> (default 99.9%) of its sampled pixels have
/// luma at or below <see cref="SignalDetectorOptions.BlackPixelMaxLuma"/> (default 16) AND the whole-frame mean
/// luma is at or below <see cref="SignalDetectorOptions.MaxMeanLuma"/> (default 12). Dark but real scenes
/// (for example a space/Earth game loading screen with only a few bright stars, HUD text or a dim planet),
/// blue/white/grey solid screens, and black screens carrying a visible OSD label are NOT blank frames.
/// </para>
/// <para>
/// Input is tightly packed BGRA32 at the raster supplied by the presenter (production signal samples are
/// 480×270; arbitrary sizes are accepted). Only B, G and R are used. Timing comes from the supplied monotonic
/// timestamps; non-monotonic, NaN or infinite timestamps are clamped to the previous timestamp and never throw.
/// </para>
/// <para>
/// Hysteresis: black frames must persist for <see cref="SignalDetectorOptions.BlankThresholdSeconds"/> before
/// the signal becomes absent; a single clearly non-black frame restores <see cref="SignalPresence.Present"/>
/// immediately. Missing frames longer than <see cref="SignalDetectorOptions.FrameStallTimeoutSeconds"/> make
/// the signal absent regardless of earlier content.
/// </para>
/// <para>All public members are thread-safe; returned <see cref="SignalStatus"/> values are immutable snapshots.</para>
/// </remarks>
public sealed class SignalDetector : IVideoFrameObserver
{
    private const double DefaultBlankThresholdSeconds = 2.0;
    private const double DefaultFrameStallTimeoutSeconds = 2.5;
    private const double DefaultBlackPixelMaxLuma = 16.0;
    private const double DefaultRequiredBlackPixelFraction = 0.999;
    private const double DefaultMaxMeanLuma = 12.0;

    private readonly object _gate = new();
    private readonly SignalDetectorOptions _options;

    private SignalStatus _status = new();
    private SignalPresence _presence = SignalPresence.Initializing;
    private string _reason = "等待视频帧";

    private bool _hasClock;
    private double _clockOrigin;
    private double _lastTimestamp;

    private bool _hasFrame;
    private double _lastFrameTimestamp;

    private bool _blankActive;
    private double _blankStartTimestamp;
    private double _blankForSeconds;

    private double _meanLuma;
    private double _lumaStdDev;
    private double _blackPixelFraction;
    private bool _isBlankFrame;
    private long _samplesSeen;

    /// <summary>Creates a detector in the <see cref="SignalPresence.Initializing"/> state.</summary>
    public SignalDetector(SignalDetectorOptions? options = null)
    {
        var o = options ?? new SignalDetectorOptions();
        _options = new SignalDetectorOptions
        {
            BlankThresholdSeconds = Math.Clamp(
                AnalyticsMath.FiniteOr(o.BlankThresholdSeconds, DefaultBlankThresholdSeconds), 0.0, 3600.0),
            FrameStallTimeoutSeconds = Math.Clamp(
                AnalyticsMath.FiniteOr(o.FrameStallTimeoutSeconds, DefaultFrameStallTimeoutSeconds), 0.0, 3600.0),
            BlackPixelMaxLuma = Math.Clamp(
                AnalyticsMath.FiniteOr(o.BlackPixelMaxLuma, DefaultBlackPixelMaxLuma), 0.0, 255.0),
            RequiredBlackPixelFraction = Math.Clamp(
                AnalyticsMath.FiniteOr(o.RequiredBlackPixelFraction, DefaultRequiredBlackPixelFraction), 0.0, 1.0),
            MaxMeanLuma = Math.Clamp(
                AnalyticsMath.FiniteOr(o.MaxMeanLuma, DefaultMaxMeanLuma), 0.0, 255.0),
        };
    }

    /// <summary>Current immutable snapshot of the signal state.</summary>
    public SignalStatus Status
    {
        get { lock (_gate) return _status; }
    }

    /// <summary>
    /// Feeds one tightly packed BGRA32 frame. Invalid dimensions or a span shorter than width×height×4 bytes
    /// are ignored safely and the current status is returned unchanged.
    /// </summary>
    public SignalStatus ProcessFrame(ReadOnlySpan<byte> bgra, int width, int height, double timestampSeconds)
    {
        lock (_gate)
        {
            if (width <= 0 || height <= 0) return _status;
            long pixelCount64 = (long)width * height;
            if (pixelCount64 > bgra.Length / 4 || pixelCount64 > int.MaxValue) return _status;

            int pixelCount = (int)pixelCount64;
            double now = AdvanceClock(timestampSeconds);

            AnalyzeFrame(bgra, pixelCount, out double meanLuma, out double stdDev, out double blackPixelFraction, out bool isBlank);

            _samplesSeen++;
            _hasFrame = true;
            _lastFrameTimestamp = now;
            _meanLuma = meanLuma;
            _lumaStdDev = stdDev;
            _blackPixelFraction = blackPixelFraction;
            _isBlankFrame = isBlank;

            if (isBlank)
            {
                if (!_blankActive)
                {
                    _blankActive = true;
                    _blankStartTimestamp = now;
                }

                _blankForSeconds = Math.Max(0.0, now - _blankStartTimestamp);
                if (_blankForSeconds + AnalyticsMath.TimeEpsilon >= _options.BlankThresholdSeconds)
                {
                    _presence = SignalPresence.Absent;
                    _reason = "持续无信号画面（全黑）";
                }
                else if (_presence == SignalPresence.Present)
                {
                    // A brief blackout (mode switch / loading flash) does not flip an established signal immediately.
                    _reason = "检测到全黑画面，观察中";
                }
                else if (_presence == SignalPresence.Initializing)
                {
                    _reason = "检测到全黑画面，观察中";
                }
                else
                {
                    // Still absent (e.g. after a frame stall): only real non-black content may restore presence.
                    _reason = "检测到全黑画面，仍无有效信号";
                }
            }
            else
            {
                _blankActive = false;
                _blankForSeconds = 0.0;
                _presence = SignalPresence.Present;
                _reason = "检测到活动画面";
            }

            Publish(now);
            return _status;
        }
    }

    /// <summary>
    /// Advances time without a frame. Once <see cref="SignalDetectorOptions.FrameStallTimeoutSeconds"/> has
    /// elapsed since the last valid frame (or since the first observation when no frame has ever arrived), the
    /// signal becomes <see cref="SignalPresence.Absent"/> with a no-video-frame reason.
    /// </summary>
    public SignalStatus ProcessNoFrame(double timestampSeconds)
    {
        lock (_gate)
        {
            double now = AdvanceClock(timestampSeconds);

            double sinceLast = _hasFrame
                ? Math.Max(0.0, now - _lastFrameTimestamp)
                : Math.Max(0.0, now - _clockOrigin);

            if (sinceLast + AnalyticsMath.TimeEpsilon >= _options.FrameStallTimeoutSeconds)
            {
                _presence = SignalPresence.Absent;
                string timeout = _options.FrameStallTimeoutSeconds.ToString("0.##", CultureInfo.InvariantCulture);
                _reason = _hasFrame
                    ? $"超过 {timeout} 秒未收到视频帧（无视频帧）"
                    : $"初始化后超过 {timeout} 秒未收到视频帧（无视频帧）";
            }

            // Otherwise the previous presence, reason, blank timer and last-frame statistics are maintained.
            Publish(now);
            return _status;
        }
    }

    /// <summary>Forwards an observer sample to <see cref="ProcessFrame"/>.</summary>
    public void OnSampledFrame(ReadOnlySpan<byte> bgra, int width, int height, double timestampSeconds)
    {
        ProcessFrame(bgra, width, height, timestampSeconds);
    }

    /// <summary>Restores the initial <see cref="SignalPresence.Initializing"/> state and clears all history.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _status = new SignalStatus();
            _presence = SignalPresence.Initializing;
            _reason = "等待视频帧";
            _hasClock = false;
            _clockOrigin = 0.0;
            _lastTimestamp = 0.0;
            _hasFrame = false;
            _lastFrameTimestamp = 0.0;
            _blankActive = false;
            _blankStartTimestamp = 0.0;
            _blankForSeconds = 0.0;
            _meanLuma = 0.0;
            _lumaStdDev = 0.0;
            _blackPixelFraction = 0.0;
            _isBlankFrame = false;
            _samplesSeen = 0;
        }
    }

    /// <summary>Clamps the caller timestamp to the previous one; the first observation defines the clock origin.</summary>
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
            _clockOrigin = now;
            _hasClock = true;
        }

        _lastTimestamp = now;
        return now;
    }

    private void Publish(double now)
    {
        double sinceLastFrame = _hasFrame
            ? Math.Max(0.0, now - _lastFrameTimestamp)
            : Math.Max(0.0, now - _clockOrigin);

        _status = new SignalStatus
        {
            Presence = _presence,
            Reason = _reason,
            BlankForSeconds = _blankActive ? _blankForSeconds : 0.0,
            SecondsSinceLastFrame = sinceLastFrame,
            MeanLuma = _meanLuma,
            LumaStdDev = _lumaStdDev,
            BlackPixelFraction = _blackPixelFraction,
            IsBlankFrame = _isBlankFrame,
            SamplesSeen = _samplesSeen,
            TimestampSeconds = now,
        };
    }

    private void AnalyzeFrame(ReadOnlySpan<byte> bgra, int pixelCount, out double meanLuma, out double stdDev,
        out double blackPixelFraction, out bool isBlank)
    {
        int blackPixels = 0;
        long lumaSum = 0;
        long lumaSquareSum = 0;
        double blackLumaLimit = _options.BlackPixelMaxLuma;

        for (int p = 0, i = 0; p < pixelCount; p++, i += 4)
        {
            int b = bgra[i];
            int g = bgra[i + 1];
            int r = bgra[i + 2];
            int y = (29 * r + 150 * g + 77 * b + 128) >> 8;
            lumaSum += y;
            lumaSquareSum += (long)y * y;
            if (y <= blackLumaLimit) blackPixels++;
        }

        meanLuma = lumaSum / (double)pixelCount;
        double variance = lumaSquareSum / (double)pixelCount - meanLuma * meanLuma;
        stdDev = variance > 0.0 ? Math.Sqrt(variance) : 0.0;
        blackPixelFraction = blackPixels / (double)pixelCount;

        // Strict true-black criterion: almost every pixel must be at or below the black luma ceiling, and the
        // whole-frame mean must stay dark. Dark pictures with real detail (stars, dim planet, HUD) fail the
        // near-total black-pixel coverage test; blue/white/grey solid screens fail the luma ceiling.
        isBlank = blackPixelFraction + 1e-12 >= _options.RequiredBlackPixelFraction
            && meanLuma <= _options.MaxMeanLuma + 1e-12;
    }
}
