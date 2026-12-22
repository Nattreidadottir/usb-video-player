using System.Globalization;
using Usb3Video.Core.Models;

namespace Usb3Video.Core.Services;

/// <summary>Deterministic format selection and navigation helpers shared by menu and startup logic.</summary>
public static class ModeSelection
{
    public static CaptureMode? Resolve(AppSettings settings, IReadOnlyList<CaptureMode> modes)
    {
        if (modes.Count == 0) return null;
        var modeKey = settings.Video.ModeKey;
        if (!string.IsNullOrWhiteSpace(modeKey))
        {
            var match = modes.FirstOrDefault(m => string.Equals(m.Key, modeKey, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return ChooseRecommended(modes);
    }

    /// <summary>
    /// Sensible default: 16:9 if the card offers it, highest pixel resolution, frame rate closest to 60
    /// (preferring values not above 60), then the most bandwidth-friendly format (MJPEG first).
    /// For the connected USB3 Video card this resolves to 3840×2160 · 60 fps · MJPEG.
    /// </summary>
    public static CaptureMode ChooseRecommended(IReadOnlyList<CaptureMode> modes)
    {
        if (modes.Count == 0) throw new ArgumentException("At least one mode is required.", nameof(modes));

        var pool = modes.ToList();
        var widescreen = pool.Where(m => Math.Abs(m.DisplayAspect - 16d / 9d) < 0.035).ToList();
        if (widescreen.Count > 0) pool = widescreen;

        var maxArea = pool.Max(m => (long)m.Width * m.Height);
        var topResolution = pool.Where(m => (long)m.Width * m.Height == maxArea).ToList();

        var notAbove60 = topResolution.Where(m => m.FrameRate <= 60.5).ToList();
        double targetFps;
        List<CaptureMode> fpsPool;
        if (notAbove60.Count > 0)
        {
            targetFps = notAbove60.Max(m => m.FrameRate);
            fpsPool = notAbove60.Where(m => Math.Abs(m.FrameRate - targetFps) < 0.02).ToList();
        }
        else
        {
            targetFps = topResolution.Min(m => m.FrameRate);
            fpsPool = topResolution.Where(m => Math.Abs(m.FrameRate - targetFps) < 0.02).ToList();
        }

        return fpsPool
            .OrderByDescending(m => FormatPriority(m.Format))
            .ThenBy(m => m.NativeIndex)
            .First();
    }

    public static int FormatPriority(VideoFormatKind format) => format switch
    {
        VideoFormatKind.Mjpeg => 60,
        VideoFormatKind.Nv12 => 50,
        VideoFormatKind.H264 => 55,
        VideoFormatKind.Hevc => 54,
        VideoFormatKind.Yuy2 => 30,
        VideoFormatKind.Rgb24 => 20,
        VideoFormatKind.Rgb32 => 15,
        _ => 5,
    };

    public static IReadOnlyList<CaptureMode> FilterFormats(IReadOnlyList<CaptureMode> modes, int width, int height) =>
        modes.Where(m => m.Width == width && m.Height == height).ToList();

    public static IReadOnlyList<CaptureMode> FilterFrameRates(IReadOnlyList<CaptureMode> modes, int width, int height, VideoFormatKind format) =>
        modes.Where(m => m.Width == width && m.Height == height && m.Format == format).ToList();

    public static CaptureMode? WithResolution(IReadOnlyList<CaptureMode> modes, CaptureMode current, int width, int height)
    {
        var candidates = modes.Where(m => m.Width == width && m.Height == height).ToList();
        if (candidates.Count == 0) return null;

        var sameFormat = candidates.Where(m => m.Format == current.Format).ToList();
        if (sameFormat.Count > 0)
        {
            var sameFps = sameFormat.FirstOrDefault(m => m.FrameRateDifference(current.FrameRate) < 0.02);
            if (sameFps is not null) return sameFps;
            return sameFormat.OrderBy(m => m.FrameRateDifference(current.FrameRate)).ThenByDescending(m => m.FrameRate).First();
        }

        // Keep the frame rate if possible, otherwise prefer the highest frame rate <= 60.
        var sameRate = candidates.Where(m => m.FrameRateDifference(current.FrameRate) < 0.02).ToList();
        if (sameRate.Count > 0)
            return sameRate.OrderByDescending(m => FormatPriority(m.Format)).First();

        var atMost60 = candidates.Where(m => m.FrameRate <= 60.5).ToList();
        var fpsPool = atMost60.Count > 0 ? atMost60 : candidates;
        var target = atMost60.Count > 0 ? atMost60.Max(m => m.FrameRate) : candidates.Min(m => m.FrameRate);
        return fpsPool
            .Where(m => Math.Abs(m.FrameRate - target) < 0.02)
            .OrderByDescending(m => FormatPriority(m.Format))
            .First();
    }

    public static CaptureMode? WithFrameRate(IReadOnlyList<CaptureMode> modes, CaptureMode current, int numerator, int denominator)
    {
        var targetFps = denominator > 0 ? numerator / (double)denominator : 0;
        var candidates = modes
            .Where(m => m.Width == current.Width && m.Height == current.Height && m.Format == current.Format)
            .ToList();
        if (candidates.Count == 0) return null;
        return candidates
            .OrderBy(m => m.FrameRateDifference(targetFps))
            .ThenBy(m => m.NativeIndex)
            .First();
    }

    public static CaptureMode? WithFormat(IReadOnlyList<CaptureMode> modes, CaptureMode current, VideoFormatKind format)
    {
        var candidates = modes
            .Where(m => m.Width == current.Width && m.Height == current.Height && m.Format == format)
            .ToList();
        if (candidates.Count == 0) return null;
        return candidates
            .OrderBy(m => m.FrameRateDifference(current.FrameRate))
            .ThenByDescending(m => m.FrameRate)
            .First();
    }

    public static string FormatFps(int numerator, int denominator)
    {
        var fps = denominator > 0 ? numerator / (double)denominator : 0;
        return fps.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
