namespace Usb3Video.Core.Services;

public static class AspectMath
{
    public const double DefaultAspect = 16d / 9d;

    public static (double Width, double Height) FitInside(double maxWidth, double maxHeight, double aspect)
    {
        if (maxWidth <= 0 || maxHeight <= 0) return (0, 0);
        if (aspect <= 0 || double.IsNaN(aspect) || double.IsInfinity(aspect)) aspect = DefaultAspect;
        var width = Math.Min(maxWidth, maxHeight * aspect);
        var height = width / aspect;
        return (width, height);
    }

    public static (double Width, double Height) FitWidth(double width, double aspect)
    {
        if (aspect <= 0 || double.IsNaN(aspect) || double.IsInfinity(aspect)) aspect = DefaultAspect;
        return (width, width / aspect);
    }

    public static bool Matches(double width, double height, double aspect, double tolerance = 0.006)
    {
        if (width <= 0 || height <= 0 || aspect <= 0) return false;
        return Math.Abs(width / height - aspect) <= tolerance;
    }
}
