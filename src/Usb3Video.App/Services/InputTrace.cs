using System.IO;

namespace Usb3Video.App.Services;

/// <summary>
/// Opt-in mouse/input diagnostics. Enabled by setting the USB3VIDEO_INPUT_LOG environment
/// variable to a writable file path; off by default with no runtime cost beyond a bool check.
/// </summary>
public static class InputTrace
{
    private static readonly string? TracePath = Environment.GetEnvironmentVariable("USB3VIDEO_INPUT_LOG");
    private static readonly object Gate = new();

    public static bool Enabled => !string.IsNullOrWhiteSpace(TracePath);

    public static void Log(string message)
    {
        if (!Enabled) return;
        try
        {
            lock (Gate)
                File.AppendAllText(TracePath!, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostics must never affect input handling.
        }
    }
}
