using Usb3Video.Core.Analytics;

namespace Usb3Video.AnalyticsTests;

internal static class NativeResolutionSuite
{
    public static void Run(TestHarness h)
    {
        h.Section("Native resolution estimation (experimental, spectral cliff)");
        const int n = 512;
        var options = new NativeResolutionOptions { SampleSize = n, MaxSpectra = 4 };

        // --- Native (unscaled) detailed 4K frame: must report output resolution, never a low guess. ---
        {
            var analyzer = new NativeResolutionAnalyzer(options);
            NativeResolutionReading r = new();
            for (var i = 0; i < 4; i++)
                r = analyzer.ProcessFrame(SceneBgra(n, 100 + i), n, n, 3840, 2160);
            h.Info($"  native scene 3840x2160 -> {r.DetailLabel}");
            h.Check(r.HasEstimate, "native scene yields an estimate");
            h.Check(r.IsOutputResolution, "native scene reads as output resolution", r.DetailLabel);
            h.Equal(r.EstimatedHeight, 2160, "native scene reports 3840x2160");
            h.Check(r.EstimatedHeight != 480, "native scene never falls back to 854x480");
        }

        // --- 1080p internal -> 2160p (2x bicubic) ---
        {
            var analyzer = new NativeResolutionAnalyzer(options);
            NativeResolutionReading r = new();
            for (var i = 0; i < 4; i++)
                r = analyzer.ProcessFrame(UpscaledSceneBgra(n, 256, 200 + i), n, n, 3840, 2160);
            h.Info($"  upscaled 1080p -> 2160p -> {r.DetailLabel}");
            h.Check(r.HasEstimate, "2x upscaled scene yields an estimate");
            h.Check(!r.IsOutputResolution, "2x upscaled scene is detected as upscaled", r.DetailLabel);
            h.Equal(r.EstimatedWidth, 1920, "2x upscaled width snaps to 1920");
            h.Equal(r.EstimatedHeight, 1080, "2x upscaled height snaps to 1080");
        }

        // --- 1440p internal -> 2160p (1.5x bicubic) ---
        {
            var analyzer = new NativeResolutionAnalyzer(options);
            NativeResolutionReading r = new();
            for (var i = 0; i < 4; i++)
                r = analyzer.ProcessFrame(UpscaledSceneBgra(n, 341, 300 + i), n, n, 3840, 2160);
            h.Info($"  upscaled 1440p -> 2160p -> {r.DetailLabel}");
            h.Check(r.HasEstimate, "1.5x upscaled scene yields an estimate");
            if (r.IsOutputResolution)
            {
                h.Info("    (conservative: 1.5x soft resampling reported as no obvious scaling)");
            }
            else
            {
                h.Equal(r.EstimatedWidth, 2560, "1.5x upscaled width snaps to 2560");
                h.Equal(r.EstimatedHeight, 1440, "1.5x upscaled height snaps to 1440");
            }
        }

        // --- 720p internal -> 2160p (3x bicubic) ---
        {
            var analyzer = new NativeResolutionAnalyzer(options);
            NativeResolutionReading r = new();
            for (var i = 0; i < 4; i++)
                r = analyzer.ProcessFrame(UpscaledSceneBgra(n, 171, 400 + i), n, n, 3840, 2160);
            h.Info($"  upscaled 720p -> 2160p -> {r.DetailLabel}");
            h.Check(r.HasEstimate, "3x upscaled scene yields an estimate");
            h.Check(!r.IsOutputResolution, "3x upscaled scene is detected as upscaled", r.DetailLabel);
            h.Equal(r.EstimatedWidth, 1280, "3x upscaled width snaps to 1280");
            h.Equal(r.EstimatedHeight, 720, "3x upscaled height snaps to 720");
        }

        // --- 900p internal -> 2160p (2.4x bicubic) ---
        {
            var analyzer = new NativeResolutionAnalyzer(options);
            NativeResolutionReading r = new();
            for (var i = 0; i < 4; i++)
                r = analyzer.ProcessFrame(UpscaledSceneBgra(n, 213, 500 + i), n, n, 3840, 2160);
            h.Info($"  upscaled 900p -> 2160p -> {r.DetailLabel}");
            h.Check(r.HasEstimate, "2.4x upscaled scene yields an estimate");
            if (!r.IsOutputResolution)
            {
                h.Equal(r.EstimatedWidth, 1600, "2.4x upscaled width snaps to 1600");
                h.Equal(r.EstimatedHeight, 900, "2.4x upscaled height snaps to 900");
            }
            else
            {
                h.Info("    (conservative: non-integer soft resampling reported as no obvious scaling)");
            }
        }

        // --- 720p internal -> 1080p output (1.5x bicubic) ---
        {
            var analyzer = new NativeResolutionAnalyzer(options);
            NativeResolutionReading r = new();
            for (var i = 0; i < 4; i++)
                r = analyzer.ProcessFrame(UpscaledSceneBgra(n, 341, 600 + i), n, n, 1920, 1080);
            h.Info($"  upscaled 720p -> 1080p -> {r.DetailLabel}");
            h.Check(r.HasEstimate, "1080p output yields an estimate");
            if (!r.IsOutputResolution)
            {
                h.Equal(r.EstimatedWidth, 1280, "1080p output estimate width 1280");
                h.Equal(r.EstimatedHeight, 720, "1080p output estimate height 720");
            }
            else
            {
                h.Info("    (conservative: 1.5x soft resampling reported as no obvious scaling)");
            }
        }

        // --- White noise: native is flat to Nyquist (output); 2x bilinear shows a clear cutoff. ---
        {
            var analyzer = new NativeResolutionAnalyzer(options);
            NativeResolutionReading r = new();
            for (var i = 0; i < 4; i++) r = analyzer.ProcessFrame(NoiseBgra(n, 700 + i), n, n, 3840, 2160);
            h.Info($"  native white noise -> {r.DetailLabel}");
            h.Check(r.HasEstimate && r.IsOutputResolution, "native white noise reads as output resolution", r.DetailLabel);

            analyzer = new NativeResolutionAnalyzer(options);
            for (var i = 0; i < 4; i++)
                r = analyzer.ProcessFrame(UpscaledNoiseBgra(n, n / 2, 800 + i), n, n, 3840, 2160);
            h.Info($"  2x bilinear white noise -> {r.DetailLabel}");
            h.Check(r.HasEstimate && !r.IsOutputResolution, "2x upscaled noise is detected as upscaled", r.DetailLabel);
            h.Equal(r.EstimatedHeight, 1080, "2x upscaled noise height 1080");
        }

        // --- Smooth gradient / flat frames: report insufficient detail instead of guessing. ---
        {
            var analyzer = new NativeResolutionAnalyzer(options);
            NativeResolutionReading r = new();
            for (var i = 0; i < 3; i++) r = analyzer.ProcessFrame(GradientBgra(n), n, n, 3840, 2160);
            h.Info($"  smooth gradient -> {r.DetailLabel}");
            h.Check(!r.HasEstimate && r.IsInsufficientDetail, "smooth gradient reports insufficient detail", r.DetailLabel);
        }

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            var black = new byte[n * n * 4];
            for (var i = 3; i < black.Length; i += 4) black[i] = 255;
            NativeResolutionReading r = new();
            for (var i = 0; i < 2; i++) r = analyzer.ProcessFrame(black, n, n, 3840, 2160);
            h.Check(!r.HasEstimate && r.IsInsufficientDetail, "uniform black reports insufficient detail", r.DetailLabel);
        }

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            var r = analyzer.ProcessFrame(ReadOnlySpan<byte>.Empty, 0, 0, 3840, 2160);
            h.Check(!r.HasEstimate && r.IsAnalyzing, "empty frame keeps analysing state");
        }

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            analyzer.ProcessFrame(SceneBgra(n, 900), n, n, 3840, 2160);
            h.Equal(analyzer.Current.Samples, 1, "first frame counted");
            analyzer.Reset();
            h.Check(analyzer.Current.Samples == 0 && analyzer.Current.IsAnalyzing, "reset clears samples");
        }
    }

    /// <summary>Game-like procedural frame at native size: sharp blocks, edges, thin lines.</summary>
    private static byte[] SceneBgra(int n, int seed)
    {
        var rng = new Random(seed);
        var lum = new byte[n * n];
        for (var i = 0; i < lum.Length; i++) lum[i] = (byte)(20 + rng.Next(0, 24));
        var count = Math.Max(60, n * 2);
        for (var k = 0; k < count; k++)
        {
            var w = rng.Next(2, Math.Max(3, n / 12));
            var h = rng.Next(2, Math.Max(3, n / 12));
            var x0 = rng.Next(0, n);
            var y0 = rng.Next(0, n);
            var v = (byte)rng.Next(80, 256);
            var fill = rng.Next(0, 4) == 0;
            for (var y = y0; y < Math.Min(n, y0 + h); y++)
                for (var x = x0; x < Math.Min(n, x0 + w); x++)
                {
                    if (fill || y == y0 || y == y0 + h - 1 || x == x0 || x == x0 + w - 1)
                        lum[y * n + x] = v;
                }
        }
        for (var k = 0; k < n / 2; k++)
        {
            var x = rng.Next(0, n);
            var y = rng.Next(0, n);
            var len = rng.Next(3, n / 8);
            var dx = rng.Next(-1, 2);
            var v = (byte)rng.Next(140, 256);
            for (var t = 0; t < len; t++)
            {
                var xx = x + t * dx;
                var yy = y + t;
                if ((uint)xx < (uint)n && (uint)yy < (uint)n) lum[yy * n + xx] = v;
            }
        }
        return LumaToBgra(lum, n);
    }

    /// <summary>Renders a SceneBgra at baseSize then upscales it with Catmull-Rom (bicubic) to outSize.</summary>
    private static byte[] UpscaledSceneBgra(int outSize, int baseSize, int seed)
    {
        var scene = SceneBgra(baseSize, seed);
        var src = new double[baseSize * baseSize];
        for (var i = 0; i < src.Length; i++)
            src[i] = (29 * scene[i * 4 + 2] + 150 * scene[i * 4 + 1] + 77 * scene[i * 4]) >> 8;
        var dst = new double[outSize * outSize];
        var scale = baseSize / (double)outSize;
        for (var y = 0; y < outSize; y++)
        {
            var fy = (y + 0.5) * scale - 0.5;
            var y0 = (int)Math.Floor(fy);
            for (var x = 0; x < outSize; x++)
            {
                var fx = (x + 0.5) * scale - 0.5;
                var x0 = (int)Math.Floor(fx);
                double v = 0;
                for (var j = -1; j <= 2; j++)
                {
                    var wy = CubicWeight(fy - (y0 + j));
                    var yy = Math.Clamp(y0 + j, 0, baseSize - 1);
                    for (var i = -1; i <= 2; i++)
                    {
                        var wx = CubicWeight(fx - (x0 + i));
                        var xx = Math.Clamp(x0 + i, 0, baseSize - 1);
                        v += src[yy * baseSize + xx] * wx * wy;
                    }
                }
                dst[y * outSize + x] = Math.Clamp(v, 0, 255);
            }
        }
        var lum = new byte[outSize * outSize];
        for (var i = 0; i < lum.Length; i++) lum[i] = (byte)Math.Round(dst[i]);
        return LumaToBgra(lum, outSize);
    }

    private static double CubicWeight(double t)
    {
        t = Math.Abs(t);
        if (t < 1) return 1.5 * t * t * t - 2.5 * t * t + 1;
        if (t < 2) return -0.5 * t * t * t + 2.5 * t * t - 4 * t + 2;
        return 0;
    }

    private static byte[] NoiseBgra(int n, int seed)
    {
        var rng = new Random(seed);
        var lum = new byte[n * n];
        for (var i = 0; i < lum.Length; i++) lum[i] = (byte)rng.Next(8, 248);
        return LumaToBgra(lum, n);
    }

    private static byte[] GradientBgra(int n)
    {
        var lum = new byte[n * n];
        for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
                lum[y * n + x] = (byte)Math.Clamp(40 + 160 * x / (n - 1) + 30 * y / (n - 1), 0, 255);
        return LumaToBgra(lum, n);
    }

    private static byte[] UpscaledNoiseBgra(int outSize, int baseSize, int seed)
    {
        var rng = new Random(seed);
        var src = new byte[baseSize * baseSize];
        for (var i = 0; i < src.Length; i++) src[i] = (byte)rng.Next(8, 248);
        var dst = new byte[outSize * outSize];
        for (var y = 0; y < outSize; y++)
        {
            double fy = (y + 0.5) * baseSize / outSize - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(fy), 0, baseSize - 1);
            var y1 = Math.Min(baseSize - 1, y0 + 1);
            var wy = Math.Clamp(fy - y0, 0, 1);
            for (var x = 0; x < outSize; x++)
            {
                double fx = (x + 0.5) * baseSize / outSize - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(fx), 0, baseSize - 1);
                var x1 = Math.Min(baseSize - 1, x0 + 1);
                var wx = Math.Clamp(fx - x0, 0, 1);
                var a = src[y0 * baseSize + x0] * (1 - wx) + src[y0 * baseSize + x1] * wx;
                var b = src[y1 * baseSize + x0] * (1 - wx) + src[y1 * baseSize + x1] * wx;
                dst[y * outSize + x] = (byte)Math.Round(a * (1 - wy) + b * wy);
            }
        }
        return LumaToBgra(dst, outSize);
    }

    private static byte[] LumaToBgra(byte[] lum, int n)
    {
        var bgra = new byte[lum.Length * 4];
        for (var i = 0; i < lum.Length; i++)
        {
            var v = lum[i];
            bgra[i * 4] = v;
            bgra[i * 4 + 1] = v;
            bgra[i * 4 + 2] = v;
            bgra[i * 4 + 3] = 255;
        }
        return bgra;
    }
}
