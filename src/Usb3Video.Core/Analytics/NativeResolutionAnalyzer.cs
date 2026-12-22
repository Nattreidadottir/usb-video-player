namespace Usb3Video.Core.Analytics;

public sealed record NativeResolutionOptions
{
    /// <summary>Analysis raster size (square, resampled from the native-pixel centre crop).</summary>
    public int SampleSize { get; init; } = 512;

    /// <summary>Number of recent valid frame error curves averaged together.</summary>
    public int MaxSpectra { get; init; } = 8;

    /// <summary>Below this normalized reconstruction error at the lowest candidate the scene is too smooth to judge.</summary>
    public double MinDetailError { get; init; } = 0.06;

    /// <summary>Candidate i counts as a significant drop when error[i] &lt;= error[i-1] * this.</summary>
    public double PreviousDropRatio { get; init; } = 0.85;

    /// <summary>Plateau when the improvement to the next candidate is below this fraction of error[i].</summary>
    public double PlateauRatio { get; init; } = 0.20;
}

/// <summary>
/// Experimental estimate of the internal (native) rendering resolution of a captured game image.
/// The analyser takes a centre crop at native output pixel pitch, downsamples it to each candidate
/// internal resolution with an area filter, upsamples it back with bilinear filtering, and measures
/// the normalized reconstruction error. Below the true internal resolution the error falls sharply;
/// once the candidate reaches it the error plateaus (upscaled content lies in a lower-resolution
/// subspace). Native content keeps improving up to the output resolution.
/// Limitations: temporal reconstruction (TAAU / FSR / DLSS), checkerboard rendering and soft
/// native images can hide or blur this elbow, so the result is an "effective resolution" estimate,
/// not a ground-truth internal render target readout.
/// </summary>
public sealed class NativeResolutionAnalyzer
{
    private static readonly int[] CommonHeights = { 360, 480, 540, 576, 720, 768, 800, 900, 1050, 1080, 1260, 1440, 1620, 1800, 2160 };

    private readonly NativeResolutionOptions _options;
    private readonly int _n;
    private readonly double[] _luma;
    private double[] _ring;
    private int _curveLength;
    private int _ringCount;
    private int _ringIndex;
    private int _invalidFrames;
    private int _totalFrames;
    private int _lastOutputWidth;
    private int _lastOutputHeight;
    private NativeResolutionReading _current;

    public NativeResolutionAnalyzer(NativeResolutionOptions? options = null)
    {
        _options = options ?? new NativeResolutionOptions();
        _n = Math.Clamp(_options.SampleSize, 32, 1024);
        _luma = new double[_n * _n];
        _ring = Array.Empty<double>();
        _current = new NativeResolutionReading { IsAnalyzing = true, StateLabel = "分析中…" };
    }

    public NativeResolutionOptions Options => _options;
    public NativeResolutionReading Current => _current;

    public void Reset()
    {
        _ringCount = 0;
        _ringIndex = 0;
        _invalidFrames = 0;
        _totalFrames = 0;
        _ring = Array.Empty<double>();
        _curveLength = 0;
        _current = new NativeResolutionReading { IsAnalyzing = true, StateLabel = "分析中…" };
    }

    /// <summary>Adds one BGRA frame (resampled to the analysis raster) and returns the updated rolling estimate.</summary>
    public NativeResolutionReading ProcessFrame(ReadOnlySpan<byte> bgra, int width, int height, int outputWidth, int outputHeight)
    {
        if (width <= 0 || height <= 0 || outputWidth <= 0 || outputHeight <= 0 || bgra.Length < width * height * 4)
            return _current;

        if (outputWidth != _lastOutputWidth || outputHeight != _lastOutputHeight)
        {
            _ringCount = 0;
            _ringIndex = 0;
            _invalidFrames = 0;
            _lastOutputWidth = outputWidth;
            _lastOutputHeight = outputHeight;
        }
        _totalFrames++;

        ExtractLuma(bgra, width, height);
        var candidates = BuildCandidates(outputHeight);
        var m = candidates.Length;
        var errors = new double[m];
        for (var i = 0; i < m; i++)
            errors[i] = ReconstructionError(_luma, _n, candidates[i] / (double)outputHeight);

        // Smooth / low-detail scenes cannot be judged.
        if (errors[0] < _options.MinDetailError)
        {
            _invalidFrames++;
            if (_validFramesAvailable == 0 && _invalidFrames >= 2)
            {
                _current = new NativeResolutionReading
                {
                    IsAnalyzing = false,
                    HasEstimate = false,
                    IsInsufficientDetail = true,
                    OutputWidth = outputWidth,
                    OutputHeight = outputHeight,
                    Samples = 0,
                    StateLabel = "细节不足",
                };
            }
            else if (_validFramesAvailable == 0)
            {
                _current = new NativeResolutionReading
                {
                    IsAnalyzing = true,
                    OutputWidth = outputWidth,
                    OutputHeight = outputHeight,
                    Samples = 0,
                    StateLabel = "分析中…",
                };
            }
            return _current;
        }

        if (_ring.Length != Math.Max(1, _options.MaxSpectra) * m)
        {
            _ringCount = 0;
            _ringIndex = 0;
            _ring = new double[Math.Max(1, _options.MaxSpectra) * m];
            _curveLength = m;
        }

        Array.Copy(errors, 0, _ring, _ringIndex * m, m);
        _ringIndex = (_ringIndex + 1) % Math.Max(1, _options.MaxSpectra);
        if (_ringCount < Math.Max(1, _options.MaxSpectra)) _ringCount++;

        var avg = new double[m];
        for (var s = 0; s < _ringCount; s++)
        {
            var off = s * m;
            for (var i = 0; i < m; i++) avg[i] += _ring[off + i];
        }
        for (var i = 0; i < m; i++) avg[i] /= _ringCount;

        _current = BuildReading(avg, candidates, outputWidth, outputHeight);
        return _current;
    }

