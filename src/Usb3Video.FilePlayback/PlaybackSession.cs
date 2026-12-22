using LibVLCSharp.Shared;
using Usb3Video.Core.Models;

namespace Usb3Video.FilePlayback;

/// <summary>
/// State for one Play() call. Fields in the "guarded" section are protected by
/// <see cref="VlcFilePlaybackEngine"/>'s gate lock (never read outside it unless noted).
/// </summary>
internal sealed class PlaybackSession
{
    public PlaybackSession(long id, string filePath, FilePlaybackOptions options, IVideoFrameSink sink)
    {
        Id = id;
        FilePath = filePath;
        Options = options;
        Sink = sink;
    }

    public long Id { get; }
    public string FilePath { get; }
    public FilePlaybackOptions Options { get; }
    public IVideoFrameSink Sink { get; }

    // Native objects. Set up under the engine's operation lock, cleared by Shutdown.
    public Media? Media;
    public MediaPlayer? Player;

    // Delegates passed to native code must stay reachable for the whole callback lifetime.
    public MediaPlayer.LibVLCVideoFormatCb? FormatCallback;
    public MediaPlayer.LibVLCVideoCleanupCb? CleanupCallback;
    public MediaPlayer.LibVLCVideoLockCb? LockCallback;
    public MediaPlayer.LibVLCVideoUnlockCb? UnlockCallback;
    public MediaPlayer.LibVLCVideoDisplayCb? DisplayCallback;

    // ----- guarded by the engine's gate -----
    public bool Active;                 // callbacks may render
    public bool StopRequested;          // user Stop/Dispose/new Play: suppress Ended/Failed
    public bool EndedClaimed;
    public bool FailedClaimed;
    public bool HasVideoFormat;

    // Format selection. FormatEpoch increases on every format callback; an announcement
    // is only produced for a format that actually delivered a frame.
    public int FormatEpoch;
    public int PendingOpenEpoch = -1;
    public int NotifiedEpoch = -1;
    public Timer? OpenTimer;
    public Timer? WatchdogTimer;
    public string LastNotifiedSignature = "";
    public long FramesAtLastNotification;

    public int OutputWidth;
    public int OutputHeight;
    public int Pitch;
    public int InputWidth;
    public int InputHeight;
    public string InputChroma = "";

    public IntPtr Buffer;
    public int BufferCapacity;
    public readonly List<IntPtr> AllocatedBuffers = new();

    public int SarNum = 1;
    public int SarDen = 1;
    public int FpsNum;
    public int FpsDen;
    public string CodecFourcc = "";
    public double DurationSeconds;

    public long FramesRendered;         // frames handed to sink.RenderCpu (cumulative)
    public long FramesSinkRejected;     // RenderCpu returned false
    public bool SinkErrorLogged;
    public bool PlayingLogged;

    public bool HwDetected;
    public string HwBackend = "";
    public readonly List<string> RecentErrors = new();
}
