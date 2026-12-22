using System.Diagnostics;
using SharpGen.Runtime;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;
using Vortice.MediaFoundation;

namespace Usb3Video.Media;

public sealed record DeviceFormatProbe(
    CaptureDeviceInfo Device,
    IReadOnlyList<CaptureMode> Modes,
    int RawTypeCount,
    string? Warning = null);

/// <summary>Enumerates UVC capture devices and asks Media Foundation for their native media types.</summary>
public static class MediaFoundationDeviceCatalog
{
    public static bool IsTransientOpenError(Exception ex)
    {
        if (ex is not SharpGenException sge) return false;
        var hr = unchecked((uint)sge.HResult);
        return hr is 0xC00D3E85 // MF_E_SHUTDOWN: camera source still releasing
            or 0xC00D3704 // MF_E_HW_MFT_FAILED_START_STREAMING
            or 0xC00D36B4 // MF_E_INVALIDMEDIATYPE
            or 0x80070005 // E_ACCESSDENIED (camera briefly busy)
            or 0x80070057; // E_INVALIDARG can surface while a prior graph tears down
    }

    public static string DescribeError(Exception ex)
    {
        if (ex is SharpGenException sge)
        {
            var hr = unchecked((uint)sge.HResult);
            var hint = hr switch
            {
                0x80070005 => "设备被其他程序占用或无访问权限（请关闭 OBS 的采集预览后重试）",
                0xC00D3704 => "采集卡无法启动视频流（检查 USB 连接或降低分辨率/帧率）",
                0xC00D36E6 or 0xC00D36B4 => "采集卡不支持所选视频格式",
                0xC00D3E85 => "采集卡正在切换格式，请稍后重试",
                _ => "Media Foundation 错误",
            };
            return $"{hint}（HRESULT 0x{hr:X8}）";
        }
        return ex.Message;
    }

