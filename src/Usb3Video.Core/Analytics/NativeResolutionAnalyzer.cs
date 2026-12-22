namespace Usb3Video.Core.Analytics;

public sealed record NativeResolutionOptions
{
    /// <summary>Mosaic raster size fed by the presenter (2x2 tiles of SampleSize/2 native pixels).</summary>
    public int SampleSize { get; init; } = 512;

    /// <summary>Number of recent frame spectra averaged before estimating.</summary>
    public int MaxSpectra { get; init; } = 8;

    /// <summary>
    /// A spectral cliff is accepted when the steepest local roll-off is at least this steep
    /// (dB per 0.1 normalised frequency). Native / smoothly filtered content stays above it.
    /// </summary>
    public double CliffSlopeThreshold { get; init; } = -5.0;

    /// <summary>Deviation (dB) below the extrapolated low-frequency trend that marks the cliff onset.</summary>
    public double OnsetDeviationDb { get; init; } = -2.0;

    /// <summary>Frames with a luma standard deviation below this are treated as flat / no detail.</summary>
    public double MinLumaStdDev { get; init; } = 2.5;

    /// <summary>Scenes whose high bands sit this far below the low bands are too smooth to judge.</summary>
    public double MinSpectralContrastDb { get; init; } = 9.0;
}

/// <summary>
/// Experimental estimate of the internal (native) rendering resolution of a captured game image.
///
/// Method (spectral cliff detection):
///  1. The presenter supplies a 2x2 mosaic of 256x256 native-pixel tiles taken 1:1 from the source
///     frame (independent of the player window size).
///  2. For each tile the Hann-windowed 1D power spectrum is averaged over rows and columns, then
///     folded into 40 log-power bands (0.025 normalised-frequency steps, 0..1 = Nyquist). Spectra of
///     the four tiles and of the last <see cref="NativeResolutionOptions.MaxSpectra"/> frames are averaged.
///  3. Content rendered at a lower internal height H and scaled to the output height has no real
///     detail above f = H / outputHeight; its log spectrum rolls off sharply there. Native content
///     (or content softened by reconstruction filters) decays smoothly. The detector finds the
///     steepest roll-off; if it is clearly steeper than any native spectrum (CliffSlopeThreshold),
///     it locates where the spectrum first falls below the extrapolated low-frequency trend
///     (OnsetDeviationDb) and converts that frequency back to a height, snapped to common
///     render resolutions.
///  4. Without a clear cliff the output resolution is reported with "no obvious scaling" and lower
///     confidence; flat / smooth scenes report "insufficient detail" instead of guessing.
///
/// Limitations: temporal reconstruction (TAAU / FSR / DLSS), checkerboard rendering and strong
/// sharpening can hide or blur the cliff, so this is an "effective resolution" estimate rather
/// than a ground-truth internal render-target readout. 1800p-class scaling and weak bilinear 1.5x
/// scaling are intentionally reported conservatively as "no obvious scaling".
/// </summary>
public sealed class NativeResolutionAnalyzer
{
    public const int BandCount = 40;
    public const double BandWidth = 1.0 / BandCount; // normalised frequency (1.0 = Nyquist)
    public const int TileCount = 4;

    private static readonly int[] CleanHeights = { 360, 480, 540, 576, 720, 900, 1080, 1440, 1620, 1800 };

    private readonly NativeResolutionOptions _options;
    private readonly int _mosaicN;
    private readonly int _fftN;
    private readonly int[] _bitReverse;
    private readonly double[] _cosTable;
    private readonly double[] _sinTable;
    private readonly double[] _window;
    private readonly double[] _tileLuma;
    private readonly double[] _re;
    private readonly double[] _im;
    private readonly double[] _spec;

    private double[] _ring = Array.Empty<double>();
    private int _ringCount;
    private int _ringIndex;
    private int _invalidFrames;
    private int _lastOutputWidth;
    private int _lastOutputHeight;
    private NativeResolutionReading _current;

    public NativeResolutionAnalyzer(NativeResolutionOptions? options = null)
    {
        _options = options ?? new NativeResolutionOptions();
        _mosaicN = Math.Clamp(_options.SampleSize, 128, 1024);
        _fftN = LargestPowerOfTwoAtMost(Math.Max(32, _mosaicN / 2));
        _bitReverse = new int[_fftN];
        for (var i = 0; i < _fftN; i++) _bitReverse[i] = ReverseBits(i, Log2(_fftN));
        _cosTable = new double[_fftN / 2];
        _sinTable = new double[_fftN / 2];
        for (var i = 0; i < _fftN / 2; i++)
        {
            var angle = -2.0 * Math.PI * i / _fftN;
            _cosTable[i] = Math.Cos(angle);
            _sinTable[i] = Math.Sin(angle);
        }
        _window = new double[_fftN];
        for (var i = 0; i < _fftN; i++)
            _window[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (_fftN - 1));
        _tileLuma = new double[_fftN * _fftN];
        _re = new double[_fftN];
        _im = new double[_fftN];
        _spec = new double[_fftN / 2 + 1];
        _current = new NativeResolutionReading { IsAnalyzing = true, StateLabel = "分析中…" };
    }

