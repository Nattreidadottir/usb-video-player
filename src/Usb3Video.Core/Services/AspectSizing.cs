using System.Runtime.InteropServices;

namespace Usb3Video.Core.Services;

[StructLayout(LayoutKind.Sequential)]
public struct PixelRect
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;

    public PixelRect(int left, int top, int right, int bottom)
    {
        Left = left;
        Top = top;
        Right = right;
        Bottom = bottom;
    }
}

/// <summary>
/// Pure window-sizing logic used by the player's WM_SIZING handler. The active edge
/// (WMSZ_LEFT=1 … WMSZ_BOTTOMRIGHT=8) stays anchored and the other dimension is
/// derived from the current capture display aspect ratio.
/// </summary>
public static class AspectSizing
{
    public const int Left = 1;
    public const int Right = 2;
    public const int Top = 3;
    public const int TopLeft = 4;
    public const int TopRight = 5;
    public const int Bottom = 6;
    public const int BottomLeft = 7;
    public const int BottomRight = 8;

    public static void Enforce(ref PixelRect rect, int edge, double aspect, int minWidth, int minHeight)
    {
        if (aspect <= 0 || double.IsNaN(aspect) || double.IsInfinity(aspect)) aspect = AspectMath.DefaultAspect;
        minWidth = Math.Max(1, minWidth);
        minHeight = Math.Max(1, minHeight);

        var width = Math.Max(rect.Right - rect.Left, 1);
        var height = Math.Max(rect.Bottom - rect.Top, 1);

        if (edge is Top or Bottom)
        {
            if (height < minHeight) height = minHeight;
            width = (int)Math.Round(height * aspect);
            if (width < minWidth)
            {
                width = minWidth;
                height = (int)Math.Round(width / aspect);
            }
        }
        else
        {
            if (width < minWidth) width = minWidth;
            height = (int)Math.Round(width / aspect);
            if (height < minHeight)
            {
                height = minHeight;
                width = (int)Math.Round(height * aspect);
            }
        }

        width = Math.Max(width, 1);
        height = Math.Max(height, 1);

        switch (edge)
        {
            case Left:
                rect.Left = rect.Right - width;
                rect.Bottom = rect.Top + height;
                break;
            case Right:
                rect.Right = rect.Left + width;
                rect.Bottom = rect.Top + height;
                break;
            case Top:
                rect.Top = rect.Bottom - height;
                rect.Right = rect.Left + width;
                break;
            case TopLeft:
                rect.Left = rect.Right - width;
                rect.Top = rect.Bottom - height;
                break;
            case TopRight:
                rect.Right = rect.Left + width;
                rect.Top = rect.Bottom - height;
                break;
            case Bottom:
                rect.Bottom = rect.Top + height;
                rect.Right = rect.Left + width;
                break;
            case BottomLeft:
                rect.Left = rect.Right - width;
                rect.Bottom = rect.Top + height;
                break;
            default:
                rect.Right = rect.Left + width;
                rect.Bottom = rect.Top + height;
                break;
        }
    }
}