    public static IReadOnlyList<CaptureDeviceInfo> EnumerateDevices()
    {
        var result = new List<CaptureDeviceInfo>();
        using var lease = MediaFoundationRuntime.Acquire();
        using var devices = MediaFactory.MFEnumVideoDeviceSources();
        foreach (var device in devices)
        {
            string name = "";
            string link = "";
            try { name = device.GetString(CaptureDeviceAttributeKeys.FriendlyName) ?? ""; } catch { }
            try { link = device.GetString(CaptureDeviceAttributeKeys.SourceTypeVidcapSymbolicLink) ?? ""; } catch { }
            if (string.IsNullOrWhiteSpace(name)) name = "USB 视频采集设备";
            var isUsb = link.Contains("usb#", StringComparison.OrdinalIgnoreCase);
            // "USB3 Video" is only the product name of one reference card, not a brand requirement;
            // it is flagged as the tested reference for labelling only and is not auto-preferred.
            var tested = name.Contains("USB3 Video", StringComparison.OrdinalIgnoreCase);
            result.Add(new CaptureDeviceInfo
            {
                Name = name.Trim(),
                SymbolicLink = link.Trim(),
                IsUsb = isUsb,
                IsTestedDevice = tested,
            });
        }
        return result
            .GroupBy(d => d.StableId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static CaptureDeviceInfo? PickDevice(IReadOnlyList<CaptureDeviceInfo> devices, VideoSettings settings)
    {
        if (devices.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(settings.DeviceSymbolicLink))
        {
            var match = devices.FirstOrDefault(d =>
                string.Equals(d.SymbolicLink, settings.DeviceSymbolicLink, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
            // Fall back to a saved friendly name when the instance path changed after re-plugging.
            if (!string.IsNullOrWhiteSpace(settings.DeviceName))
            {
                match = devices.FirstOrDefault(d =>
                    string.Equals(d.Name, settings.DeviceName, StringComparison.OrdinalIgnoreCase));
                if (match is not null) return match;
            }
        }

        // Default: any external USB video input (built-in webcams last). Never prefer a device
        // because of its product name, since capture-card brands and models vary per user.
        return devices.FirstOrDefault(d => d.IsUsb && !LooksLikeBuiltInWebcam(d.Name))
            ?? devices.FirstOrDefault(d => d.IsUsb)
            ?? devices.FirstOrDefault();
    }

    private static bool LooksLikeBuiltInWebcam(string name) =>
        name.Contains("IR Camera", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Integrated", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Webcam", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("摄像头", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads all native video types from a device without starting a stream.</summary>
    public static DeviceFormatProbe ProbeModes(CaptureDeviceInfo device, IAppLog log)
    {
        using var lease = MediaFoundationRuntime.Acquire();
        Exception? last = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            IMFMediaSource? source = null;
            IMFSourceReader? reader = null;
            try
            {
                using var devices = MediaFactory.MFEnumVideoDeviceSources();
                var activate = FindActivate(devices, device);
                if (activate is null)
                    return new DeviceFormatProbe(device, Array.Empty<CaptureMode>(), 0, "设备当前未连接");

                source = activate.ActivateObject<IMFMediaSource>();
                reader = MediaFactory.MFCreateSourceReaderFromMediaSource(source, null!);
                reader.SetStreamSelection(SourceReaderIndex.AllStreams, false);
                reader.SetStreamSelection(SourceReaderIndex.FirstVideoStream, true);

                var modes = new List<CaptureMode>();
                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var rawCount = 0;
                for (var index = 0; ; index++)
                {
                    IMFMediaType mediaType;
                    try
                    {
                        mediaType = reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, index);
                    }
                    catch (SharpGenException)
                    {
                        break; // MF_E_NO_MORE_TYPES
                    }

                    using (mediaType)
                    {
                        rawCount++;
                        var parsed = Parse(mediaType, index);
                        if (parsed is null) continue;
                        if (seenKeys.Add(parsed.Key)) modes.Add(parsed);
                    }
                }

                log.DebugCatalog(device.Name, rawCount, modes.Count);
                return new DeviceFormatProbe(device, modes, rawCount);
            }
            catch (Exception ex)
            {
                last = ex;
                if (!IsTransientOpenError(ex) || attempt == 4) break;
                Thread.Sleep(250 * (attempt + 1));
            }
            finally
            {
                try { reader?.Dispose(); } catch { }
                try { source?.Shutdown(); } catch { }
                try { source?.Dispose(); } catch { }
            }
        }

        var message = last is not null ? DescribeError(last) : "未知错误";
        log.Warn($"探测采集卡“{device.Name}”的格式失败：{message}");
        return new DeviceFormatProbe(device, Array.Empty<CaptureMode>(), 0, message);
    }

    internal static IMFActivate? FindActivate(IMFActivateCollection devices, CaptureDeviceInfo device)
    {
        IMFActivate? nameFallback = null;
        foreach (var item in devices)
        {
            string link = "";
            string name = "";
            try { link = item.GetString(CaptureDeviceAttributeKeys.SourceTypeVidcapSymbolicLink) ?? ""; } catch { }
            try { name = item.GetString(CaptureDeviceAttributeKeys.FriendlyName) ?? ""; } catch { }
            if (!string.IsNullOrWhiteSpace(device.SymbolicLink) &&
                string.Equals(link, device.SymbolicLink, StringComparison.OrdinalIgnoreCase))
                return item;
            if (nameFallback is null && string.Equals(name, device.Name, StringComparison.OrdinalIgnoreCase))
                nameFallback = item;
        }
        return nameFallback;
    }

    internal static CaptureMode? Parse(IMFMediaType type, int index)
    {
        uint width = 0, height = 0, num = 0, den = 0, parNum = 1, parDen = 1;
        try { MediaFactory.MFGetAttributeSize(type, MediaTypeAttributeKeys.FrameSize, out width, out height); } catch { return null; }
        try { MediaFactory.MFGetAttributeRatio(type, MediaTypeAttributeKeys.FrameRate, out num, out den); } catch { }
        try { MediaFactory.MFGetAttributeRatio(type, MediaTypeAttributeKeys.PixelAspectRatio, out parNum, out parDen); } catch { }
        if (width == 0 || height == 0 || num == 0) return null;
        if (den == 0) den = 1;
        if (parNum == 0 || parDen == 0) { parNum = 1; parDen = 1; }

        var subtype = Guid.Empty;
        try { subtype = type.GetGUID(MediaTypeAttributeKeys.Subtype); } catch { }
        var format = MapFormat(subtype);
        var matrix = TryGetUInt32(type, MediaTypeAttributeKeys.YuvMatrix);
        var range = TryGetUInt32(type, MediaTypeAttributeKeys.VideoNominalRange);
        var avgBitrate = TryGetUInt32(type, MediaTypeAttributeKeys.AvgBitrate);

        return new CaptureMode
        {
            AverageBitrate = avgBitrate is > 0 ? avgBitrate.Value : null,
            NativeIndex = index,
            Width = (int)width,
            Height = (int)height,
            FrameRateNumerator = (int)num,
            FrameRateDenominator = (int)den,
            PixelAspectNumerator = (int)parNum,
            PixelAspectDenominator = (int)parDen,
            Format = format,
            NativeSubtype = subtype.ToString("D"),
            DetectedColorSpace = MapMatrix(matrix),
            DetectedColorRange = MapRange(range),
        };
    }

    private static uint? TryGetUInt32(IMFAttributes attributes, Guid key)
    {
        try { return attributes.GetUInt32(key); }
        catch { return null; }
    }

    private static ColorSpaceKind MapMatrix(uint? value) => value switch
    {
        1 => ColorSpaceKind.Bt709,
        2 => ColorSpaceKind.Bt601,
        3 => ColorSpaceKind.Smpte240M,
        4 or 5 => ColorSpaceKind.Bt2020,
        _ => ColorSpaceKind.Unknown,
    };

    private static ColorRangeKind MapRange(uint? value) => value switch
    {
        1 => ColorRangeKind.Full,
        2 => ColorRangeKind.Limited,
        _ => ColorRangeKind.Unknown,
    };

    public static VideoFormatKind MapFormat(Guid subtype)
    {
        if (subtype == VideoFormatGuids.Mjpg) return VideoFormatKind.Mjpeg;
        if (subtype == VideoFormatGuids.H264 || subtype == VideoFormatGuids.H264Es) return VideoFormatKind.H264;
        if (subtype == VideoFormatGuids.Hevc || subtype == VideoFormatGuids.HevcEs) return VideoFormatKind.Hevc;
        if (subtype == VideoFormatGuids.NV12) return VideoFormatKind.Nv12;
        if (subtype == VideoFormatGuids.YUY2) return VideoFormatKind.Yuy2;
        if (subtype == VideoFormatGuids.Rgb24) return VideoFormatKind.Rgb24;
        if (subtype == VideoFormatGuids.Rgb32 || subtype == VideoFormatGuids.Argb32) return VideoFormatKind.Rgb32;
        return VideoFormatKind.Other;
    }
}

internal static class CatalogLogExtensions
{
    public static void DebugCatalog(this IAppLog log, string device, int rawCount, int uniqueCount) =>
        log.Info($"采集卡“{device}”：驱动返回 {rawCount} 个原生类型，去重后 {uniqueCount} 个可用模式。");
}
