using Usb3Video.Core.Analytics;

namespace Usb3Video.AnalyticsTests;

internal static class NativeResolutionSuite
{
    public static void Run(TestHarness h)
    {
        h.Section("Native resolution estimation (experimental)");
        const int n = 256;
        var options = new NativeResolutionOptions { SampleSize = n, MaxSpectra = 4 };

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            NativeResolutionReading r = new();
            for (var i = 0; i < 3; i++)
                r = analyzer.ProcessFrame(NoiseBgra(n, 100 + i), n, n, 3840, 2160);
            h.Info($"  native noise 3840x2160 -> {r.DetailLabel}");
            h.Check(r.HasEstimate, "native noise yields an estimate");
            h.Check(r.IsOutputResolution, "native noise reads as output resolution", r.DetailLabel);
            h.Equal(r.EstimatedHeight, 2160, "native output height reported");
        }

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            NativeResolutionReading r = new();
            for (var i = 0; i < 3; i++)
                r = analyzer.ProcessFrame(UpscaledNoiseBgra(n, n / 2, 200 + i), n, n, 3840, 2160);
            h.Info($"  upscaled 1080p -> 2160p -> {r.DetailLabel}");
            h.Check(r.HasEstimate, "2x upscaled frame yields an estimate");
            h.Check(!r.IsOutputResolution, "2x upscaled frame is detected as upscaled", r.DetailLabel);
            h.Equal(r.EstimatedWidth, 1920, "2x upscaled width snaps to 1920");
            h.Equal(r.EstimatedHeight, 1080, "2x upscaled height snaps to 1080");
        }

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            var baseSize = (int)Math.Round(n * 1440.0 / 2160.0);
            NativeResolutionReading r = new();
            for (var i = 0; i < 3; i++)
                r = analyzer.ProcessFrame(UpscaledNoiseBgra(n, baseSize, 300 + i), n, n, 3840, 2160);
            h.Info($"  upscaled 1440p -> 2160p -> {r.DetailLabel}");
            h.Check(r.HasEstimate, "1.5x upscaled frame yields an estimate");
            h.Check(!r.IsOutputResolution, "1.5x upscaled frame is detected as upscaled", r.DetailLabel);
            h.Equal(r.EstimatedWidth, 2560, "1.5x upscaled width snaps to 2560");
            h.Equal(r.EstimatedHeight, 1440, "1.5x upscaled height snaps to 1440");
        }

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            var baseSize = n / 3;
            NativeResolutionReading r = new();
            for (var i = 0; i < 3; i++)
                r = analyzer.ProcessFrame(UpscaledNoiseBgra(n, baseSize, 400 + i), n, n, 3840, 2160);
            h.Info($"  upscaled 720p -> 2160p -> {r.DetailLabel}");
            h.Check(r.HasEstimate, "3x upscaled frame yields an estimate");
            h.Check(!r.IsOutputResolution, "3x upscaled frame is detected as upscaled", r.DetailLabel);
            h.Equal(r.EstimatedWidth, 1280, "3x upscaled width snaps to 1280");
            h.Equal(r.EstimatedHeight, 720, "3x upscaled height snaps to 720");
        }

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            var baseSize = (int)Math.Round(n * 900.0 / 2160.0);
            NativeResolutionReading r = new();
            for (var i = 0; i < 3; i++)
                r = analyzer.ProcessFrame(UpscaledNoiseBgra(n, baseSize, 500 + i), n, n, 3840, 2160);
            h.Info($"  upscaled 900p -> 2160p -> {r.DetailLabel}");
            h.Check(r.HasEstimate, "900p upscaled frame yields an estimate");
            h.Check(!r.IsOutputResolution, "900p upscaled frame is detected as upscaled", r.DetailLabel);
            h.Equal(r.EstimatedWidth, 1600, "900p upscaled width snaps to 1600");
            h.Equal(r.EstimatedHeight, 900, "900p upscaled height snaps to 900");
        }

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            var baseSize = (int)Math.Round(n * 720.0 / 1080.0);
            NativeResolutionReading r = new();
            for (var i = 0; i < 3; i++)
                r = analyzer.ProcessFrame(UpscaledNoiseBgra(n, baseSize, 600 + i), n, n, 1920, 1080);
            h.Info($"  upscaled 720p -> 1080p -> {r.DetailLabel}");
            h.Check(r.HasEstimate, "1080p output yields an estimate");
            h.Equal(r.EstimatedWidth, 1280, "1080p output estimate width 1280");
            h.Equal(r.EstimatedHeight, 720, "1080p output estimate height 720");
        }

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            NativeResolutionReading r = new();
            for (var i = 0; i < 3; i++)
                r = analyzer.ProcessFrame(GradientBgra(n), n, n, 3840, 2160);
            h.Info($"  smooth gradient -> {r.DetailLabel}");
            h.Check(!r.HasEstimate && r.IsInsufficientDetail, "smooth gradient reports insufficient detail", r.DetailLabel);
        }

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            var black = new byte[n * n * 4];
            for (var i = 3; i < black.Length; i += 4) black[i] = 255;
            NativeResolutionReading r = new();
            for (var i = 0; i < 2; i++) r = analyzer.ProcessFrame(black, n, n, 3840, 2160);
            h.Check(!r.HasEstimate, "uniform black reports no estimate", r.DetailLabel);
        }

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            var r = analyzer.ProcessFrame(ReadOnlySpan<byte>.Empty, 0, 0, 3840, 2160);
            h.Check(!r.HasEstimate && r.IsAnalyzing, "empty frame keeps analysing state");
        }

        {
            var analyzer = new NativeResolutionAnalyzer(options);
            analyzer.ProcessFrame(NoiseBgra(n, 700), n, n, 3840, 2160);
            h.Equal(analyzer.Current.Samples, 1, "first frame counted");
            analyzer.Reset();
            h.Check(analyzer.Current.Samples == 0 && analyzer.Current.IsAnalyzing, "reset clears samples");
        }
    }

    private static byte[] NoiseBgra(int n, int seed)
    {
        var rng = new Random(seed);
        var lum = new byte[n * n];
        for (var i = 0; i < lum.Length; i++) lum[i] = (byte)rng.Next(8, 248);
        return LumaToBgra(lum);
    }

    private static byte[] GradientBgra(int n)
    {
        var lum = new byte[n * n];
        for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
                lum[y * n + x] = (byte)Math.Clamp(40 + 160 * x / (n - 1) + 30 * y / (n - 1), 0, 255);
        return LumaToBgra(lum);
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
        return LumaToBgra(dst);
    }

    private static byte[] LumaToBgra(byte[] lum)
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
