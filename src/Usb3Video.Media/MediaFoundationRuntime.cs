using Vortice.MediaFoundation;

namespace Usb3Video.Media;

/// <summary>Reference-counted Media Foundation platform lifetime shared by catalog and capture sessions.</summary>
public static class MediaFoundationRuntime
{
    private static readonly object Gate = new();
    private static int _references;

    public static IDisposable Acquire()
    {
        lock (Gate)
        {
            if (_references == 0)
            {
                var result = MediaFactory.MFStartup();
                result.CheckError();
            }
            _references++;
        }
        return new Lease();
    }

    private sealed class Lease : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (Gate)
            {
                if (_references <= 0) return;
                _references--;
                if (_references == 0)
                {
                    try { MediaFactory.MFShutdown(); } catch { /* process shutdown */ }
                }
            }
        }
    }
}
