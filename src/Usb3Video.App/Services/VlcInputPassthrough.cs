using System.Runtime.InteropServices;
using System.Text;
using Usb3Video.Core.Contracts;

namespace Usb3Video.App.Services;

/// <summary>
/// LibVLC's direct D3D11 video output creates child windows ("VLC video main…", "VLC video output…")
/// below our HwndHost. Those windows are owned by VLC's vout thread and consume real mouse input,
/// so WPF never sees right clicks / drags / edge resizes (subclassing them and forwarding with
/// PostMessage only worked for synthetic messages, not for real hardware mouse input).
///
/// Win32's documented behaviour is that a disabled child window is skipped by hit testing and
/// mouse messages fall through to the enabled parent. Disabling the VLC video child windows makes
/// WindowFromPoint return VideoHost's Static window again; WPF's HwndHost then routes real mouse
/// input to the top-level MainWindow WndProc exactly as in capture/standby playback, so menu,
/// move, proportional resize and cursor hiding all reuse the existing battle-tested path.
/// VLC keeps rendering normally while its child windows are disabled; they are only input windows.
/// Windows are disabled as soon as they appear and re-checked periodically in case VLC recreates them.
/// </summary>
internal sealed class VlcInputPassthrough
{
    private readonly object _gate = new();
    private readonly HashSet<IntPtr> _disabled = new();
    private readonly IAppLog? _log;

    public VlcInputPassthrough(IAppLog? log = null) => _log = log;

    /// <summary>Kept for compatibility with existing call sites; cursor hiding is handled by VideoHost/WPF.</summary>
    public volatile bool HideCursor = true;

    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder buffer, int max);

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnableWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool enable);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    public int Install(IntPtr rootHwnd)
    {
        if (rootHwnd == IntPtr.Zero) return 0;
        var installed = 0;
        EnumChildWindows(rootHwnd, (child, _) =>
        {
            try
            {
                var name = new StringBuilder(128);
                if (GetClassName(child, name, name.Capacity) <= 0) return true;
                if (!name.ToString().StartsWith("VLC video", StringComparison.OrdinalIgnoreCase)) return true;
                if (!IsWindowEnabled(child)) return true;
                // Do not gate on EnableWindow's BOOL return value: for cross-thread child windows
                // it proved unreliable here even though the window did become disabled. Verify
                // the resulting state directly instead.
                EnableWindow(child, false);
                if (IsWindowEnabled(child)) return true;
                installed++;
                bool first;
                lock (_gate) first = _disabled.Add(child);
                if (first)
                    _log?.Info($"VLC 视频子窗口已禁用鼠标命中：hwnd=0x{child.ToInt64():X} class={name}（输入交还播放器顶层窗口）");
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        return installed;
    }

    /// <summary>Forget disabled windows when a playback session ends. Windows themselves are left untouched;
    /// LibVLC destroys them with the media player. New sessions get fresh calls to <see cref="Install"/>.</summary>
    public void Reset()
    {
        lock (_gate) _disabled.Clear();
    }
}
