using System.Text.Json.Serialization;

namespace Usb3Video.Core.Models;

public enum PlaybackMode
{
    Capture = 0,
    LocalFile = 1,
}

public enum FrameRateSensitivity
{
    Low = 0,
    Normal = 1,
    High = 2,
}

/// <summary>Test-build only: where the optional in-picture frame-rate HUD is anchored.</summary>
public enum FrameRateOverlayPosition
{
    TopLeft = 0,
    TopRight = 1,
    BottomLeft = 2,
    BottomRight = 3,
    TopCenter = 4,
    BottomCenter = 5,
}

public enum FrameRateOverlayLayout
{
    Minimal = 0,
    Compact = 1,
    Standard = 2,
    Detailed = 3,
}

public enum FrameRateOverlayChart
{
    None = 0,
    FrameTime = 1,
    Fps = 2,
    Both = 3,
}

public enum StandbyMediaKind
{
    BuiltIn = 0,
    Image = 1,
    Animation = 2,
    Video = 3,
}

public readonly record struct FilePlaybackOptions(
    DecoderPreference Decoder,
    bool Loop,
    bool Mute,
    double Volume);

public sealed record LocalMediaInfo
{
    public string FilePath { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public int SarNumerator { get; init; } = 1;
    public int SarDenominator { get; init; } = 1;
    public bool IsHardwareDecoding { get; init; }
    public string DecoderLabel { get; init; } = "";
    public string CodecLabel { get; init; } = "";
    public double DurationSeconds { get; init; }
    public double SourceFrameRate { get; init; }
    public long FramesRendered { get; init; }

    [JsonIgnore]
    public double DisplayAspect
    {
        get
        {
            if (Width <= 0 || Height <= 0) return 16.0 / 9.0;
            var sn = SarNumerator > 0 ? SarNumerator : 1;
            var sd = SarDenominator > 0 ? SarDenominator : 1;
            return Width * sn / (Height * (double)sd);
        }
    }

    [JsonIgnore]
    public string FileName => string.IsNullOrEmpty(FilePath) ? "" : System.IO.Path.GetFileName(FilePath);
}

/// <summary>
/// Playback engine for user-selected local files. The default capture path never depends on it.
/// Implementations report media dimensions/aspect once the first decoded video format is known.
/// </summary>
public interface IFilePlaybackEngine : IDisposable
{
    bool IsPlaying { get; }
    LocalMediaInfo? CurrentMedia { get; }
    event EventHandler<LocalMediaInfo>? MediaOpened;
    event EventHandler? Ended;
    event EventHandler<string>? Failed;

    /// <summary>Starts async playback. Returns false when no playback session could be created.</summary>
    bool Play(string filePath, FilePlaybackOptions options, IVideoFrameSink sink);
    void Stop();
}

/// <summary>One item in the user's standby-screen history (stored under AppPaths.StandbyFilesDirectory).</summary>
public sealed class StandbyItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string DisplayName { get; set; } = "";
    public string StoredFileName { get; set; } = "";
    public string OriginalPath { get; set; } = "";
    public StandbyMediaKind Kind { get; set; } = StandbyMediaKind.Image;
    public string Extension { get; set; } = "";
    public string ThumbnailFileName { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.Now;
}

public static class StandbyMediaTypes
{
    public static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff" };
    public static readonly string[] VideoExtensions =
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".avi", ".mov", ".wmv", ".flv", ".ts", ".m2ts", ".mpg", ".mpeg", ".3gp", ".ogv", ".vob",
    };
    public static readonly string[] AllExtensions = ImageExtensions.Concat(VideoExtensions).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static StandbyMediaKind KindFromPath(string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".gif") return StandbyMediaKind.Animation;
        if (ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) return StandbyMediaKind.Image;
        return StandbyMediaKind.Video;
    }

    public static bool IsSupported(string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        return AllExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public static string BuildDialogFilter()
    {
        var images = string.Join(";", ImageExtensions.Select(e => "*" + e));
        var videos = string.Join(";", VideoExtensions.Select(e => "*" + e));
        return $"图片或视频 ({images};{videos})|{images};{videos}|动态图片/图片 ({images})|{images}|视频文件 ({videos})|{videos}|所有文件 (*.*)|*.*";
    }
}
