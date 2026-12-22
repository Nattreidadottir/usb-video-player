using Usb3Video.Core.Models;

namespace Usb3Video.Core.Services;

public static class ColorResolver
{
    public static ColorTransform Resolve(
        CaptureMode? mode,
        ColorSpacePreference spacePreference,
        ColorRangePreference rangePreference)
    {
        var space = spacePreference switch
        {
            ColorSpacePreference.Bt709 => ColorSpaceKind.Bt709,
            ColorSpacePreference.Bt601 => ColorSpaceKind.Bt601,
            ColorSpacePreference.Bt2020 => ColorSpaceKind.Bt2020,
            _ => mode?.DetectedColorSpace ?? ColorSpaceKind.Bt709,
        };
        if (space == ColorSpaceKind.Unknown) space = ColorSpaceKind.Bt709;

        var range = rangePreference switch
        {
            ColorRangePreference.Limited => ColorRangeKind.Limited,
            ColorRangePreference.Full => ColorRangeKind.Full,
            _ => mode?.DetectedColorRange ?? ColorRangeKind.Limited,
        };
        if (range == ColorRangeKind.Unknown) range = ColorRangeKind.Limited;

        var overridden = spacePreference != ColorSpacePreference.Auto || rangePreference != ColorRangePreference.Auto;
        return new ColorTransform(space, range, overridden);
    }
}
