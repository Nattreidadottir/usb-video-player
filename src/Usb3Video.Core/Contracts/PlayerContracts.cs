using Usb3Video.Core.Models;

namespace Usb3Video.Core.Contracts;

public interface IAppLog
{
    string LogDirectory { get; }
    void Info(string message);
    void Warn(string message);
    void Error(string message, Exception? exception = null);
}

public interface IAudioEngine : IDisposable
{
    AudioStatus Status { get; }
    event EventHandler<AudioStatus>? StatusChanged;
    IReadOnlyList<AudioDeviceInfo> GetOutputDevices();
    IReadOnlyList<AudioDeviceInfo> GetInputDevices();
    void ApplySettings(AudioSettings settings);
    void Stop();
}

/// <summary>
/// Host surface handed to future extensions (plugins, overlays, capture automation…).
/// The core player does not depend on any extension implementation.
/// </summary>
public interface IPlayerHost
{
    AppSettings Settings { get; }
    PlaybackStatus Status { get; }
    void UpdateSettings(Action<AppSettings> mutate, string reason);
    void RequestReconnect();
    void ShowNotificationInMenu(string message);
}

/// <summary>Entry point for an extension assembly placed in the extensions directory.</summary>
public interface IPlayerExtension
{
    string Id { get; }
    string DisplayName { get; }
    void Initialize(IPlayerHost host);
    void Shutdown();
}
