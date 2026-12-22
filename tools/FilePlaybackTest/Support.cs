using System.Diagnostics;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;
using Usb3Video.FilePlayback;

namespace FilePlaybackTest;

internal sealed class ConsoleAppLog : IAppLog
{
    private readonly object _sync = new();
    private readonly List<string> _lines = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public ConsoleAppLog(string directory) => LogDirectory = directory;

    public string LogDirectory { get; }
    public bool Echo { get; set; } = true;

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? exception = null) =>
        Write("ERROR", message + (exception == null ? "" : " :: " + exception.GetType().Name + ": " + exception.Message));

    private void Write(string level, string message)
    {
        var line = $"[{_clock.ElapsedMilliseconds,6}ms] {level} {message}";
        lock (_sync) _lines.Add(line);
        if (Echo) Console.WriteLine("    " + line);
    }

    public string[] SnapshotLines()
    {
        lock (_sync) return _lines.ToArray();
    }

    public string[] LinesContaining(string text)
    {
        lock (_sync) return _lines.Where(l => l.Contains(text, StringComparison.OrdinalIgnoreCase)).ToArray();
    }
}

/// <summary>Collects engine events independently of any UI thread.</summary>
internal sealed class EngineObserver : IDisposable
{
    private readonly VlcFilePlaybackEngine _engine;
    private readonly object _sync = new();
    private readonly List<LocalMediaInfo> _opened = new();
    private readonly List<string> _failed = new();
    private int _ended;
    private bool _disposed;

    public EngineObserver(VlcFilePlaybackEngine engine)
    {
        _engine = engine;
        _engine.MediaOpened += OnMediaOpened;
        _engine.Ended += OnEnded;
        _engine.Failed += OnFailed;
    }

    public LocalMediaInfo[] Opened { get { lock (_sync) return _opened.ToArray(); } }
    public string[] FailedMessages { get { lock (_sync) return _failed.ToArray(); } }
    public int EndedCount { get { lock (_sync) return _ended; } }

    private void OnMediaOpened(object? sender, LocalMediaInfo info)
    {
        lock (_sync) { if (!_disposed) _opened.Add(info); }
    }

    private void OnEnded(object? sender, EventArgs e)
    {
        lock (_sync) { if (!_disposed) _ended++; }
    }

    private void OnFailed(object? sender, string message)
    {
        lock (_sync) { if (!_disposed) _failed.Add(message); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_sync) _disposed = true;
        _engine.MediaOpened -= OnMediaOpened;
        _engine.Ended -= OnEnded;
        _engine.Failed -= OnFailed;
    }
}

internal static class Wait
{
    public static bool Until(Func<bool> condition, int timeoutMs, int pollMs = 10)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (condition()) return true;
            if (sw.ElapsedMilliseconds >= timeoutMs) return condition();
            Thread.Sleep(pollMs);
        }
    }

    public static bool UntilElapsed(Stopwatch clock, double seconds, Func<bool>? earlyStop = null)
    {
        var sw = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            if (earlyStop != null && earlyStop()) return false;
            Thread.Sleep(5);
        }
        return earlyStop == null || !earlyStop();
    }
}