    private int _validFramesAvailable => _ringCount;

    private static int[] BuildCandidates(int outputHeight)
    {
        var list = new List<int>();
        foreach (var h in CommonHeights)
        {
            if (h < outputHeight) list.Add(h);
        }
        if (list.Count == 0 || list[^1] != outputHeight) list.Add(outputHeight);
        return list.ToArray();
    }

    private NativeResolutionReading BuildReading(double[] err, int[] candidates, int outputWidth, int outputHeight)
    {
        var m = candidates.Length;
        var chosen = -1;
        for (var i = 1; i < m - 1; i++)
        {
            var prevDrop = err[i] <= err[i - 1] * _options.PreviousDropRatio;
            var nextPlateau = (err[i] - err[i + 1]) / Math.Max(err[i], 1e-9) < _options.PlateauRatio;
            if (prevDrop && nextPlateau)
            {
                chosen = i;
                break;
            }
        }

        var samples = _ringCount;
        double confidence;
        int estW, estH;
        bool isOutput;
        if (chosen < 0)
        {
            // No elbow before the output resolution: the image keeps improving all the way.
            isOutput = true;
            estW = outputWidth;
            estH = outputHeight;
            var beforeLast = err[m - 2];
            confidence = Math.Clamp(0.38 + 0.42 * Math.Min(1.0, beforeLast / 0.55), 0.25, 0.85);
            confidence *= Math.Min(1.0, 0.55 + samples * 0.075);
        }
        else
        {
            isOutput = false;
            estH = candidates[chosen];
            estW = WidthForHeight(estH, outputWidth, outputHeight);
            var beforeDrop = (err[chosen - 1] - err[chosen]) / Math.Max(err[chosen - 1], 1e-9);
            var plateauSlope = (err[chosen] - err[chosen + 1]) / Math.Max(err[chosen], 1e-9);
            confidence = 0.45 + 0.35 * Math.Min(1.0, beforeDrop / 0.30) + 0.20 * (1.0 - Math.Min(1.0, plateauSlope / 0.15));
            confidence = Math.Clamp(confidence * Math.Min(1.0, 0.55 + samples * 0.075), 0.2, 0.95);
        }

        var label = isOutput
            ? $"{outputWidth}×{outputHeight}（未见明显缩放）"
            : $"≈ {estW}×{estH}";
        return new NativeResolutionReading
        {
            IsAnalyzing = false,
            HasEstimate = true,
            IsInsufficientDetail = false,
            IsOutputResolution = isOutput,
            OutputWidth = outputWidth,
            OutputHeight = outputHeight,
            EstimatedWidth = estW,
            EstimatedHeight = estH,
            Ratio = estH / (double)outputHeight,
            Confidence = confidence,
            Samples = samples,
            StateLabel = label,
            DetailFraction = err[0],
            CandidateErrors = err,
        };
    }

    private void ExtractLuma(ReadOnlySpan<byte> bgra, int width, int height)
    {
        var n = _n;
        for (var y = 0; y < n; y++)
        {
            var sy = (int)((long)y * height / n);
            var row = sy * width * 4;
            var dst = y * n;
            for (var x = 0; x < n; x++)
            {
                var sx = (int)((long)x * width / n);
                var o = row + sx * 4;
                _luma[dst + x] = (29 * bgra[o + 2] + 150 * bgra[o + 1] + 77 * bgra[o] + 128) >> 8;
            }
        }
    }