    public NativeResolutionOptions Options => _options;
    public NativeResolutionReading Current => _current;

    public void Reset()
    {
        _ringCount = 0;
        _ringIndex = 0;
        _invalidFrames = 0;
        _ring = Array.Empty<double>();
        _current = new NativeResolutionReading { IsAnalyzing = true, StateLabel = "分析中…" };
    }

    /// <summary>Adds one mosaic BGRA frame (2x2 native-pixel tiles) and returns the updated rolling estimate.</summary>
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

        ComputeFrameBands(bgra, width, height, out var profile, out var lumaStdDev);

        // Too flat to carry any spectral information at all, or a scene whose mid-band energy has
        // already collapsed far below its low frequencies (smooth gradients / defocused content): do not guess.
        // (High bands alone are not used: genuinely upscaled content also has silent high bands.)
        var contrast = Mean(profile, 1, 3) - Mean(profile, 6, 12);
        if (lumaStdDev < _options.MinLumaStdDev || contrast > _options.MinSpectralContrastDb)
        {
            _invalidFrames++;
            if (_ringCount == 0 && _invalidFrames >= 2)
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
            else if (_ringCount == 0)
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

        var capacity = Math.Max(1, _options.MaxSpectra);
        if (_ring.Length != capacity * BandCount)
        {
            _ringCount = 0;
            _ringIndex = 0;
            _ring = new double[capacity * BandCount];
        }

        Array.Copy(profile, 0, _ring, _ringIndex * BandCount, BandCount);
        _ringIndex = (_ringIndex + 1) % capacity;
        if (_ringCount < capacity) _ringCount++;

        var avg = new double[BandCount];
        for (var s = 0; s < _ringCount; s++)
        {
            var off = s * BandCount;
            for (var i = 0; i < BandCount; i++) avg[i] += _ring[off + i];
        }
        for (var i = 0; i < BandCount; i++) avg[i] /= _ringCount;

        _current = BuildReading(avg, outputWidth, outputHeight);
        return _current;
    }

