using System.Globalization;
using System.Text.Json.Serialization;

namespace Usb3Video.Core.Models;

/// <summary>
/// Brief description of the currently displayed video signal, shown in the TV-style
/// top-right information banner when a signal is acquired or the source/mode changes.
/// </summary>
public sealed record SignalInfo
{
    /// <summary>Short heading such as "当前视频信号" or "本地文件".</summary>
    public string SourceKindLabel { get; init; } = "当前视频信号";
    public string SourceName { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public double FrameRate { get; init; }
    public string FormatLabel { get; init; } = "";

    /// <summary>Bits per second; null when unknown. May be a measured value, a driver-reported
    /// average bitrate, or an estimate derived from frame size × frame rate.</summary>
    public double? BitrateBitsPerSecond { get; init; }
    public bool IsBitrateEstimated { get; init; }

    public string? ColorSummary { get; init; }
    public string? DecoderSummary { get; init; }
    public string? ExtraSummary { get; init; }
    public bool IsExperimental { get; init; }

    [JsonIgnore]
    public string ResolutionLabel => Width > 0 && Height > 0
        ? string.Create(CultureInfo.InvariantCulture, $"{Width}×{Height}")
        : "—";

    [JsonIgnore]
    public string FrameRateLabel
    {
        get
        {
            if (!double.IsFinite(FrameRate) || FrameRate <= 0) return "—";
            var fps = Math.Round(FrameRate, 2);
            return Math.Abs(fps - Math.Round(fps)) < 0.01
                ? string.Create(CultureInfo.InvariantCulture, $"{fps:0} fps")
                : string.Create(CultureInfo.InvariantCulture, $"{fps:0.##} fps");
        }
    }

    [JsonIgnore]
    public string BitrateLabel => FormatBitrate(BitrateBitsPerSecond, IsBitrateEstimated);

    /// <summary>Stable key used to collapse duplicate notifications for the same signal.</summary>
    [JsonIgnore]
    public string Signature =>
        $"{SourceKindLabel}|{SourceName}|{Width}x{Height}@{Math.Round(FrameRate, 3):0.###}|{FormatLabel}|{BitrateBitsPerSecond:0}";

    public static string FormatBitrate(double? bitsPerSecond, bool estimated = false)
    {
        if (bitsPerSecond is not { } bps || !double.IsFinite(bps) || bps <= 0) return "—";
        string text;
        if (bps >= 1_000_000_000d)
            text = string.Create(CultureInfo.InvariantCulture, $"{bps / 1_000_000_000d:0.##} Gbps");
        else if (bps >= 1_000_000d)
            text = string.Create(CultureInfo.InvariantCulture, $"{bps / 1_000_000d:0.#} Mbps");
        else if (bps >= 1_000d)
            text = string.Create(CultureInfo.InvariantCulture, $"{bps / 1_000d:0.#} Kbps");
        else
            text = string.Create(CultureInfo.InvariantCulture, $"{bps:0} bps");
        return estimated ? "≈ " + text : text;
    }
}
