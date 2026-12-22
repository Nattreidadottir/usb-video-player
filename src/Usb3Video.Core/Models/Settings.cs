namespace Usb3Video.Core.Models;

public enum DecoderPreference
{
    Auto = 0,
    SoftwareOnly = 1,
}

public enum BufferProfile
{
    LowLatency = 0,
    Balanced = 1,
    Smooth = 2,
}

public enum ColorSpacePreference
{
    Auto = 0,
    Bt709 = 1,
    Bt601 = 2,
    Bt2020 = 3,
}

public enum ColorRangePreference
{
    Auto = 0,
    Limited = 1,
    Full = 2,
}

public enum AudioBufferProfile
{
    LowLatency = 0,
    Balanced = 1,
    Smooth = 2,
}

public sealed class VideoSettings
{
    /// <summary>
    /// Empty = automatically select an external USB video input (built-in webcams last).
    /// Other capture cards / cameras are supported experimentally.
    /// </summary>
    public string DeviceSymbolicLink { get; set; } = "";
    public string DeviceName { get; set; } = "";

    /// <summary>Empty = recommended mode selected automatically for the connected card.</summary>
    public string ModeKey { get; set; } = "";
    public ColorSpacePreference ColorSpace { get; set; } = ColorSpacePreference.Auto;
    public ColorRangePreference ColorRange { get; set; } = ColorRangePreference.Auto;
    public DecoderPreference Decoder { get; set; } = DecoderPreference.Auto;
    public BufferProfile Buffering { get; set; } = BufferProfile.Balanced;
}

public sealed class AudioSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Friendly-name fragment used by automatic audio input matching (tested card hint).</summary>
    public string PreferredInputName { get; set; } = "USB3";

    /// <summary>
    /// Empty = automatically match an audio capture endpoint (tested card first, then generic
    /// USB/HDMI capture endpoints as an experimental fallback). Otherwise an endpoint device id
    /// chosen in software settings.
    /// </summary>
    public string InputDeviceId { get; set; } = "";

    /// <summary>Empty = Windows default playback endpoint.</summary>
    public string OutputDeviceId { get; set; } = "";
    public double Volume { get; set; } = 1.0;
    public AudioBufferProfile Buffering { get; set; } = AudioBufferProfile.Balanced;
}

public sealed class WindowSettings
{
    public bool Topmost { get; set; }
    public bool AutoHideCursor { get; set; } = true;
    public bool RememberBounds { get; set; } = true;
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
}

public sealed class StandbySettings
{
    /// <summary>True = show a standby screen while the capture card has no signal.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Empty = built-in standby artwork; otherwise a StandbyItem.Id from the standby library.</summary>
    public string ActiveItemId { get; set; } = "";

    /// <summary>How long a blank capture frame must persist before it counts as "no signal".</summary>
    public double BlankThresholdSeconds { get; set; } = 2.0;
}

public sealed class FrameRateMonitorSettings
{
    /// <summary>Frame-rate monitor (included in the beta edition).</summary>
    public bool Enabled { get; set; } = true;
    public double WindowSeconds { get; set; } = 3.0;
    public FrameRateSensitivity Sensitivity { get; set; } = FrameRateSensitivity.Normal;

    /// <summary>Show the HUD over the capture picture (click-through, never shown over local playback/standby).</summary>
    public bool OverlayEnabled { get; set; } = true;

    /// <summary>Experimental estimate of the game's native rendering resolution (shown with the HUD).</summary>
    public bool NativeResolutionEnabled { get; set; } = true;
    public FrameRateOverlayPosition OverlayPosition { get; set; } = FrameRateOverlayPosition.TopLeft;
    public FrameRateOverlayLayout OverlayLayout { get; set; } = FrameRateOverlayLayout.Standard;
    public FrameRateOverlayChart OverlayChart { get; set; } = FrameRateOverlayChart.FrameTime;
}

