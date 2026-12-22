namespace Usb3Video.AnalyticsTests;

/// <summary>Synthetic BGRA32 frames used by the analytics tests (tight rows, 4 bytes/pixel).</summary>
internal static class TestFrames
{
    public const int Width = 160;
    public const int Height = 90;

    /// <summary>Opaque uniform-colour frame. Arguments are R, G, B (memory order is B, G, R, A).</summary>
    public static byte[] Solid(byte r, byte g, byte b, int width = Width, int height = Height)
    {
        var buffer = new byte[width * height * 4];
        Fill(buffer, r, g, b);
        return buffer;
    }

    public static void Fill(byte[] bgra, byte r, byte g, byte b)
    {
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = b;
            bgra[i + 1] = g;
            bgra[i + 2] = r;
            bgra[i + 3] = 255;
        }
    }

    /// <summary>Uncorrelated per-pixel random colour frame; consecutive seeds differ over the whole picture.</summary>
    public static byte[] RandomContent(int seed, int width = Width, int height = Height)
    {
        var buffer = new byte[width * height * 4];
        var rng = new Random(unchecked(seed * 7919 + 104729));
        rng.NextBytes(buffer);
        for (int i = 3; i < buffer.Length; i += 4) buffer[i] = 255;
        return buffer;
    }

    /// <summary>Random mid-range texture: rich luma variance, but buckets of headroom for adding noise.</summary>
    public static byte[] Texture(int seed, int width = Width, int height = Height)
    {
        var buffer = new byte[width * height * 4];
        var rng = new Random(unchecked(seed * 7919 + 15485863));
        for (int i = 0; i < buffer.Length; i += 4)
        {
            buffer[i] = (byte)rng.Next(32, 224);
            buffer[i + 1] = (byte)rng.Next(32, 224);
            buffer[i + 2] = (byte)rng.Next(32, 224);
            buffer[i + 3] = 255;
        }

        return buffer;
    }

    /// <summary>Adds independent per-pixel, per-frame noise (the same offset to B/G/R) to a copy of the frame.</summary>
    public static byte[] WithNoise(byte[] source, int seed, int amplitude)
    {
        var copy = (byte[])source.Clone();
        var rng = new Random(unchecked(seed * 104729 + 1299709));
        for (int i = 0; i < copy.Length; i += 4)
        {
            int offset = rng.Next(-amplitude, amplitude + 1);
            copy[i] = (byte)Math.Clamp(copy[i] + offset, 0, 255);
            copy[i + 1] = (byte)Math.Clamp(copy[i + 1] + offset, 0, 255);
            copy[i + 2] = (byte)Math.Clamp(copy[i + 2] + offset, 0, 255);
        }

        return copy;
    }

    /// <summary>
    /// Static textured background with a bright solid box. Only old/new strips around the moving box change,
    /// so this is a small local motion rather than a full-frame change.
    /// </summary>
    public static byte[] MovingBox(int step, int boxWidth = 24, int boxHeight = 16, int speed = 4,
        int fixedY = -1, int seed = 4242, int width = Width, int height = Height)
    {
        var buffer = Texture(seed, width, height);
        int travel = width - boxWidth - 16;
        int x0 = 8 + (int)(((long)step * speed) % travel);
        int y0 = fixedY >= 0 ? fixedY : (height - boxHeight) / 2;
        DrawBox(buffer, width, x0, y0, boxWidth, boxHeight, 255, 255, 255);
        return buffer;
    }

    public static void DrawBox(byte[] bgra, int width, int x0, int y0, int boxWidth, int boxHeight, byte r, byte g, byte b)
    {
        int height = bgra.Length / 4 / width;
        for (int y = Math.Max(0, y0); y < Math.Min(height, y0 + boxHeight); y++)
        {
            for (int x = Math.Max(0, x0); x < Math.Min(width, x0 + boxWidth); x++)
            {
                int i = (y * width + x) * 4;
                bgra[i] = b;
                bgra[i + 1] = g;
                bgra[i + 2] = r;
                bgra[i + 3] = 255;
            }
        }
    }

    /// <summary>Composes a frame from the top <paramref name="splitRow"/> rows of one and the rest of another.</summary>
    public static byte[] Composite(byte[] top, byte[] bottom, int splitRow, int width = Width, int height = Height)
    {
        var buffer = new byte[width * height * 4];
        int splitBytes = splitRow * width * 4;
        Array.Copy(top, 0, buffer, 0, splitBytes);
        Array.Copy(bottom, splitBytes, buffer, splitBytes, buffer.Length - splitBytes);
        return buffer;
    }

    /// <summary>
    /// Flat mid-grey 160×90 frame with an optional small slightly brighter HUD rectangle covering exactly two
    /// 8×8 blocks (x 32..47, y 24..31): a +6 luma change versus the flat background.
    /// </summary>
    public static byte[] FaintHud(int phase)
    {
        var buffer = Solid(100, 100, 100);
        if ((phase & 1) != 0) DrawBox(buffer, Width, 32, 24, 16, 8, 106, 106, 106);
        return buffer;
    }

    /// <summary>
    /// Deep-blue "no signal" screen with a bright text-like glyph strip. <paramref name="rows"/> 12 gives about
    /// 9.3% bright pixels, 15 gives about 11.7% — the 8–12% OSD case that must still be treated as blank.
    /// </summary>
    public static byte[] BlueOsdScreen(int rows)
    {
        var buffer = Solid(0, 0, 180);
        for (int y = 26; y < 26 + rows && y < Height; y++)
        {
            for (int x = 10; x < 150; x++)
            {
                if ((x * 7 + y * 5) % 10 < 8)
                {
                    int i = (y * Width + x) * 4;
                    buffer[i] = 255;
                    buffer[i + 1] = 255;
                    buffer[i + 2] = 255;
                }
            }
        }

        return buffer;
    }

    public static double BrightFraction(byte[] bgra, byte bgR, byte bgG, byte bgB)
    {
        int changed = 0;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            if (bgra[i] != bgB || bgra[i + 1] != bgG || bgra[i + 2] != bgR) changed++;
        }

        return changed / (double)(bgra.Length / 4);
    }

    /// <summary>Mean and population standard deviation of integer BT.601 luma (0..255 scale).</summary>
    public static (double Mean, double Std) LumaStats(byte[] bgra, int width = Width, int height = Height)
    {
        int pixelCount = width * height;
        double sum = 0;
        double sumSquares = 0;
        for (int p = 0, i = 0; p < pixelCount; p++, i += 4)
        {
            int y = (29 * bgra[i + 2] + 150 * bgra[i + 1] + 77 * bgra[i] + 128) >> 8;
            sum += y;
            sumSquares += y * y;
        }

        double mean = sum / pixelCount;
        double variance = sumSquares / pixelCount - mean * mean;
        return (mean, variance > 0 ? Math.Sqrt(variance) : 0);
    }
}
