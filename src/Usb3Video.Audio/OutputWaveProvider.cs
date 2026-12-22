using System.Buffers.Binary;
using NAudio.Wave;

namespace Usb3Video.Audio;

/// <summary>Monotonic count of output-format PCM sample frames.</summary>
internal sealed class FrameCounter
{
    private long _frames;

    public long Value => Interlocked.Read(ref _frames);

    public void Add(long frames)
    {
        if (frames > 0) Interlocked.Add(ref _frames, frames);
    }
}

/// <summary>
/// Feeds the Media Foundation resampler in small, frame-aligned chunks. A zero-length source
/// read makes <see cref="NAudio.Wave.MediaFoundationResampler"/> treat it as end-of-stream and
/// drain/reset the transform, so brief capture underruns are padded with silence instead.
/// </summary>
internal sealed class ResamplerInputWaveProvider : IWaveProvider
{
    private readonly IWaveProvider _source;
    private readonly int _chunkBytes;

    public ResamplerInputWaveProvider(IWaveProvider source, int chunkMilliseconds = 10)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        WaveFormat = source.WaveFormat;

        int align = Math.Max(1, WaveFormat.BlockAlign);
        long desired = (long)WaveFormat.SampleRate * Math.Max(1, chunkMilliseconds) * align / 1000;
        int aligned = (int)Math.Max(align, desired - desired % align);
        _chunkBytes = Math.Clamp(aligned, align, 1 << 20);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;

        int target = Math.Min(count, _chunkBytes);
        int total = 0;
        while (total < target)
        {
            int read = _source.Read(buffer, offset + total, target - total);
            if (read <= 0) break;
            total += read;
        }

        if (total < target) Array.Clear(buffer, offset + total, target - total);
        return target;
    }
}

/// <summary>
/// Final stage of the playback chain. It pulls from the (resampled) audio source and always
/// fills the buffer requested by <see cref="WasapiOut"/>: NAudio's WasapiOut interprets a
/// zero-length read as end-of-stream and ends playback, so underruns must become silence.
/// It also applies software volume (never the system master volume) and counts the output PCM
/// frames that were actually produced from captured audio.
/// </summary>
internal sealed class OutputWaveProvider : IWaveProvider
{
    private readonly IWaveProvider _source;
    private readonly FrameCounter _frames;
    private readonly int _bytesPerSample;
    private readonly PcmSampleKind _kind;
    private int _volumeBits;

    public OutputWaveProvider(IWaveProvider source, WaveFormat waveFormat, FrameCounter frames, double volume)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        WaveFormat = waveFormat ?? throw new ArgumentNullException(nameof(waveFormat));
        _frames = frames ?? throw new ArgumentNullException(nameof(frames));
        _bytesPerSample = Math.Max(1, waveFormat.BitsPerSample / 8);
        _kind = AudioFormatUtils.GetSampleKind(waveFormat);
        Volume = (float)volume;
    }

    public WaveFormat WaveFormat { get; }

    public PcmSampleKind SampleKind => _kind;

    public float Volume
    {
        get => BitConverter.Int32BitsToSingle(Volatile.Read(ref _volumeBits));
        set => Volatile.Write(ref _volumeBits, BitConverter.SingleToInt32Bits(Math.Clamp(value, 0f, 1f)));
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;

        int total = 0;
        while (total < count)
        {
            int read = _source.Read(buffer, offset + total, count - total);
            if (read <= 0) break;
            total += read;
        }

        if (total < count) Array.Clear(buffer, offset + total, count - total);

        int align = Math.Max(1, WaveFormat.BlockAlign);
        int usable = total - total % align;
        if (usable > 0)
        {
            float volume = Volume;
            if (volume <= 0f) Array.Clear(buffer, offset, usable);
            else if (volume < 0.9999f) ApplyGain(buffer, offset, usable, volume);
            _frames.Add(usable / align);
        }

        // Always hand WasapiOut a full buffer; silence padding keeps a temporary capture
        // underrun from terminating playback.
        return count;
    }

    private void ApplyGain(byte[] buffer, int offset, int count, float volume)
    {
        int end = offset + count;
        switch (_kind)
        {
            case PcmSampleKind.Float:
                if (_bytesPerSample == 4)
                {
                    for (int i = offset; i + 4 <= end; i += 4)
                    {
                        float sample = BinaryPrimitives.ReadSingleLittleEndian(buffer.AsSpan(i, 4));
                        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(i, 4), sample * volume);
                    }
                }
                else if (_bytesPerSample == 8)
                {
                    for (int i = offset; i + 8 <= end; i += 8)
                    {
                        double sample = BinaryPrimitives.ReadDoubleLittleEndian(buffer.AsSpan(i, 8));
                        BinaryPrimitives.WriteDoubleLittleEndian(buffer.AsSpan(i, 8), sample * volume);
                    }
                }
                break;

            case PcmSampleKind.Pcm:
                switch (_bytesPerSample)
                {
                    case 1:
                        for (int i = offset; i < end; i++)
                        {
                            int value = (int)Math.Round((buffer[i] - 128) * (double)volume) + 128;
                            buffer[i] = (byte)Math.Clamp(value, 0, 255);
                        }
                        break;

                    case 2:
                        for (int i = offset; i + 2 <= end; i += 2)
                        {
                            short sample = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i, 2));
                            int value = (int)Math.Round(sample * (double)volume);
                            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i, 2), (short)Math.Clamp(value, short.MinValue, short.MaxValue));
                        }
                        break;

                    case 3:
                        for (int i = offset; i + 3 <= end; i += 3)
                        {
                            int sample = buffer[i] | (buffer[i + 1] << 8) | (buffer[i + 2] << 16);
                            if ((sample & 0x800000) != 0) sample |= unchecked((int)0xFF000000);
                            long scaled = (long)Math.Round(sample * (double)volume);
                            int value = (int)Math.Clamp(scaled, -8388608L, 8388607L);
                            buffer[i] = (byte)value;
                            buffer[i + 1] = (byte)(value >> 8);
                            buffer[i + 2] = (byte)(value >> 16);
                        }
                        break;

                    case 4:
                        for (int i = offset; i + 4 <= end; i += 4)
                        {
                            int sample = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(i, 4));
                            long scaled = (long)Math.Round(sample * (double)volume);
                            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(i, 4), (int)Math.Clamp(scaled, int.MinValue, int.MaxValue));
                        }
                        break;
                }
                break;
        }
    }
}
