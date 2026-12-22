using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Usb3Video.App.Controls;

/// <summary>
/// Native child window that owns the DXGI swap chain. WPF's HwndHost makes this window
/// hit-test transparent to the top-level WPF window, so all real mouse interaction (move,
/// resize, context menu) is handled by MainWindow's top-level WndProc hook instead.
/// </summary>
public sealed class VideoHost : HwndHost
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipChildren = 0x02000000;
    private const int WsClipSiblings = 0x04000000;
    private const int WmEraseBackground = 0x0014;
    private const int WmSetCursor = 0x0020;

    private IntPtr _hwnd;

    public IntPtr VideoHandle => _hwnd;

    /// <summary>When true the child window suppresses its own cursor while the player hides it.</summary>
    public bool CursorHidden { get; set; }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        var width = Math.Max(1, (int)ActualWidth);
        var height = Math.Max(1, (int)ActualHeight);
        _hwnd = CreateWindowEx(
            0,
            "STATIC",
            "",
            WsChild | WsVisible | WsClipChildren | WsClipSiblings,
            0, 0, width, height,
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException("无法创建视频承载窗口。");
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (hwnd.Handle != IntPtr.Zero) DestroyWindow(hwnd.Handle);
        _hwnd = IntPtr.Zero;
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WmEraseBackground:
                handled = true;
                return new IntPtr(1);
            case WmSetCursor:
                if (CursorHidden)
                {
                    SetCursor(IntPtr.Zero);
                    handled = true;
                    return new IntPtr(1);
                }
                break;
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);
}
