using NAudio.MediaFoundation;
using NAudio.Wave;

namespace Usb3Video.Audio;

internal enum PcmSampleKind
{
    Unknown,
    Pcm,
    Float,
}

internal static class AudioFormatUtils
{
    /// <summary>
    /// Resolves the effective PCM sample encoding. Shared-mode endpoint formats are often
    /// <see cref="WaveFormatExtensible"/>; its SubFormat GUID decides between PCM and float.
    /// </summary>
    public static PcmSampleKind GetSampleKind(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.Pcm) return PcmSampleKind.Pcm;
        if (format.Encoding == WaveFormatEncoding.IeeeFloat) return PcmSampleKind.Float;

        if (format is WaveFormatExtensible extensible)
        {
            if (extensible.SubFormat == AudioSubtypes.MFAudioFormat_Float) return PcmSampleKind.Float;
            if (extensible.SubFormat == AudioSubtypes.MFAudioFormat_PCM) return PcmSampleKind.Pcm;
        }

        return PcmSampleKind.Unknown;
    }

    /// <summary>
    /// True when the two formats describe the same in-memory PCM layout, so the capture data
    /// can be handed to the output endpoint without resampling (e.g. standard float vs.
    /// WAVE_FORMAT_EXTENSIBLE float of the same rate/channel count).
    /// </summary>
    public static bool AreEquivalent(WaveFormat a, WaveFormat b)
    {
        if (ReferenceEquals(a, b)) return true;

        var kind = GetSampleKind(a);
        return kind != PcmSampleKind.Unknown
            && kind == GetSampleKind(b)
            && a.SampleRate == b.SampleRate
            && a.Channels == b.Channels
            && a.BitsPerSample == b.BitsPerSample
            && a.BlockAlign == b.BlockAlign;
    }

    public static string Describe(WaveFormat format)
    {
        string kind = GetSampleKind(format) switch
        {
            PcmSampleKind.Pcm => "PCM",
            PcmSampleKind.Float => "float",
            _ => "unknown",
        };
        return $"{format.SampleRate} Hz / {format.Channels} ch / {format.BitsPerSample}-bit {kind}";
    }
}
