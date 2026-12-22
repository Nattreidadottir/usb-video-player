using NAudio.Wave;

namespace Usb3Video.Audio;

/// <summary>
/// Fixed-capacity, frame-aligned FIFO between the WASAPI capture callback and the output
/// (or resampler) read thread. When the capture side outruns playback, the oldest frames are
/// dropped so latency stays bounded and the newest audio wins (instead of blocking the
/// capture thread or growing without limit).
/// </summary>
internal sealed class CaptureRingBuffer : IWaveProvider
{
    private readonly object _sync = new();
    private readonly byte[] _buffer;
    private int _readPos;
    private int _count;
    private long _droppedBytes;

    public CaptureRingBuffer(WaveFormat waveFormat, int capacityBytes)
    {
        WaveFormat = waveFormat ?? throw new ArgumentNullException(nameof(waveFormat));
        int align = Math.Max(1, waveFormat.BlockAlign);
        int alignedCapacity = capacityBytes - capacityBytes % align;
        if (alignedCapacity < align * 4) alignedCapacity = align * 4;
        _buffer = new byte[alignedCapacity];
    }

    public WaveFormat WaveFormat { get; }

    public int CapacityBytes => _buffer.Length;

    /// <summary>Total bytes discarded because the buffer was full.</summary>
    public long DroppedBytes => Interlocked.Read(ref _droppedBytes);

    /// <summary>
    /// Appends captured bytes. Returns the number of oldest bytes dropped to make room
    /// (zero when everything fitted). Only complete frames are kept.
    /// </summary>
    public long Write(byte[] data, int offset, int count)
    {
        int align = Math.Max(1, WaveFormat.BlockAlign);
        if (count > 0) count -= count % align;
        if (count <= 0) return 0;

        long dropped = 0;
        lock (_sync)
        {
            int capacity = _buffer.Length;

            if (count > capacity)
            {
                // The packet alone is larger than the whole ring: keep its newest frames.
                int skip = count - capacity;
                skip -= skip % align;
                offset += skip;
                count -= skip;
                dropped = _count + skip;
                _readPos = 0;
                _count = 0;
            }
            else if (_count + count > capacity)
            {
                int overflow = _count + count - capacity;
                int drop = overflow + (align - overflow % align) % align;
                if (drop > _count) drop = _count;
                _readPos = (_readPos + drop) % capacity;
                _count -= drop;
                dropped += drop;
            }

            if (dropped > 0) Interlocked.Add(ref _droppedBytes, dropped);

            int writePos = (_readPos + _count) % capacity;
            int first = Math.Min(count, capacity - writePos);
            Buffer.BlockCopy(data, offset, _buffer, writePos, first);
            if (first < count) Buffer.BlockCopy(data, offset + first, _buffer, 0, count - first);
            _count += count;
        }

        return dropped;
    }

    /// <summary>Reads up to <paramref name="count"/> bytes without ever blocking; returns 0 when empty.</summary>
    public int Read(byte[] buffer, int offset, int count)
    {
        int align = Math.Max(1, WaveFormat.BlockAlign);
        lock (_sync)
        {
            int toRead = Math.Min(count, _count);
            toRead -= toRead % align;
            if (toRead <= 0) return 0;

            int capacity = _buffer.Length;
            int first = Math.Min(toRead, capacity - _readPos);
            Buffer.BlockCopy(_buffer, _readPos, buffer, offset, first);
            if (first < toRead) Buffer.BlockCopy(_buffer, 0, buffer, offset + first, toRead - first);

            _readPos = (_readPos + toRead) % capacity;
            _count -= toRead;
            return toRead;
        }
    }
}
