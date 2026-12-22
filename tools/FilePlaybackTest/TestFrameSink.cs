using System.Diagnostics;
using Usb3Video.Core.Models;

namespace FilePlaybackTest;

/// <summary>
/// Headless IVideoFrameSink used by the test harness. It records every RenderCpu call,
/// keeps the first and an optional N-th frame, and writes PNGs. No WPF / D3D dependency.
/// </summary>
internal sealed class TestFrameSink : IVideoFrameSink
{
    private readonly object _sync = new();
    private readonly Stopwatch _clock;
    private readonly string _name;

    private long _frameCount;
    private double _firstFrameMs = double.NaN;
    private double _lastFrameMs = double.NaN;
    private double _maxGapMs;
    private VideoFrameInfo? _firstInfo;
    private VideoFrameInfo _lastInfo;
    private int _firstPitch;
    private int _lastPitch;
    private byte[]? _firstFrame;
    private byte[]? _nthFrame;
    private VideoFrameInfo? _nthInfo;
    private int _nthPitch;
    private int _nthFrameIndex = -1;
    private readonly List<(long Index, int Width, int Height, int Pitch, FramePixelFormat Format)> _sizeChanges = new();
    private long _lastBytes;
    private bool _disposed;

    public TestFrameSink(string name, Stopwatch clock)
    {
        _name = name;
        _clock = clock;
    }

    public string Name => _name;

    /// <summary>1-based frame number to keep as the "Nth frame" snapshot; -1 disables.</summary>
    public int NthFrameIndex
    {
        get { lock (_sync) return _nthFrameIndex; }
        set { lock (_sync) _nthFrameIndex = value; }
    }

    public long FrameCount => Interlocked.Read(ref _frameCount);

    public long LastSpanBytes
    {
        get { lock (_sync) return _lastBytes; }
    }

    public double FirstFrameMs { get { lock (_sync) return _firstFrameMs; } }
    public double LastFrameMs { get { lock (_sync) return _lastFrameMs; } }
    public double MaxGapMs { get { lock (_sync) return _maxGapMs; } }
    public VideoFrameInfo? FirstInfo { get { lock (_sync) return _firstInfo; } }
    public VideoFrameInfo LastInfo { get { lock (_sync) return _lastInfo; } }
    public int FirstPitch { get { lock (_sync) return _firstPitch; } }
    public int LastPitch { get { lock (_sync) return _lastPitch; } }
    public bool HasNthFrame { get { lock (_sync) return _nthFrame != null; } }
    public (long Index, int Width, int Height, int Pitch, FramePixelFormat Format)[] SizeChanges
    {
        get { lock (_sync) return _sizeChanges.ToArray(); }
    }

    public double SpanSeconds
    {
        get
        {
            lock (_sync)
            {
                if (double.IsNaN(_firstFrameMs) || double.IsNaN(_lastFrameMs)) return 0;
                return Math.Max(0, (_lastFrameMs - _firstFrameMs) / 1000.0);
            }
        }
    }

    public bool RenderCpu(ReadOnlySpan<byte> bgra, int rowPitch, VideoFrameInfo frame)
    {
        var nowMs = _clock.Elapsed.TotalMilliseconds;
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(TestFrameSink));
            if (frame.PixelFormat != FramePixelFormat.Bgra32)
                throw new InvalidOperationException($"expected Bgra32, got {frame.PixelFormat}");
            if (rowPitch < frame.Width * 4)
                throw new InvalidOperationException($"rowPitch {rowPitch} < width*4 {frame.Width * 4}");
            if (bgra.Length < rowPitch * frame.Height)
                throw new InvalidOperationException($"span {bgra.Length} < rowPitch*height {rowPitch * frame.Height}");

            _frameCount++;
            if (double.IsNaN(_firstFrameMs))
            {
                _firstFrameMs = nowMs;
                _firstInfo = frame;
                _firstPitch = rowPitch;
                _firstFrame = bgra.ToArray();
            }
            else
            {
                var gap = nowMs - _lastFrameMs;
                if (gap > _maxGapMs) _maxGapMs = gap;
            }

            _lastFrameMs = nowMs;
            _lastPitch = rowPitch;
            _lastInfo = frame;
            _lastBytes = bgra.Length;

            if (_sizeChanges.Count == 0 ||
                _sizeChanges[^1].Width != frame.Width || _sizeChanges[^1].Height != frame.Height ||
                _sizeChanges[^1].Pitch != rowPitch)
            {
                _sizeChanges.Add((_frameCount, frame.Width, frame.Height, rowPitch, frame.PixelFormat));
            }

            if (_nthFrameIndex == _frameCount)
            {
                _nthFrame = bgra.ToArray();
                _nthInfo = frame;
                _nthPitch = rowPitch;
            }
        }
        return true;
    }

    public (byte B, byte G, byte R, byte A) SampleFirst(int x, int y)
    {
        lock (_sync)
        {
            if (_firstFrame == null || _firstInfo == null) throw new InvalidOperationException("no frame yet");
            var info = _firstInfo.Value;
            if (x < 0 || y < 0 || x >= info.Width || y >= info.Height) throw new ArgumentOutOfRangeException(nameof(x));
            var o = y * _firstPitch + x * 4;
            return (_firstFrame[o], _firstFrame[o + 1], _firstFrame[o + 2], _firstFrame[o + 3]);
        }
    }

    public (byte B, byte G, byte R, byte A) SampleNth(int x, int y)
    {
        lock (_sync)
        {
            if (_nthFrame == null || _nthInfo == null) throw new InvalidOperationException("no Nth frame yet");
            var info = _nthInfo.Value;
            if (x < 0 || y < 0 || x >= info.Width || y >= info.Height) throw new ArgumentOutOfRangeException(nameof(x));
            var o = y * _nthPitch + x * 4;
            return (_nthFrame[o], _nthFrame[o + 1], _nthFrame[o + 2], _nthFrame[o + 3]);
        }
    }

    public void SaveFirstPng(string path)
    {
        byte[] data;
        int pitch;
        VideoFrameInfo info;
        lock (_sync)
        {
            if (_firstFrame == null || _firstInfo == null) throw new InvalidOperationException("no frame yet");
            data = (byte[])_firstFrame.Clone();
            pitch = _firstPitch;
            info = _firstInfo.Value;
        }
        PngWriter.WriteBgra(path, data, info.Width, info.Height, pitch);
    }

    public void SaveNthPng(string path)
    {
        byte[] data;
        int pitch;
        VideoFrameInfo info;
        lock (_sync)
        {
            if (_nthFrame == null || _nthInfo == null) throw new InvalidOperationException("no Nth frame yet");
            data = (byte[])_nthFrame.Clone();
            pitch = _nthPitch;
            info = _nthInfo.Value;
        }
        PngWriter.WriteBgra(path, data, info.Width, info.Height, pitch);
    }

    public void Resize(int width, int height) { }
    public void SetBufferProfile(BufferProfile profile) { }
    public void UpdateColorTransform(ColorTransform color) { }
    public bool RenderGpu(nint texture, uint subresource, VideoFrameInfo frame) => false;
    public void Clear() { }

    public void Dispose()
    {
        lock (_sync) _disposed = true;
        // Snapshots are kept so tests can inspect them after the engine was stopped.
    }
}
