using System.Diagnostics;
using System.IO;
using System.Text;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Services;

namespace Usb3Video.App.Services;

public sealed class FileAppLog : IAppLog
{
    private readonly object _gate = new();
    private readonly string _directory;

    public FileAppLog(string? directory = null)
    {
        _directory = directory ?? AppPaths.LogDirectory;
        try
        {
            Directory.CreateDirectory(_directory);
            CleanupOldLogs();
        }
        catch
        {
            // Logging must never prevent the player from starting.
        }
    }

    public string LogDirectory => _directory;

    public void Info(string message) => Write("INFO", message, null);

    public void Warn(string message) => Write("WARN", message, null);

    public void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private void Write(string level, string message, Exception? exception)
    {
        var builder = new StringBuilder();
        builder.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
            .Append(" [").Append(level).Append("] ")
            .Append(message);
        if (exception is not null)
        {
            builder.AppendLine();
            builder.Append(exception);
        }
        var line = builder.ToString();
        Debug.WriteLine(line);
        lock (_gate)
        {
            try
            {
                var file = Path.Combine(_directory, $"player-{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Disk full or directory unavailable: keep running.
            }
        }
    }

    private void CleanupOldLogs()
    {
        foreach (var file in Directory.EnumerateFiles(_directory, "player-*.log"))
        {
            try
            {
                if (File.GetLastWriteTime(file) < DateTime.Now.AddDays(-21))
                    File.Delete(file);
            }
            catch
            {
                // Best-effort log rotation only.
            }
        }
    }
}