public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;
    public VideoSettings Video { get; set; } = new();
    public AudioSettings Audio { get; set; } = new();
    public WindowSettings Window { get; set; } = new();
    public StandbySettings Standby { get; set; } = new();
    public FrameRateMonitorSettings FrameRate { get; set; } = new();

    public static AppSettings CreateDefault() => new();

    public AppSettings Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        Video = new VideoSettings
        {
            DeviceSymbolicLink = Video.DeviceSymbolicLink,
            DeviceName = Video.DeviceName,
            ModeKey = Video.ModeKey,
            ColorSpace = Video.ColorSpace,
            ColorRange = Video.ColorRange,
            Decoder = Video.Decoder,
            Buffering = Video.Buffering,
        },
        Audio = new AudioSettings
        {
            Enabled = Audio.Enabled,
            PreferredInputName = Audio.PreferredInputName,
            InputDeviceId = Audio.InputDeviceId,
            OutputDeviceId = Audio.OutputDeviceId,
            Volume = Audio.Volume,
            Buffering = Audio.Buffering,
        },
        Window = new WindowSettings
        {
            Topmost = Window.Topmost,
            AutoHideCursor = Window.AutoHideCursor,
            RememberBounds = Window.RememberBounds,
            Left = Window.Left,
            Top = Window.Top,
            Width = Window.Width,
            Height = Window.Height,
        },
        Standby = new StandbySettings
        {
            Enabled = Standby.Enabled,
            ActiveItemId = Standby.ActiveItemId,
            BlankThresholdSeconds = Standby.BlankThresholdSeconds,
        },
        FrameRate = new FrameRateMonitorSettings
        {
            Enabled = FrameRate.Enabled,
            WindowSeconds = FrameRate.WindowSeconds,
            Sensitivity = FrameRate.Sensitivity,
            OverlayEnabled = FrameRate.OverlayEnabled,
            NativeResolutionEnabled = FrameRate.NativeResolutionEnabled,
            OverlayPosition = FrameRate.OverlayPosition,
            OverlayLayout = FrameRate.OverlayLayout,
            OverlayChart = FrameRate.OverlayChart,
        },
    };

    /// <summary>Repairs missing or out-of-range values after loading user JSON.</summary>
    public void Normalize()
    {
        Video ??= new VideoSettings();
        Audio ??= new AudioSettings();
        Window ??= new WindowSettings();
        Standby ??= new StandbySettings();
        FrameRate ??= new FrameRateMonitorSettings();

        Video.DeviceSymbolicLink ??= "";
        Video.DeviceName ??= "";
        Video.ModeKey ??= "";
        if (!Enum.IsDefined(Video.ColorSpace)) Video.ColorSpace = ColorSpacePreference.Auto;
        if (!Enum.IsDefined(Video.ColorRange)) Video.ColorRange = ColorRangePreference.Auto;
        if (!Enum.IsDefined(Video.Decoder)) Video.Decoder = DecoderPreference.Auto;
        if (!Enum.IsDefined(Video.Buffering)) Video.Buffering = BufferProfile.Balanced;

        Audio.PreferredInputName ??= "USB3";
        Audio.InputDeviceId ??= "";
        Audio.OutputDeviceId ??= "";
        Audio.Volume = double.IsFinite(Audio.Volume) ? Math.Clamp(Audio.Volume, 0d, 1d) : 1d;
        if (!Enum.IsDefined(Audio.Buffering)) Audio.Buffering = AudioBufferProfile.Balanced;

        if (Window.Width is <= 0 or > 100_000) Window.Width = null;
        if (Window.Height is <= 0 or > 100_000) Window.Height = null;
        if (Window.Left is < -100_000 or > 100_000) Window.Left = null;
        if (Window.Top is < -100_000 or > 100_000) Window.Top = null;
        if (Window.Width is null || Window.Height is null || Window.Left is null || Window.Top is null)
        {
            Window.Width = null;
            Window.Height = null;
            Window.Left = null;
            Window.Top = null;
        }
        Standby.ActiveItemId ??= "";
        Standby.BlankThresholdSeconds = double.IsFinite(Standby.BlankThresholdSeconds)
            ? Math.Clamp(Standby.BlankThresholdSeconds, 0.5, 15.0)
            : 2.0;
        if (!Enum.IsDefined(FrameRate.Sensitivity)) FrameRate.Sensitivity = FrameRateSensitivity.Normal;
        if (!Enum.IsDefined(FrameRate.OverlayPosition)) FrameRate.OverlayPosition = FrameRateOverlayPosition.TopLeft;
        if (!Enum.IsDefined(FrameRate.OverlayLayout)) FrameRate.OverlayLayout = FrameRateOverlayLayout.Standard;
        if (!Enum.IsDefined(FrameRate.OverlayChart)) FrameRate.OverlayChart = FrameRateOverlayChart.FrameTime;
        FrameRate.WindowSeconds = double.IsFinite(FrameRate.WindowSeconds)
            ? Math.Clamp(FrameRate.WindowSeconds, 1.0, 10.0)
            : 3.0;
        SchemaVersion = 1;
    }
}

public static class SettingLabels
{
    public static string Label(this DecoderPreference value) => value switch
    {
        DecoderPreference.SoftwareOnly => "仅软件解码",
        _ => "自动（优先硬件解码）",
    };

    public static string Label(this BufferProfile value) => value switch
    {
        BufferProfile.LowLatency => "低延迟（双缓冲 · 立即呈现）",
        BufferProfile.Smooth => "平滑（四缓冲 · 抗抖动）",
        _ => "平衡（三缓冲 · 垂直同步）",
    };

    public static string Label(this ColorSpacePreference value) => value switch
    {
        ColorSpacePreference.Bt601 => "BT.601",
        ColorSpacePreference.Bt709 => "BT.709",
        ColorSpacePreference.Bt2020 => "BT.2020",
        _ => "自动",
    };

    public static string Label(this ColorRangePreference value) => value switch
    {
        ColorRangePreference.Limited => "有限范围（16–235）",
        ColorRangePreference.Full => "全范围（0–255）",
        _ => "自动",
    };

    public static string Label(this AudioBufferProfile value) => value switch
    {
        AudioBufferProfile.LowLatency => "低延迟（约 60 ms）",
        AudioBufferProfile.Smooth => "平滑（约 250 ms）",
        _ => "平衡（约 120 ms）",
    };

    public static string Label(this ColorSpaceKind value) => value switch
    {
        ColorSpaceKind.Bt601 => "BT.601",
        ColorSpaceKind.Bt709 => "BT.709",
        ColorSpaceKind.Bt2020 => "BT.2020",
        ColorSpaceKind.Smpte240M => "SMPTE 240M",
        _ => "未知",
    };

    public static string Label(this ColorRangeKind value) => value switch
    {
        ColorRangeKind.Limited => "有限范围",
        ColorRangeKind.Full => "全范围",
        _ => "未知",
    };
}
