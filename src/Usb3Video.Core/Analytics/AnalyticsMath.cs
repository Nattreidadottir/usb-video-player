namespace Usb3Video.Core.Analytics;

internal static class AnalyticsMath
{
    /// <summary>Small tolerance used when comparing accumulated monotonic timestamps.</summary>
    public const double TimeEpsilon = 1e-9;

    /// <summary>
    /// Fast BT.601 luma approximation from BGRA bytes: (0.299 R + 0.587 G + 0.114 B), rounded.
    /// Integer weights (29, 150, 77) sum to 256, so the result stays in the 0..255 range.
    /// </summary>
    public static byte Luma(byte b, byte g, byte r) => (byte)((29 * r + 150 * g + 77 * b + 128) >> 8);

    /// <summary>Returns <paramref name="fallback"/> for NaN/infinities, otherwise the original value.</summary>
    public static double FiniteOr(double value, double fallback) => double.IsFinite(value) ? value : fallback;
}
