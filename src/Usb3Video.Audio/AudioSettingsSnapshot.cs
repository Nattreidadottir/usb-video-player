using Usb3Video.Core.Models;

namespace Usb3Video.Audio;

/// <summary>
/// Immutable, validated snapshot of <see cref="AudioSettings"/> taken in ApplySettings.
/// The public settings object may be mutated later by the UI, so the engine never keeps
/// a reference to it.
/// </summary>
internal readonly record struct AudioSettingsSnapshot(
    bool Enabled,
    string PreferredInputName,
    string InputDeviceId,
    string OutputDeviceId,
    double Volume,
    AudioBufferProfile Buffering)
{
    /// <summary>Friendly-name fragment of the tested capture card's USB audio endpoint.</summary>
    public const string DefaultInputHint = "USB3 Digital Audio";

    public static AudioSettingsSnapshot From(AudioSettings? settings)
    {
        settings ??= new AudioSettings();

        var preferred = (settings.PreferredInputName ?? string.Empty).Trim();
        var inputDeviceId = (settings.InputDeviceId ?? string.Empty).Trim();
        var outputDeviceId = (settings.OutputDeviceId ?? string.Empty).Trim();
        var volume = double.IsFinite(settings.Volume) ? Math.Clamp(settings.Volume, 0d, 1d) : 1d;
        var buffering = Enum.IsDefined(settings.Buffering) ? settings.Buffering : AudioBufferProfile.Balanced;

        return new AudioSettingsSnapshot(settings.Enabled, preferred, inputDeviceId, outputDeviceId, volume, buffering);
    }

    /// <summary>
    /// True when both snapshots select the same audio route and buffer profile. Volume is
    /// excluded because it can be applied to a running pipeline without restarting it.
    /// </summary>
    public bool SamePipeline(in AudioSettingsSnapshot other) =>
        Enabled == other.Enabled
        && string.Equals(PreferredInputName, other.PreferredInputName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(InputDeviceId, other.InputDeviceId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(OutputDeviceId, other.OutputDeviceId, StringComparison.OrdinalIgnoreCase)
        && Buffering == other.Buffering;
}