    private NativeResolutionReading BuildReading(double[] bandDb, int outputWidth, int outputHeight)
    {
        var slopes = BuildSlopes(bandDb);
        var lo = Math.Max(4, (int)(0.25 / BandWidth));
        var hi = Math.Min(BandCount - 2, (int)(0.95 / BandWidth) - 1);
        var jm = lo;
        for (var j = lo + 1; j <= hi; j++)
            if (slopes[j] < slopes[jm]) jm = j;
        var minSlope = slopes[jm];

        var samples = _ringCount;
        var sampleFactor = Math.Min(1.0, 0.55 + samples * 0.075);

        if (minSlope > _options.CliffSlopeThreshold)
        {
            // No spectral cliff: content keeps detail up to the output Nyquist (or is soft in a native way).
            var confidence = Math.Clamp((0.50 + 0.05 * Math.Min(1.0, -minSlope / 5.0)) * sampleFactor, 0.25, 0.70);
            return OutputReading(outputWidth, outputHeight, confidence, samples);
        }

        // Low-frequency trend: linear fit over bands 0.15..0.40 (well below typical upscaling cutoffs).
        var a = Math.Max(2, (int)(0.15 / BandWidth));
        var b = Math.Max(a + 3, (int)(0.40 / BandWidth));
        FitLine(bandDb, a, b, out var intercept, out var slope);

        var onset = -1;
        var upper = Math.Min(jm, BandCount - 2);
        for (var k = a + 2; k <= upper; k++)
        {
            var dev = bandDb[k] - (intercept + slope * CenterFrequency(k));
            if (dev > _options.OnsetDeviationDb) continue;
            var nextK = Math.Min(BandCount - 1, k + 1);
            var nextDev = bandDb[nextK] - (intercept + slope * CenterFrequency(nextK));
            if (nextDev <= _options.OnsetDeviationDb || k >= jm - 1)
            {
                onset = k;
                break;
            }
        }

        if (onset < 0)
        {
            var confidence = Math.Clamp((0.50 + 0.04 * Math.Min(1.0, -minSlope / 6.0)) * sampleFactor, 0.25, 0.70);
            return OutputReading(outputWidth, outputHeight, confidence, samples);
        }

        // The -2 dB trend deviation is only reached about one band after the roll-off actually begins
        // (band integration + slope smoothing), so shift the onset back accordingly.
        var onsetFrequency = Math.Max(BandWidth, (onset - 1.25) * BandWidth);
        var rawHeight = onsetFrequency * outputHeight;
        var estHeight = outputHeight;
        if (rawHeight < outputHeight * 0.93)
        {
            var bestDistance = double.MaxValue;
            foreach (var h in CleanHeights)
            {
                if (h >= outputHeight) continue;
                var d = Math.Abs(h - rawHeight);
                if (d < bestDistance)
                {
                    bestDistance = d;
                    estHeight = h;
                }
            }
        }

        if (estHeight == outputHeight)
        {
            var confidence = Math.Clamp(0.55 * sampleFactor, 0.25, 0.60);
            return OutputReading(outputWidth, outputHeight, confidence, samples);
        }

        // Evidence strength: slope depth and how far the spectrum finally falls below the trend.
        var endDeviation = 0.0;
        for (var k = BandCount - 4; k < BandCount; k++)
            endDeviation += bandDb[k] - (intercept + slope * CenterFrequency(k));
        endDeviation /= 4.0;
        var estWidth = WidthForHeight(estHeight, outputWidth, outputHeight);
        var slopeScore = Math.Min(1.0, Math.Max(0.0, (-minSlope - 5.0) / 12.0));
        var dropScore = Math.Min(1.0, Math.Max(0.0, (-endDeviation - 8.0) / 20.0));
        var scaledConfidence = Math.Clamp((0.42 + 0.30 * slopeScore + 0.22 * dropScore) * sampleFactor, 0.2, 0.95);

        return new NativeResolutionReading
        {
            IsAnalyzing = false,
            HasEstimate = true,
            IsOutputResolution = false,
            OutputWidth = outputWidth,
            OutputHeight = outputHeight,
            EstimatedWidth = estWidth,
            EstimatedHeight = estHeight,
            Ratio = estHeight / (double)outputHeight,
            Confidence = scaledConfidence,
            Samples = samples,
            DetailFraction = Math.Clamp(-endDeviation / 55.0, 0, 1),
            StateLabel = $"≈ {estWidth}×{estHeight}",
        };
    }

    private static NativeResolutionReading OutputReading(int outputWidth, int outputHeight, double confidence, int samples) => new()
    {
        IsAnalyzing = false,
        HasEstimate = true,
        IsOutputResolution = true,
        OutputWidth = outputWidth,
        OutputHeight = outputHeight,
        EstimatedWidth = outputWidth,
        EstimatedHeight = outputHeight,
        Ratio = 1.0,
        Confidence = confidence,
        Samples = samples,
        DetailFraction = 0,
        StateLabel = $"{outputWidth}×{outputHeight}（未见明显缩放）",
    };

    private static double CenterFrequency(int band) => (band + 0.5) * BandWidth;

    private static void FitLine(double[] values, int start, int endExclusive, out double intercept, out double slope)
    {
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        var count = Math.Max(1, endExclusive - start);
        for (var k = start; k < endExclusive; k++)
        {
            var x = CenterFrequency(k);
            var y = values[k];
            sx += x; sy += y; sxx += x * x; sxy += x * y;
        }
        var denom = count * sxx - sx * sx;
        slope = Math.Abs(denom) > 1e-12 ? (count * sxy - sx * sy) / denom : 0;
        intercept = (sy - slope * sx) / count;
    }

    private static double[] BuildSlopes(double[] bands)
    {
        var slopes = new double[BandCount];
        for (var j = 0; j < BandCount; j++)
        {
            var a = Math.Max(0, j - 2);
            var b = Math.Min(BandCount - 1, j + 2);
            slopes[j] = (bands[b] - bands[a]) / ((b - a) * BandWidth) * 0.1;
        }
        return slopes;
    }

    private static double Mean(double[] values, int startInclusive, int endInclusive)
    {
        var s = 0.0;
        var n = 0;
        for (var i = startInclusive; i <= endInclusive && i < values.Length; i++)
        {
            s += values[i];
            n++;
        }
        return n > 0 ? s / n : 0;
    }

