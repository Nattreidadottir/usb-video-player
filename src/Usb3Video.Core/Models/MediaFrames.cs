namespace Usb3Video.Core.Models;

public enum FramePixelFormat
{
    Nv12 = 0,
    Bgra32 = 1,
}

public readonly record struct VideoFrameInfo(int Width, int Height, FramePixelFormat PixelFormat);

/// <summary>Colour interpretation used by the NV12 shader.</summary>
public readonly record struct ColorTransform(
    ColorSpaceKind Space,
    ColorRangeKind Range,
    bool IsManualOverride)
{
    public double Kr => Space switch
    {
        ColorSpaceKind.Bt601 => 0.299,
        ColorSpaceKind.Bt2020 => 0.2627,
        ColorSpaceKind.Smpte240M => 0.212,
        _ => 0.2126,
    };

    public double Kb => Space switch
    {
        ColorSpaceKind.Bt601 => 0.114,
        ColorSpaceKind.Bt2020 => 0.0593,
        ColorSpaceKind.Smpte240M => 0.087,
        _ => 0.0722,
    };

    /// <summary>
    /// Returns [yScale, yOffset, rCr, gCb, gCr, bCb]. Chroma scaling is folded into
    /// the four matrix coefficients; Y' is already in 0..1.
    /// </summary>
    public float[] GetShaderCoefficients()
    {
        var kr = Kr;
        var kb = Kb;
        var kg = 1.0 - kr - kb;
        var limited = Range != ColorRangeKind.Full;
        var yScale = limited ? 255.0 / 219.0 : 1.0;
        var yOffset = limited ? 16.0 / 255.0 : 0.0;
        var cScale = limited ? 255.0 / 224.0 : 1.0;
        return new[]
        {
            (float)yScale,
            (float)yOffset,
            (float)(2.0 * (1.0 - kr) * cScale),
            (float)(-2.0 * kb * (1.0 - kb) / kg * cScale),
            (float)(-2.0 * kr * (1.0 - kr) / kg * cScale),
            (float)(2.0 * (1.0 - kb) * cScale),
        };
    }

    public string Summary => $"{Space.Label()} · {(Range == ColorRangeKind.Full ? "全范围" : "有限范围")}";
}

public interface IVideoFrameSink : IDisposable
{
    void Resize(int width, int height);
    void SetBufferProfile(BufferProfile profile);
    void UpdateColorTransform(ColorTransform color);
    bool RenderGpu(nint texture, uint subresource, VideoFrameInfo frame);
    bool RenderCpu(ReadOnlySpan<byte> bgra, int rowPitch, VideoFrameInfo frame);
    void Clear();
}