    private static double ReconstructionError(double[] lum, int n, double ratio)
    {
        var m = Math.Clamp((int)Math.Round(n * ratio), 2, n);
        if (m >= n) return 0;
        var small = new double[m * m];
        var scale = n / (double)m;
        var smallMean = 0.0;
        for (var y = 0; y < m; y++)
        {
            var sy0 = y * scale;
            var sy1 = (y + 1) * scale;
            var iy0 = Math.Max(0, (int)Math.Floor(sy0));
            var iy1 = Math.Min(n - 1, (int)Math.Ceiling(sy1) - 1);
            for (var x = 0; x < m; x++)
            {
                var sx0 = x * scale;
                var sx1 = (x + 1) * scale;
                var ix0 = Math.Max(0, (int)Math.Floor(sx0));
                var ix1 = Math.Min(n - 1, (int)Math.Ceiling(sx1) - 1);
                var sum = 0.0;
                var wsum = 0.0;
                for (var yy = iy0; yy <= iy1; yy++)
                {
                    var wy = Math.Min(sy1, yy + 1) - Math.Max(sy0, yy);
                    if (wy <= 0) continue;
                    var row = yy * n;
                    for (var xx = ix0; xx <= ix1; xx++)
                    {
                        var wx = Math.Min(sx1, xx + 1) - Math.Max(sx0, xx);
                        if (wx <= 0) continue;
                        var w = wx * wy;
                        sum += lum[row + xx] * w;
                        wsum += w;
                    }
                }
                var v = sum / Math.Max(1e-9, wsum);
                small[y * m + x] = v;
                smallMean += v;
            }
        }
        smallMean /= m * m;

        double mean = 0;
        for (var i = 0; i < lum.Length; i++) mean += lum[i];
        mean /= lum.Length;

        double mse = 0, variance = 0;
        for (var y = 0; y < n; y++)
        {
            var fy = (y + 0.5) * m / n - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(fy), 0, m - 1);
            var y1 = Math.Min(m - 1, y0 + 1);
            var wy = Math.Clamp(fy - y0, 0, 1);
            var row = y * n;
            for (var x = 0; x < n; x++)
            {
                var fx = (x + 0.5) * m / n - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(fx), 0, m - 1);
                var x1 = Math.Min(m - 1, x0 + 1);
                var wx = Math.Clamp(fx - x0, 0, 1);
                var a = small[y0 * m + x0] * (1 - wx) + small[y0 * m + x1] * wx;
                var b = small[y1 * m + x0] * (1 - wx) + small[y1 * m + x1] * wx;
                var up = a * (1 - wy) + b * wy;
                var src = lum[row + x];
                var d = src - up;
                mse += d * d;
                var dv = src - mean;
                variance += dv * dv;
            }
        }
        return variance <= 1e-9 ? 0 : Math.Sqrt(mse / variance);
    }

    private static int WidthForHeight(int height, int outputWidth, int outputHeight)
    {
        var aspect = outputWidth / (double)outputHeight;
        if (Math.Abs(aspect - 16.0 / 9.0) < 0.01)
        {
            switch (height)
            {
                case 360: return 640;
                case 480: return 854;
                case 540: return 960;
                case 576: return 1024;
                case 720: return 1280;
                case 768: return 1366;
                case 800: return 1280;
                case 900: return 1600;
                case 1050: return 1680;
                case 1080: return 1920;
                case 1260: return 2240;
                case 1440: return 2560;
                case 1620: return 2880;
                case 1800: return 3200;
                case 2160: return 3840;
            }
        }
        return (int)Math.Round(height * aspect / 2.0) * 2;
    }
}

/// <summary>Result of the experimental native-resolution estimate.</summary>
public sealed record NativeResolutionReading
{
    public bool IsAnalyzing { get; init; }
    public bool HasEstimate { get; init; }
    public bool IsInsufficientDetail { get; init; }
    public bool IsOutputResolution { get; init; }
    public int OutputWidth { get; init; }
    public int OutputHeight { get; init; }
    public int EstimatedWidth { get; init; }
    public int EstimatedHeight { get; init; }
    public double Ratio { get; init; }
    public double Confidence { get; init; }
    public double DetailFraction { get; init; }
    public int Samples { get; init; }
    public string StateLabel { get; init; } = "分析中…";
    public double[]? CandidateErrors { get; init; }

    public string EstimateLabel => HasEstimate
        ? (IsOutputResolution ? $"{EstimatedWidth}×{EstimatedHeight}" : $"≈ {EstimatedWidth}×{EstimatedHeight}")
        : (IsInsufficientDetail ? "细节不足" : "分析中…");

    public string ConfidenceLabel => !HasEstimate
        ? "—"
        : Confidence >= 0.7 ? "高" : Confidence >= 0.45 ? "中" : "低";

    public string DetailLabel
    {
        get
        {
            if (!HasEstimate) return StateLabel;
            var basis = IsOutputResolution ? "未见明显缩放" : "估计值";
            return $"{EstimateLabel}（{basis}，置信度 {ConfidenceLabel}，{Samples} 帧）";
        }
    }
}
