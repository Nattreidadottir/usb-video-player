namespace Usb3Video.Core.Models;

public sealed record CaptureDeviceInfo
{
    public string Name { get; init; } = "";
    public string SymbolicLink { get; init; } = "";
    public bool IsUsb { get; init; }

    /// <summary>True for the tested reference card (its product name is "USB3 Video"), used only for labelling.</summary>
    public bool IsTestedDevice { get; init; }

    /// <summary>Devices other than the tested reference are usable but marked experimental until verified on hardware.</summary>
    public bool IsExperimental => !IsTestedDevice;

    public string StableId => !string.IsNullOrWhiteSpace(SymbolicLink) ? SymbolicLink : Name;
}

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault = false);

public sealed record AudioStatus(
    bool IsRunning,
    string Message,
    string? InputName = null,
    string? OutputName = null,
    int SampleRate = 0,
    int Channels = 0,
    long FramesCaptured = 0);

public enum PlaybackPhase
{
    Searching,
    Connecting,
    Playing,
    Reconnecting,
    Error,
    Stopped,
}

/// <summary>Snapshot surfaced by the right-click menu and the settings diagnostics panel.</summary>
public sealed record PlaybackStatus
{
    public PlaybackPhase Phase { get; init; } = PlaybackPhase.Searching;
    public string Headline { get; init; } = "正在查找采集卡…";
    public string? Detail { get; init; }
    public string? DeviceName { get; init; }
    public CaptureMode? Mode { get; init; }
    public string? DecoderName { get; init; }
    public bool IsHardwareDecoding { get; init; }
    public string? ColorSummary { get; init; }
    public bool IsAudioActive { get; init; }
    public string? AudioSummary { get; init; }
    public bool DeviceIsExperimental { get; init; }
    public bool IsTopmost { get; init; }
    public string? GpuName { get; init; }
    public long FramesRendered { get; init; }
    public PlaybackMode PlaybackMode { get; init; } = PlaybackMode.Capture;
    public LocalMediaInfo? LocalMedia { get; init; }
    public bool IsStandbyShowing { get; init; }
    public string? StandbyLabel { get; init; }
}
