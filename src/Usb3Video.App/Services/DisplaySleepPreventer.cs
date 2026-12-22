using System.Runtime.InteropServices;
using Usb3Video.Core.Contracts;

namespace Usb3Video.App.Services;

[Flags]
internal enum KeepAwakeReason
{
    None = 0,
    CaptureSignal = 1,
    LocalPlayback = 2,
}

/// <summary>
/// Keeps the display and the system awake while there is something worth watching
/// (capture card signal present, or a local video is being played).
///
/// SetThreadExecutionState's ES_CONTINUOUS state is per calling thread and is cleared when that
/// thread exits. Thread-pool/timer callbacks can hop threads, so a dedicated background thread
/// owns all SetThreadExecutionState calls and holds the state for its entire lifetime.
/// Windows automatically releases the request when the process exits or the thread ends.
/// </summary>
internal sealed class DisplaySleepPreventer : IDisposable
{
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;
    private const uint EsContinuous = 0x80000000;

    private readonly object _gate = new();
    private readonly IAppLog _log;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private KeepAwakeReason _reasons = KeepAwakeReason.None;
    private KeepAwakeReason _appliedReasons = KeepAwakeReason.None;
    private bool _disposed;

    public DisplaySleepPreventer(IAppLog log)
    {
        _log = log;
        _thread = new Thread(ThreadMain)
        {
            Name = "Usb3Video.DisplaySleepPreventer",
            IsBackground = true,
        };
        _thread.Start();
    }

    public void Set(KeepAwakeReason reason, bool active)
    {
        if (reason == KeepAwakeReason.None) return;
        bool changed;
        lock (_gate)
        {
            if (_disposed) return;
            var next = active ? _reasons | reason : _reasons & ~reason;
            changed = next != _reasons;
            _reasons = next;
        }
        if (changed)
        {
            try { _wake.Set(); } catch (ObjectDisposedException) { }
        }
    }

    private void ThreadMain()
    {
        try
        {
            while (true)
            {
                _wake.WaitOne();
                KeepAwakeReason reasons;
                bool disposed;
                lock (_gate)
                {
                    reasons = _reasons;
                    disposed = _disposed;
                }
                if (disposed) break;
                if (reasons == _appliedReasons) continue;
                Apply(reasons);
            }
        }
        catch (Exception ex)
        {
            try { _log.Warn("电源保持线程异常：" + ex.Message); } catch { }
        }
        finally
        {
            try { SetThreadExecutionState(EsContinuous); } catch { }
        }
    }

    private void Apply(KeepAwakeReason reasons)
    {
        var previous = _appliedReasons;
        if (reasons != KeepAwakeReason.None)
        {
            var result = SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired);
            if (result == 0)
            {
                var error = Marshal.GetLastWin32Error();
                _appliedReasons = KeepAwakeReason.None;
                _log.Warn($"请求系统保持唤醒失败（Win32={error}），稍后重试。");
                WaitForRetry();
                try { _wake.Set(); } catch (ObjectDisposedException) { }
                return;
            }
            _appliedReasons = reasons;
            if (previous != reasons)
                _log.Info($"保持系统唤醒：开启（{Describe(reasons)}）→ 系统与显示器不休眠。");
        }
        else
        {
            SetThreadExecutionState(EsContinuous);
            _appliedReasons = KeepAwakeReason.None;
            if (previous != KeepAwakeReason.None)
                _log.Info($"保持系统唤醒：已释放（{Describe(previous)} 结束）→ 恢复系统电源管理。");
        }
    }

    private static void WaitForRetry()
    {
        try { Thread.Sleep(5000); } catch { }
    }

    private static string Describe(KeepAwakeReason reasons)
    {
        var parts = new List<string>(2);
        if ((reasons & KeepAwakeReason.CaptureSignal) != 0) parts.Add("采集卡检测到有效信号");
        if ((reasons & KeepAwakeReason.LocalPlayback) != 0) parts.Add("正在播放本地视频");
        return parts.Count == 0 ? "无" : string.Join("、", parts);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _reasons = KeepAwakeReason.None;
        }
        try { _wake.Set(); } catch (ObjectDisposedException) { }
        if (Thread.CurrentThread != _thread)
        {
            try { _thread.Join(1500); } catch { }
        }
        try { _wake.Dispose(); } catch { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);
}
