using System.Globalization;
using System.Text.Json.Serialization;

namespace Usb3Video.Core.Models;

public enum VideoFormatKind
{
    Unknown = 0,
    Mjpeg,
    H264,
    Hevc,
    Nv12,
    Yuy2,
    Rgb24,
    Rgb32,
    Other,
}

public enum ColorSpaceKind
{
    Unknown = 0,
    Bt709,
    Bt601,
    Smpte240M,
    Bt2020,
}

public enum ColorRangeKind
{
    Unknown = 0,
    Limited,
    Full,
}

/// <summary>
/// A native capture format reported by the capture device (resolution, frame rate,
/// pixel format, pixel aspect ratio and the colour metadata advertised by the driver).
/// </summary>
public sealed record CaptureMode
{
    public int NativeIndex { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int FrameRateNumerator { get; init; }
    public int FrameRateDenominator { get; init; } = 1;
    public int PixelAspectNumerator { get; init; } = 1;
    public int PixelAspectDenominator { get; init; } = 1;
    public VideoFormatKind Format { get; init; }
    public string NativeSubtype { get; init; } = "";
    public ColorSpaceKind DetectedColorSpace { get; init; } = ColorSpaceKind.Bt709;
    public ColorRangeKind DetectedColorRange { get; init; } = ColorRangeKind.Limited;

    /// <summary>Optional driver-reported average bitrate in bits per second (usually absent for UVC).</summary>
    public long? AverageBitrate { get; init; }

    [JsonIgnore]
    public double FrameRate => FrameRateDenominator > 0
        ? FrameRateNumerator / (double)FrameRateDenominator
        : 0d;

    /// <summary>Display aspect ratio (pixels multiplied by the pixel aspect ratio).</summary>
    [JsonIgnore]
    public double DisplayAspect
    {
        get
        {
            var parN = PixelAspectNumerator > 0 ? PixelAspectNumerator : 1;
            var parD = PixelAspectDenominator > 0 ? PixelAspectDenominator : 1;
            return Height > 0 ? Width * parN / (Height * (double)parD) : 16d / 9d;
        }
    }

    [JsonIgnore]
    public string FormatLabel => Format.ToDisplayName();

    [JsonIgnore]
    public string ResolutionLabel => $"{Width}×{Height}";

    [JsonIgnore]
    public string FrameRateLabel
    {
        get
        {
            var fps = Math.Round(FrameRate, 2);
            return Math.Abs(fps - Math.Round(fps)) < 0.01
                ? string.Create(CultureInfo.InvariantCulture, $"{fps:0} fps")
                : string.Create(CultureInfo.InvariantCulture, $"{fps:0.##} fps");
        }
    }

    /// <summary>Stable identity used in settings and for de-duplicating driver entries.</summary>
    [JsonIgnore]
    public string Key => string.Create(
        CultureInfo.InvariantCulture,
        $"{Width}x{Height}@{FrameRate:0.###}:{Format}");

    [JsonIgnore]
    public string DisplayName => $"{ResolutionLabel} · {FrameRateLabel} · {FormatLabel}";

    [JsonIgnore]
    public bool IsCompressed => Format is VideoFormatKind.Mjpeg or VideoFormatKind.H264 or VideoFormatKind.Hevc;

    [JsonIgnore]
    public bool IsRgb => Format is VideoFormatKind.Rgb24 or VideoFormatKind.Rgb32;

    public double FrameRateDifference(double otherFps) => Math.Abs(FrameRate - otherFps);
}

public static class VideoFormatKindExtensions
{
    public static string ToDisplayName(this VideoFormatKind kind) => kind switch
    {
        VideoFormatKind.Mjpeg => "MJPEG",
        VideoFormatKind.H264 => "H.264",
        VideoFormatKind.Hevc => "HEVC",
        VideoFormatKind.Nv12 => "NV12",
        VideoFormatKind.Yuy2 => "YUY2",
        VideoFormatKind.Rgb24 => "RGB24",
        VideoFormatKind.Rgb32 => "RGB32",
        VideoFormatKind.Other => "其他",
        _ => "未知",
    };
}