    private void ComputeFrameBands(ReadOnlySpan<byte> bgra, int width, int height, out double[] profile, out double lumaStdDev)
    {
        profile = new double[BandCount];
        var tileW = width / 2;
        var tileH = height / 2;
        var n = _fftN;
        double sum = 0, sumSq = 0;
        long count = 0;

        for (var tile = 0; tile < TileCount; tile++)
        {
            var tileCol = tile & 1;
            var tileRow = tile >> 1;
            var originX = tileCol * tileW;
            var originY = tileRow * tileH;
            // Extract fftN x fftN luma from the tile (tiles are larger than fftN only for tiny mosaics).
            for (var y = 0; y < n; y++)
            {
                var sy = Math.Min(height - 1, originY + y);
                var rowOffset = sy * width * 4;
                var dst = y * n;
                for (var x = 0; x < n; x++)
                {
                    var sx = Math.Min(width - 1, originX + x);
                    var o = rowOffset + sx * 4;
                    var luma = (29 * bgra[o + 2] + 150 * bgra[o + 1] + 77 * bgra[o] + 128) >> 8;
                    _tileLuma[dst + x] = luma;
                    sum += luma;
                    sumSq += (double)luma * luma;
                    count++;
                }
            }

            Array.Clear(_spec, 0, _spec.Length);
            // Horizontal spectra (rows).
            for (var y = 0; y < n; y++)
            {
                var row = y * n;
                for (var x = 0; x < n; x++)
                {
                    _re[x] = _tileLuma[row + x] * _window[x];
                    _im[x] = 0;
                }
                Fft();
                for (var k = 0; k <= n / 2; k++)
                    _spec[k] += _re[k] * _re[k] + _im[k] * _im[k];
            }
            // Vertical spectra (columns).
            for (var x = 0; x < n; x++)
            {
                for (var y = 0; y < n; y++)
                {
                    _re[y] = _tileLuma[y * n + x] * _window[y];
                    _im[y] = 0;
                }
                Fft();
                for (var k = 0; k <= n / 2; k++)
                    _spec[k] += _re[k] * _re[k] + _im[k] * _im[k];
            }

            var binsPerBand = n / 2 * BandWidth;
            for (var band = 0; band < BandCount; band++)
            {
                var kStart = (int)Math.Ceiling(band * binsPerBand - 1e-9);
                var kEnd = (int)Math.Floor((band + 1) * binsPerBand + 1e-9);
                kStart = Math.Clamp(kStart, 0, n / 2);
                kEnd = Math.Clamp(kEnd, kStart, n / 2);
                var power = 0.0;
                var used = 0;
                for (var k = kStart; k <= kEnd; k++)
                {
                    power += _spec[k];
                    used++;
                }
                if (used == 0)
                {
                    var nearest = Math.Clamp((int)Math.Round((band + 0.5) * binsPerBand), 0, n / 2);
                    power = _spec[nearest];
                    used = 1;
                }
                profile[band] += 10.0 * Math.Log10(power / Math.Max(1e-12, used) + 1e-12);
            }
        }

        for (var band = 0; band < BandCount; band++) profile[band] /= TileCount;

        var mean = count > 0 ? sum / count : 0;
        var variance = count > 0 ? Math.Max(0, sumSq / count - mean * mean) : 0;
        lumaStdDev = Math.Sqrt(variance);
    }

    private void Fft()
    {
        var n = _fftN;
        for (var i = 0; i < n; i++)
        {
            var j = _bitReverse[i];
            if (j <= i) continue;
            (_re[i], _re[j]) = (_re[j], _re[i]);
            (_im[i], _im[j]) = (_im[j], _im[i]);
        }
        for (var len = 2; len <= n; len <<= 1)
        {
            var half = len >> 1;
            var step = n / len;
            for (var i = 0; i < n; i += len)
            {
                for (var j = 0; j < half; j++)
                {
                    var wr = _cosTable[j * step];
                    var wi = _sinTable[j * step];
                    var a = i + j;
                    var b = a + half;
                    var vr = _re[b] * wr - _im[b] * wi;
                    var vi = _re[b] * wi + _im[b] * wr;
                    _re[b] = _re[a] - vr;
                    _im[b] = _im[a] - vi;
                    _re[a] += vr;
                    _im[a] += vi;
                }
            }
        }
    }

    private static int LargestPowerOfTwoAtMost(int value)
    {
        var p = 1;
        while (p * 2 <= value) p *= 2;
        return p;
    }

    private static int Log2(int value)
    {
        var bits = 0;
        while ((1 << bits) < value) bits++;
        return bits;
    }

    private static int ReverseBits(int value, int bits)
    {
        var result = 0;
        for (var i = 0; i < bits; i++)
        {
            result = (result << 1) | (value & 1);
            value >>= 1;
        }
        return result;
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
                case 900: return 1600;
                case 1080: return 1920;
                case 1440: return 2560;
                case 1620: return 2880;
                case 1800: return 3200;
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
