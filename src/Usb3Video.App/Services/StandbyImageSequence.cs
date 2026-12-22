using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Usb3Video.Core.Models;

namespace Usb3Video.App.Services;

public sealed record StandbyImageFrame(byte[] Bgra, int DelayMs);

/// <summary>
/// Decodes a static image or animated GIF into BGRA frames. WIC decodes everything through the
/// installed Windows imaging codecs; GIF delays come from /grctlext/Delay (1/100 s).
/// </summary>
public sealed class StandbyImageSequence
{
    public int Width { get; }
    public int Height { get; }
    public IReadOnlyList<StandbyImageFrame> Frames { get; }
    public bool IsAnimated => Frames.Count > 1;
    public double DisplayAspect => Height > 0 ? Width / (double)Height : 16.0 / 9.0;
    public string? SourcePath { get; }

    private StandbyImageSequence(int width, int height, List<StandbyImageFrame> frames, string? sourcePath)
    {
        Width = width;
        Height = height;
        Frames = frames;
        SourcePath = sourcePath;
    }

    public static StandbyImageSequence Load(string path)
    {
        if (string.Equals(Path.GetExtension(path), ".gif", StringComparison.OrdinalIgnoreCase))
        {
            try { return LoadAnimatedGif(path); }
            catch { /* fall back to WIC for unusual GIF variants */ }
        }
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var sequence = Load(stream, path);
        return sequence;
    }

    public static StandbyImageSequence LoadBuiltIn()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "standby_default.png");
        if (File.Exists(path)) return Load(path);
        throw new FileNotFoundException("缺少内置待机画面资源", path);
    }

    private static StandbyImageSequence Load(Stream stream, string? sourcePath)
    {
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frames = new List<StandbyImageFrame>(decoder.Frames.Count);
        int width = 0, height = 0;
        foreach (var frame in decoder.Frames)
        {
            BitmapSource source = frame;
            if (source.Format != PixelFormats.Bgra32)
                source = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            width = source.PixelWidth;
            height = source.PixelHeight;
            if (width <= 0 || height <= 0) continue;
            var stride = width * 4;
            var pixels = new byte[stride * height];
            source.CopyPixels(pixels, stride, 0);

            var delayMs = 100;
            if (frame.Metadata is BitmapMetadata metadata)
            {
                try
                {
                    var query = metadata.GetQuery("/grctlext/Delay");
                    if (query is ushort delay && delay > 0) delayMs = Math.Max(20, delay * 10);
                }
                catch { /* static image or codec without GIF delay metadata */ }
            }
            frames.Add(new StandbyImageFrame(pixels, delayMs));
        }
        if (frames.Count == 0) throw new InvalidDataException("图片没有可解码的画面");
        return new StandbyImageSequence(width, height, frames, sourcePath);
    }

    /// <summary>
    /// GDI+ composites GIF frames (delays, palettes, transparent/disposal areas) correctly; WIC's
    /// frame metadata only exposes raw partial frames. Used for GIF/APNG-style animations.
    /// </summary>
    private static StandbyImageSequence LoadAnimatedGif(string path)
    {
        using var image = System.Drawing.Image.FromFile(path);
        var width = image.Width;
        var height = image.Height;
        var dimension = System.Drawing.Imaging.FrameDimension.Time;
        var count = image.GetFrameCount(dimension);
        if (count <= 0) throw new InvalidDataException("GIF 没有可解码的帧");
        var delays = new int[count];
        for (var i = 0; i < count; i++) delays[i] = 100;
        try
        {
            if (image.PropertyIdList.Contains(0x5100))
            {
                var item = image.GetPropertyItem(0x5100);
                if (item?.Value is { } bytes)
                {
                    for (var i = 0; i < count && (i + 1) * 4 <= bytes.Length; i++)
                    {
                        var cs = BitConverter.ToInt32(bytes, i * 4);
                        delays[i] = Math.Clamp(cs > 0 ? cs * 10 : 100, 20, 1000);
                    }
                }
            }
        }
        catch { }
        var frames = new List<StandbyImageFrame>(count);
        for (var i = 0; i < count; i++)
        {
            image.SelectActiveFrame(dimension, i);
            using var bitmap = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            {
                graphics.Clear(System.Drawing.Color.Transparent);
                graphics.DrawImage(image, 0, 0, width, height);
            }
            var data = bitmap.LockBits(new System.Drawing.Rectangle(0, 0, width, height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var pixels = new byte[width * 4 * height];
            try
            {
                for (var y = 0; y < height; y++)
                {
                    var source = data.Scan0 + y * data.Stride;
                    System.Runtime.InteropServices.Marshal.Copy(source, pixels, y * width * 4, width * 4);
                }
            }
            finally { bitmap.UnlockBits(data); }
            frames.Add(new StandbyImageFrame(pixels, delays[i]));
        }
        return new StandbyImageSequence(width, height, frames, path);
    }
}
