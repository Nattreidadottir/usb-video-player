using System.Runtime.InteropServices;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Usb3Video.App.Controls;
using Usb3Video.App.Services;
using Usb3Video.Core.Analytics;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;
using Usb3Video.Core.Services;
using Usb3Video.Media;
using CaptureMode = Usb3Video.Core.Models.CaptureMode;

namespace Usb3Video.App;

public partial class MainWindow : Window
{
    private const int WmSizing = 0x0214;
    private const int WmExitSizeMove = 0x0232;
    private const int WmSysCommand = 0x0112;
    private const int WmNcLeftButtonDoubleClick = 0x00A3;
    private const int WmSetCursor = 0x0020;
    private const int WmCancelMode = 0x001F;
    private const int WmMouseMove = 0x0200;
    private const int WmLeftButtonDown = 0x0201;
    private const int WmLeftButtonUp = 0x0202;
    private const int WmLeftButtonDoubleClick = 0x0203;
    private const int WmRightButtonDown = 0x0204;
    private const int WmRightButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const int WmCaptureChanged = 0x0215;
    private const int ScMaximize = 0xF030;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    private readonly PlaybackCoordinator _coordinator;
    private readonly IAppLog _log;
    private readonly DispatcherTimer _boundsSaveTimer;
    private readonly Style _menuItemStyle;
    private readonly Style _separatorStyle;
    private readonly Style _contextMenuStyle;
    private readonly Style _menuInfoItemStyle;

    private GraphicsDeviceContext? _gfx;
    private D3D11VideoPresenter? _presenter;
    private HwndSource? _hwndSource;
    private double _aspect = AspectMath.DefaultAspect;
    private bool _ready;
    private bool _applyingBounds;
    private bool _openingSettings;
    private bool _menuOpen;
    private bool _eventsHooked;
    private DragMode _dragMode;
    private int _dragEdge;
    private int _dragStartX;
    private int _dragStartY;
    private PixelRect _dragStartRect;
    private IntPtr _dragHwnd;
    private int _hoverEdge;
    private long _lastMenuRequestTick;
    private SignalInfoBannerWindow? _signalInfoBanner;
#if FRAME_RATE_BETA
    private PerformanceOverlayWindow? _performanceOverlay;
#endif

    private enum DragMode
    {
        None,
        Move,
        Resize,
    }

    public MainWindow(PlaybackCoordinator coordinator, IAppLog log)
    {
        _coordinator = coordinator;
        _log = log;
        InitializeComponent();
        Title = "USB Video Player（测试版）";

        _menuItemStyle = (Style)FindResource("PlayerMenuItemStyle");
        _separatorStyle = (Style)FindResource("PlayerMenuSeparatorStyle");
        _contextMenuStyle = (Style)FindResource("PlayerContextMenuStyle");
        _menuInfoItemStyle = (Style)FindResource("PlayerMenuInfoItemStyle");

        _boundsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _boundsSaveTimer.Tick += (_, _) =>
        {
            _boundsSaveTimer.Stop();
            SaveBoundsNow();
        };
        var settings = _coordinator.GetSettingsSnapshot();
        Topmost = settings.Window.Topmost;
        PositionInitialWindow(settings);

        Loaded += OnLoaded;
        VideoHost.SizeChanged += (_, _) => SyncPresenterSize();
        SizeChanged += (_, _) => OnWindowBoundsChanged();
        LocationChanged += (_, _) => OnWindowBoundsChanged();
        PreviewMouseMove += OnPreviewMouseMove;
        MouseLeave += (_, _) => OnMainMouseLeave();
        Activated += (_, _) => RefreshCursorForCurrentPointer();
        Deactivated += (_, _) => OnMainDeactivated();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Normal) RefreshCursorForCurrentPointer();
            else OnMainDeactivated();
            _signalInfoBanner?.SyncGeometry();
            RefreshPerformanceOverlay();
        };
    }

    private void PositionInitialWindow(AppSettings settings)
    {
        var workArea = SystemParameters.WorkArea;
        if (settings.Window.RememberBounds && HasStoredBounds(settings.Window))
        {
            var width = settings.Window.Width!.Value;
            var height = settings.Window.Height!.Value;
            var left = settings.Window.Left!.Value;
            var top = settings.Window.Top!.Value;
            var ratio = width / height;
            if (ratio is >= 0.2 and <= 5.0)
            {
                var virtualWidth = SystemParameters.VirtualScreenWidth;
                var virtualHeight = SystemParameters.VirtualScreenHeight;
                if (width > virtualWidth || height > virtualHeight)
                {
                    var fit = AspectMath.FitInside(Math.Min(width, virtualWidth), Math.Min(height, virtualHeight), ratio);
                    width = fit.Width;
                    height = fit.Height;
                }
                _aspect = ratio;
                Width = Math.Max(200, width);
                Height = Math.Max(120, height);
                var virtualLeft = SystemParameters.VirtualScreenLeft;
                var virtualTop = SystemParameters.VirtualScreenTop;
                Left = Math.Clamp(left, virtualLeft - Width + 120, virtualLeft + virtualWidth - 120);
                Top = Math.Clamp(top, virtualTop, virtualTop + virtualHeight - 80);
                return;
            }
        }

        var (initialWidth, initialHeight) = AspectMath.FitInside(workArea.Width * 0.86, workArea.Height * 0.86, _aspect);
        initialWidth = Math.Max(320, initialWidth);
        initialHeight = initialWidth / _aspect;
        Width = initialWidth;
        Height = initialHeight;
        Left = workArea.Left + (workArea.Width - initialWidth) / 2;
        Top = workArea.Top + (workArea.Height - initialHeight) / 2;
    }

    private static bool HasStoredBounds(WindowSettings window) =>
        window.Left is not null && window.Top is not null && window.Width is not null && window.Height is not null
        && window.Width > 100 && window.Height > 80;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var topLevelHwnd = new WindowInteropHelper(this).Handle;
            _hwndSource = HwndSource.FromHwnd(topLevelHwnd);
            _hwndSource?.AddHook(WndProc);

            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;

            var hostHandle = VideoHost.VideoHandle;
            if (hostHandle == IntPtr.Zero) throw new InvalidOperationException("视频承载窗口尚未创建。");

            var settings = _coordinator.GetSettingsSnapshot();

            _coordinator.DisplayAspectChanged += OnDisplayAspectChanged;
            _coordinator.SettingsChanged += OnSettingsChanged;
            _coordinator.StateChanged += OnCoordinatorStateChanged;
            _coordinator.SignalInfoChanged += OnSignalInfoChanged;
            _eventsHooked = true;

            // Kick probing / audio setup on the coordinator worker before creating the D3D11
            // device and presenter (normally 0.2–0.5 s on the UI thread). Capture itself is
            // opened when AttachVideo is called below, so this only overlaps the independent
            // device enumeration probe with GPU initialization.
            _coordinator.Start();

            _gfx = GraphicsDeviceContext.Create(_log);
            _presenter = new D3D11VideoPresenter(_gfx, hostHandle, settings.Video.Buffering, _log);
            var mode = _coordinator.SelectedMode;
            if (mode is not null)
            {
                _aspect = Math.Clamp(mode.DisplayAspect, 0.2, 5.0);
                _presenter.UpdateColorTransform(ColorResolver.Resolve(mode, settings.Video.ColorSpace, settings.Video.ColorRange));
            }
            ApplyHoverAffordanceToPresenter();
            _presenter.Clear();
            _ready = true;

            _coordinator.AttachVideo(_gfx, _presenter);
            SyncPresenterSize();
            RefreshCursorForCurrentPointer();
#if FRAME_RATE_BETA
            // Creating a second WPF window synchronously inside the owner's Loaded event can
            // re-enter WPF initialization; defer it until the owner's Loaded handler has returned.
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(InitializePerformanceOverlay));
#endif
        }
        catch (Exception ex)
        {
            _log.Error("初始化视频管线失败", ex);
            MessageBox.Show(
                this,
                "无法初始化视频播放管线：\n\n" + ex.Message + "\n\n请确认显卡驱动已正确安装并支持 Direct3D 11。",
                "USB Video Player",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _boundsSaveTimer.Stop();
        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            _dragHwnd = IntPtr.Zero;
            try { ReleaseCapture(); } catch { }
        }
        SaveBoundsNow();
        ForceCursorVisible();

        if (_eventsHooked)
        {
            _coordinator.DisplayAspectChanged -= OnDisplayAspectChanged;
            _coordinator.SettingsChanged -= OnSettingsChanged;
            _coordinator.StateChanged -= OnCoordinatorStateChanged;
            _coordinator.SignalInfoChanged -= OnSignalInfoChanged;
        _eventsHooked = false;
        }
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;

        _signalInfoBanner?.Shutdown();
        _signalInfoBanner = null;
#if FRAME_RATE_BETA
        _performanceOverlay?.Shutdown();
        _performanceOverlay = null;
#endif
        _ready = false;
        try { _coordinator.Dispose(); }
        catch (Exception ex) { _log.Warn("关闭播放协调器时出错：" + ex.Message); }
        try { _presenter?.Dispose(); } catch { }
        _presenter = null;
        try { _gfx?.Dispose(); } catch { }
        _gfx = null;
        base.OnClosed(e);
    }

    private void OnWindowBoundsChanged()
    {
        if (!_ready || _applyingBounds) return;
        SyncPresenterSize();
        _coordinator.EnsureLocalInputPassthrough();
        _signalInfoBanner?.SyncGeometry();
        RefreshPerformanceOverlay();
#if FRAME_RATE_BETA
        _performanceOverlay?.SyncGeometry();
#endif
        if (WindowState != WindowState.Normal) return;
        _boundsSaveTimer.Stop();
        _boundsSaveTimer.Start();
    }

    private void SaveBoundsNow()
    {
        if (!_ready) return;
        var settings = _coordinator.GetSettingsSnapshot();
        if (!settings.Window.RememberBounds) return;
        Rect bounds;
        if (WindowState == WindowState.Normal)
            bounds = new Rect(Left, Top, Width, Height);
        else
            bounds = RestoreBounds;
        if (bounds.Width < 120 || bounds.Height < 80) return;
        _coordinator.UpdateWindowBounds(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
    }

    private void SyncPresenterSize()
    {
        if (!_ready || _presenter is null) return;
        var host = VideoHost.VideoHandle;
        if (host == IntPtr.Zero) return;
        if (GetClientRect(host, out var rect) && rect.Right - rect.Left > 0 && rect.Bottom - rect.Top > 0)
            _presenter.Resize(rect.Right - rect.Left, rect.Bottom - rect.Top);
        _coordinator.EnsureLocalInputPassthrough();
    }

    private void OnDisplayAspectChanged(double aspectValue)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnDisplayAspectChanged(aspectValue));
            return;
        }
        var aspect = Math.Clamp(aspectValue, 0.2, 5.0);
        var changed = Math.Abs(aspect - _aspect) > 0.004;
        _aspect = aspect;
        if (changed) ResizeWindowForAspect();
    }

    private void ResizeWindowForAspect()
    {
        var workArea = SystemParameters.WorkArea;
        var width = Math.Max(Width, 320);
        var height = width / _aspect;
        var maxHeight = workArea.Height * 0.94;
        if (height > maxHeight)
        {
            height = maxHeight;
            width = height * _aspect;
        }

        var centerX = Left + Width / 2;
        var centerY = Top + Height / 2;
        var newLeft = centerX - width / 2;
        var newTop = centerY - height / 2;
        if (centerX >= workArea.Left && centerX <= workArea.Right && centerY >= workArea.Top && centerY <= workArea.Bottom)
        {
            newLeft = Math.Clamp(newLeft, workArea.Left, Math.Max(workArea.Left, workArea.Right - width));
            newTop = Math.Clamp(newTop, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - height));
        }

        _applyingBounds = true;
        try
        {
            Width = width;
            Height = height;
            Left = newLeft;
            Top = newTop;
        }
        finally
        {
            _applyingBounds = false;
        }
        SyncPresenterSize();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (InputTrace.Enabled && msg != WmMouseMove &&
            msg is WmSizing or WmExitSizeMove or WmSysCommand or WmLeftButtonDown or WmLeftButtonUp or WmLeftButtonDoubleClick
                or WmRightButtonDown or WmRightButtonUp or WmContextMenu or WmCaptureChanged or WmCancelMode)
        {
            InputTrace.Log($"MainWindow msg=0x{msg:X4} w=0x{wParam.ToInt64():X} l=0x{lParam.ToInt64():X} drag={_dragMode} edge={_dragEdge}");
        }

        switch (msg)
        {
            case WmSizing:
            {
                var rect = Marshal.PtrToStructure<PixelRect>(lParam);
                var scale = DpiScaleForWindow(hwnd);
                AspectSizing.Enforce(
                    ref rect,
                    wParam.ToInt32() & 0xF,
                    _aspect,
                    (int)Math.Round(320 * scale),
                    (int)Math.Round(180 * scale));
                Marshal.StructureToPtr(rect, lParam, false);
                handled = true;
                return new IntPtr(1);
            }

            case WmExitSizeMove:
                _boundsSaveTimer.Stop();
                SaveBoundsNow();
                break;

            case WmSysCommand:
                if ((wParam.ToInt64() & 0xFFF0) == ScMaximize)
                {
                    handled = true;
                    return IntPtr.Zero;
                }
                break;

            case WmNcLeftButtonDoubleClick:
                handled = true;
                return IntPtr.Zero;

            case WmLeftButtonDown:
                if (_dragMode == DragMode.None) BeginWindowDrag(hwnd, lParam);
                handled = true;
                return IntPtr.Zero;

            case WmLeftButtonDoubleClick:
                handled = true;
                return IntPtr.Zero;

            case WmMouseMove:
                if (_dragMode != DragMode.None)
                {
                    UpdateWindowDrag(lParam);
                    handled = true;
                    return IntPtr.Zero;
                }
                break;

            case WmLeftButtonUp:
                if (_dragMode != DragMode.None)
                {
                    EndWindowDrag();
                    handled = true;
                    return IntPtr.Zero;
                }
                break;

            case WmRightButtonDown:
                handled = true;
                return IntPtr.Zero;

            case WmRightButtonUp:
            case WmContextMenu:
                RequestContextMenuFromInput();
                handled = true;
                return IntPtr.Zero;

            case WmCancelMode:
                if (_dragMode != DragMode.None)
                {
                    ResetDragState();
                    handled = true;
                    return IntPtr.Zero;
                }
                break;

            case WmCaptureChanged:
                if (_dragMode != DragMode.None) ResetDragState();
                break;
        }
        return IntPtr.Zero;
    }

    private void RequestContextMenuFromInput()
    {
        var now = Environment.TickCount64;
        if (_menuOpen || now - _lastMenuRequestTick < 180) return;
        _lastMenuRequestTick = now;
        ShowPlayerMenu();
    }

    private double DpiScaleForWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) hwnd = new WindowInteropHelper(this).Handle;
        var dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96u;
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    private static Cursor CursorForEdge(int edge) => edge switch
    {
        AspectSizing.Left or AspectSizing.Right => Cursors.SizeWE,
        AspectSizing.Top or AspectSizing.Bottom => Cursors.SizeNS,
        AspectSizing.TopLeft or AspectSizing.BottomRight => Cursors.SizeNWSE,
        AspectSizing.TopRight or AspectSizing.BottomLeft => Cursors.SizeNESW,
        _ => Cursors.Arrow,
    };

    private static int HitEdge(Point point, double width, double height, double border)
    {
        if (width <= 0 || height <= 0 || point.X < 0 || point.Y < 0 || point.X >= width || point.Y >= height) return 0;
        var left = point.X < border;
        var right = point.X >= width - border;
        var top = point.Y < border;
        var bottom = point.Y >= height - border;
        if (top && left) return AspectSizing.TopLeft;
        if (top && right) return AspectSizing.TopRight;
        if (bottom && left) return AspectSizing.BottomLeft;
        if (bottom && right) return AspectSizing.BottomRight;
        if (left) return AspectSizing.Left;
        if (right) return AspectSizing.Right;
        if (top) return AspectSizing.Top;
        if (bottom) return AspectSizing.Bottom;
        return 0;
    }

    private static int HitEdgeNative(NativePoint cursor, PixelRect windowRect, int border)
    {
        var left = cursor.X < windowRect.Left + border;
        var right = cursor.X >= windowRect.Right - border;
        var top = cursor.Y < windowRect.Top + border;
        var bottom = cursor.Y >= windowRect.Bottom - border;
        if (top && left) return AspectSizing.TopLeft;
        if (top && right) return AspectSizing.TopRight;
        if (bottom && left) return AspectSizing.BottomLeft;
        if (bottom && right) return AspectSizing.BottomRight;
        if (left) return AspectSizing.Left;
        if (right) return AspectSizing.Right;
        if (top) return AspectSizing.Top;
        if (bottom) return AspectSizing.Bottom;
        return 0;
    }

    private static bool TryGetClientMessageScreenPoint(IntPtr hwnd, IntPtr lParam, out NativePoint screenPoint)
    {
        screenPoint = default;
        if (hwnd == IntPtr.Zero) return false;
        var raw = lParam.ToInt64();
        var point = new NativePoint
        {
            X = unchecked((short)(raw & 0xFFFF)),
            Y = unchecked((short)((raw >> 16) & 0xFFFF)),
        };
        if (!ClientToScreen(hwnd, ref point)) return false;
        screenPoint = point;
        return true;
    }

    private void BeginWindowDrag(IntPtr hwnd, IntPtr lParam)
    {
        if (!GetWindowRect(hwnd, out var windowRect)) return;
        if (!TryGetClientMessageScreenPoint(hwnd, lParam, out var cursor)) return;
        var scale = DpiScaleForWindow(hwnd);
        var border = Math.Max(6, (int)Math.Round(8.0 * scale));
        var edge = HitEdgeNative(cursor, windowRect, border);

        _dragHwnd = hwnd;
        _dragStartX = cursor.X;
        _dragStartY = cursor.Y;
        _dragStartRect = windowRect;
        _dragEdge = edge;
        _dragMode = edge == 0 ? DragMode.Move : DragMode.Resize;
        _lastMenuRequestTick = 0;

        SetHoverEdge(_dragMode == DragMode.Resize ? edge : 0);
        if (_coordinator.GetSettingsSnapshot().Window.AutoHideCursor)
        {
            HideCursorForWindow();
        }
        else
        {
            VideoHost.CursorHidden = false;
            Mouse.OverrideCursor = _dragMode == DragMode.Move ? Cursors.SizeAll : CursorForEdge(edge);
        }
        SetCapture(hwnd);
        InputTrace.Log($"BeginWindowDrag mode={_dragMode} edge={edge} cursor=({cursor.X},{cursor.Y}) rect=({windowRect.Left},{windowRect.Top},{windowRect.Right},{windowRect.Bottom}) border={border}");
    }

    private void UpdateWindowDrag(IntPtr lParam)
    {
        if (_dragHwnd == IntPtr.Zero || !TryGetClientMessageScreenPoint(_dragHwnd, lParam, out var cursor)) return;
        var dx = cursor.X - _dragStartX;
        var dy = cursor.Y - _dragStartY;
        if (_dragMode == DragMode.Move)
        {
            SetWindowPos(
                _dragHwnd,
                IntPtr.Zero,
                _dragStartRect.Left + dx,
                _dragStartRect.Top + dy,
                0, 0,
                SwpNoSize | SwpNoZOrder | SwpNoActivate);
            return;
        }

        var rect = _dragStartRect;
        switch (_dragEdge)
        {
            case AspectSizing.Left: rect.Left += dx; break;
            case AspectSizing.Right: rect.Right += dx; break;
            case AspectSizing.Top: rect.Top += dy; break;
            case AspectSizing.Bottom: rect.Bottom += dy; break;
            case AspectSizing.TopLeft: rect.Left += dx; rect.Top += dy; break;
            case AspectSizing.TopRight: rect.Right += dx; rect.Top += dy; break;
            case AspectSizing.BottomLeft: rect.Left += dx; rect.Bottom += dy; break;
            case AspectSizing.BottomRight: rect.Right += dx; rect.Bottom += dy; break;
            default: return;
        }

        var scale = DpiScaleForWindow(_dragHwnd);
        AspectSizing.Enforce(
            ref rect,
            _dragEdge,
            _aspect,
            (int)Math.Round(320 * scale),
            (int)Math.Round(180 * scale));
        SetWindowPos(
            _dragHwnd,
            IntPtr.Zero,
            rect.Left, rect.Top,
            rect.Right - rect.Left, rect.Bottom - rect.Top,
            SwpNoZOrder | SwpNoActivate);
    }

    private void EndWindowDrag()
    {
        var edge = _dragEdge;
        var mode = _dragMode;
        _dragMode = DragMode.None;
        _dragEdge = 0;
        _dragHwnd = IntPtr.Zero;
        ReleaseCapture();
        InputTrace.Log($"EndWindowDrag mode={mode} edge={edge}");
        RefreshCursorForCurrentPointer();
    }

    private void ResetDragState()
    {
        _dragMode = DragMode.None;
        _dragEdge = 0;
        _dragHwnd = IntPtr.Zero;
        RefreshCursorForCurrentPointer();
    }

    private float HoverThicknessPx()
    {
        var scale = DpiScaleForWindow(new WindowInteropHelper(this).Handle);
        return (float)Math.Max(2.5, 4.0 * scale);
    }

    private void ApplyHoverAffordanceToPresenter()
    {
        _presenter?.SetHoverEdge(_hoverEdge, HoverThicknessPx());
    }

    private void SetHoverEdge(int edge)
    {
        edge = Math.Clamp(edge, 0, AspectSizing.BottomRight);
        if (_hoverEdge == edge)
        {
            ApplyHoverAffordanceToPresenter();
            return;
        }
        _hoverEdge = edge;
        ApplyHoverAffordanceToPresenter();
        if (InputTrace.Enabled) InputTrace.Log($"HoverEdge={_hoverEdge}");
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_ready) return;
        if (_dragMode != DragMode.None || _menuOpen || _openingSettings) return;
        UpdateHoverFromPoint(e.GetPosition(this));
    }

    private void UpdateHoverFromPoint(Point point)
    {
        var edge = HitEdge(point, ActualWidth, ActualHeight, 8.0);
        if (edge != _hoverEdge) SetHoverEdge(edge);
        if (_dragMode != DragMode.None || _menuOpen || _openingSettings) return;
        if (_coordinator.GetSettingsSnapshot().Window.AutoHideCursor)
            HideCursorForWindow();
        else
            ShowCursorForWindow(edge);
    }

    private void OnMainMouseLeave()
    {
        if (_dragMode != DragMode.None) return;
        SetHoverEdge(0);
        if (!_menuOpen && !_openingSettings) ForceCursorVisible();
    }

    private void OnMainDeactivated()
    {
        if (_dragMode == DragMode.None)
        {
            SetHoverEdge(0);
            ForceCursorVisible();
        }
    }

    private void OnSettingsChanged(string reason)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnSettingsChanged(reason));
            return;
        }
        var settings = _coordinator.GetSettingsSnapshot();
        Topmost = settings.Window.Topmost;
        RefreshCursorForCurrentPointer();
        RefreshPerformanceOverlay();
    }

    private void OnCoordinatorStateChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnCoordinatorStateChanged);
            return;
        }
        // State changes feed the menu; aspect changes arrive through DisplayAspectChanged.
        RefreshPerformanceOverlay();
    }

    private void OnSignalInfoChanged(SignalInfo info)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnSignalInfoChanged(info));
            return;
        }
        if (!_ready || _openingSettings) return;
        try
        {
            _signalInfoBanner ??= new SignalInfoBannerWindow(this);
            _signalInfoBanner.ShowInfo(info);
        }
        catch (Exception ex)
        {
            _log.Warn("显示信号信息提示失败：" + ex.Message);
        }
    }

    private void RefreshPerformanceOverlay()
    {
#if FRAME_RATE_BETA
        _performanceOverlay?.RequestRefresh();
#endif
    }

#if FRAME_RATE_BETA
    private void InitializePerformanceOverlay()
    {
        if (!_ready || _performanceOverlay is not null) return;
        try
        {
            _performanceOverlay = new PerformanceOverlayWindow(this, GetPerformanceOverlaySnapshot);
            _performanceOverlay.RequestRefresh();
        }
        catch (Exception ex)
        {
            _log.Warn("初始化帧率叠加层失败（不影响监测与播放）：" + ex.Message);
            _performanceOverlay = null;
        }
    }
#endif

    private void HideCursorForWindow()
    {
        VideoHost.CursorHidden = true;
        Mouse.OverrideCursor = Cursors.None;
    }

    private void ShowCursorForWindow(int edge)
    {
        VideoHost.CursorHidden = false;
        Mouse.OverrideCursor = edge == 0 ? null : CursorForEdge(edge);
    }

    private void ForceCursorVisible()
    {
        VideoHost.CursorHidden = false;
        Mouse.OverrideCursor = null;
    }

    /// <summary>
    /// Re-evaluates cursor visibility and edge affordance from the real cursor position.
    /// Used after menus/dialogs close, after a drag ends, when settings change, and on activation.
    /// </summary>
    private void RefreshCursorForCurrentPointer()
    {
        if (!_ready || _dragMode != DragMode.None) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && GetCursorPos(out var point) && GetWindowRect(hwnd, out var rect))
        {
            var scale = DpiScaleForWindow(hwnd);
            var x = (point.X - rect.Left) / scale;
            var y = (point.Y - rect.Top) / scale;
            if (x >= 0 && y >= 0 && x < ActualWidth && y < ActualHeight)
            {
                UpdateHoverFromPoint(new Point(x, y));
                return;
            }
        }
        SetHoverEdge(0);
        if (!_menuOpen && !_openingSettings) ForceCursorVisible();
    }

    private void ShowPlayerMenu()
    {
        if (!_ready || _menuOpen) return;
        SetHoverEdge(0);
        ForceCursorVisible();
        var menu = BuildContextMenu();
        menu.Placement = PlacementMode.MousePoint;
        menu.PlacementTarget = this;
        menu.Opened += (_, _) =>
        {
            _menuOpen = true;
            ForceCursorVisible();
            RefreshPerformanceOverlay();
        };
        menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            RefreshCursorForCurrentPointer();
            RefreshPerformanceOverlay();
        };
        menu.IsOpen = true;
    }

    private ContextMenu BuildContextMenu()
    {
        var settings = _coordinator.GetSettingsSnapshot();
        var status = _coordinator.Status;
        var probe = _coordinator.Probe;
        var modes = probe?.Modes ?? Array.Empty<CaptureMode>();
        var current = status.Mode ?? _coordinator.SelectedMode;
        var devices = _coordinator.Devices;
        var selectedDevice = _coordinator.CurrentDevice;
        var notice = _coordinator.Notice;

        var menu = new ContextMenu
        {
            Style = _contextMenuStyle,
            Placement = PlacementMode.MousePoint,
            PlacementTarget = this,
        };

        menu.Items.Add(BuildStatusBlock(status, current, notice));
        menu.Items.Add(MakeSeparator());

        menu.Items.Add(MakeItem("最小化", false, false, () => WindowState = WindowState.Minimized));
        menu.Items.Add(MakeItem("窗口置顶", true, settings.Window.Topmost, () =>
            _coordinator.UpdateSettings(s => s.Window.Topmost = !s.Window.Topmost, "topmost")));

        menu.Items.Add(MakeSeparator());
        if (status.PlaybackMode == PlaybackMode.LocalFile)
        {
            menu.Items.Add(MakeItem("退出播放本地文件", false, false, _coordinator.ExitLocalPlayback));
            menu.Items.Add(MakeItem("选择其他本地文件…", false, false, OpenLocalFileDialog));
            menu.Items.Add(BuildLocalDecoderMenu(settings));
            menu.Items.Add(MakeSeparator());
            menu.Items.Add(MakeItem("软件设置…", false, false, OpenSettingsDialog));
        }
        else
        {
            menu.Items.Add(MakeItem("播放本地文件…", false, false, OpenLocalFileDialog));
            menu.Items.Add(MakeSeparator());
            menu.Items.Add(BuildCaptureMenu(settings, status, modes, current, devices, selectedDevice));
            menu.Items.Add(MakeItem("待机画面设置…", false, false, OpenStandbyGalleryDialog));
            var alwaysShowCapture = MakeItem("始终显示采集画面（不进入待机）", true, !settings.Standby.Enabled, () =>
                _coordinator.UpdateSettings(s => s.Standby.Enabled = !s.Standby.Enabled, "standby-mode"));
            alwaysShowCapture.ToolTip = "勾选后即使采集卡无信号或全黑，也始终直接显示采集卡输出，不切换到待机画面。";
            menu.Items.Add(alwaysShowCapture);
            menu.Items.Add(MakeItem("软件设置…", false, false, OpenSettingsDialog));
#if FRAME_RATE_BETA
            menu.Items.Add(BuildFrameRateMenu(settings));
#endif
        }

        menu.Items.Add(MakeSeparator());
        menu.Items.Add(MakeItem("退出软件", false, false, Close));
        return menu;
    }

    private MenuItem BuildStatusBlock(PlaybackStatus status, CaptureMode? current, string notice)
    {
        var panel = new StackPanel { Margin = new Thickness(7, 6, 8, 4), MaxWidth = 380 };
        var headlineColor = status.Phase switch
        {
            PlaybackPhase.Playing => Hex("#84E3AA"),
            PlaybackPhase.Error or PlaybackPhase.Reconnecting => Hex("#F0BE7C"),
            _ => Hex("#B7C5DB"),
        };
        panel.Children.Add(new TextBlock
        {
            Text = (status.Phase == PlaybackPhase.Playing ? "● " : "○ ") + status.Headline,
            Foreground = headlineColor,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
        });
        if (status.PlaybackMode == PlaybackMode.LocalFile)
        {
            var info = status.LocalMedia;
            if (info is not null)
            {
                var fpsText = info.SourceFrameRate > 0.01 ? $" · 源帧率 {info.SourceFrameRate:0.##} fps" : "";
                panel.Children.Add(InfoLine($"本地文件  {info.FileName}", Hex("#DDE5F2"), new Thickness(0, 3, 0, 0)));
                panel.Children.Add(InfoLine($"画面  {info.Width}×{info.Height}{fpsText}", Hex("#B7C3D6")));
                var codec = string.IsNullOrWhiteSpace(info.CodecLabel) ? "" : $" · {info.CodecLabel}";
                panel.Children.Add(InfoLine("解码  " + info.DecoderLabel + codec, Hex("#B7C3D6")));
                if (info.DurationSeconds > 0)
                    panel.Children.Add(InfoLine($"时长  {TimeSpan.FromSeconds(info.DurationSeconds):hh\\:mm\\:ss}", Hex("#B7C3D6")));
            }
            if (!string.IsNullOrWhiteSpace(status.Detail))
                panel.Children.Add(InfoLine(status.Detail, Hex("#E7C58E"), new Thickness(0, 3, 0, 0)));
        }
        else
        {
            if (current is not null)
                panel.Children.Add(InfoLine(current.DisplayName, Hex("#DDE5F2"), new Thickness(0, 3, 0, 0)));
            if (status.DeviceIsExperimental)
                panel.Children.Add(InfoLine("设备  该设备为实验性支持（尚未实机验证）", Hex("#E7C58E")));
            if (status.IsStandbyShowing)
            {
                panel.Children.Add(InfoLine("待机  采集卡无信号 · 正在显示待机画面" +
                    (string.IsNullOrWhiteSpace(status.StandbyLabel) ? "" : "（" + status.StandbyLabel + "）"), Hex("#9CC8FF")));
            }
            if (!string.IsNullOrWhiteSpace(status.DecoderName))
                panel.Children.Add(InfoLine("解码  " + status.DecoderName, Hex("#B7C3D6")));
            if (!string.IsNullOrWhiteSpace(status.ColorSummary))
                panel.Children.Add(InfoLine("色彩  " + status.ColorSummary, Hex("#B7C3D6")));
#if FRAME_RATE_BETA
            AppendFrameRateSummary(panel, status);
#endif
        }
        if (!string.IsNullOrWhiteSpace(status.AudioSummary))
            panel.Children.Add(InfoLine("音频  " + status.AudioSummary, status.IsAudioActive ? Hex("#A9C4E3") : Hex("#DBBF94")));
        if (!string.IsNullOrWhiteSpace(status.Detail))
            panel.Children.Add(InfoLine(status.Detail, Hex("#E7C58E"), new Thickness(0, 3, 0, 0)));
        if (!string.IsNullOrWhiteSpace(notice))
            panel.Children.Add(InfoLine(notice, Hex("#E7C58E"), new Thickness(0, 3, 0, 0)));

        return new MenuItem
        {
            Header = new Border { Background = Brushes.Transparent, Child = panel },
            Style = _menuInfoItemStyle,
            Focusable = false,
            IsHitTestVisible = false,
        };
    }

    private static TextBlock InfoLine(string text, Brush foreground, Thickness? margin = null) => new()
    {
        Text = text,
        Foreground = foreground,
        FontSize = 11.5,
        TextWrapping = TextWrapping.Wrap,
        Margin = margin ?? new Thickness(0, 2, 0, 0),
    };

    private MenuItem BuildCaptureMenu(
        AppSettings settings,
        PlaybackStatus status,
        IReadOnlyList<CaptureMode> modes,
        CaptureMode? current,
        IReadOnlyList<CaptureDeviceInfo> devices,
        CaptureDeviceInfo? selectedDevice)
    {
        var capture = MakeItem("采集卡参数", false, false, null);
        capture.Items.Add(MakeItem("自动选择（推荐）", true, string.IsNullOrWhiteSpace(settings.Video.ModeKey), _coordinator.SelectAutomaticMode));
        capture.Items.Add(MakeSeparator());

        var deviceMenu = MakeItem("设备", false, false, null);
        if (devices.Count == 0)
            deviceMenu.Items.Add(MakeItem("未检测到视频输入设备", false, false, null, enabled: false));
        foreach (var device in devices)
        {
            var isCurrent = selectedDevice is not null &&
                string.Equals(device.StableId, selectedDevice.StableId, StringComparison.OrdinalIgnoreCase);
            var captured = device;
            var item = MakeItem(
                device.Name + (device.IsTestedDevice ? "（已测试）" : "（实验性）"),
                true,
                isCurrent,
                () => _coordinator.SelectDevice(captured));
            if (device.IsExperimental)
                item.ToolTip = "标注“实验性”的设备尚未实机验证；如遇异常请在“设备”中切换其他视频输入设备。";
            deviceMenu.Items.Add(item);
        }
        if (devices.Any(d => d.IsExperimental))
        {
            deviceMenu.Items.Add(MakeSeparator());
            deviceMenu.Items.Add(MakeItem("标注“实验性”的设备尚未实机验证，如遇异常请切换其他设备", false, false, null, enabled: false));
        }
        capture.Items.Add(deviceMenu);

        var resolutionMenu = MakeItem("分辨率", false, false, null);
        var fpsMenu = MakeItem("帧率", false, false, null);
        var formatMenu = MakeItem("视频格式", false, false, null);
        if (modes.Count == 0 || current is null)
        {
            var waiting = MakeItem("尚未探测到格式", false, false, null, enabled: false);
            resolutionMenu.Items.Add(waiting);
            fpsMenu.Items.Add(MakeItem("尚未探测到格式", false, false, null, enabled: false));
            formatMenu.Items.Add(MakeItem("尚未探测到格式", false, false, null, enabled: false));
        }
        else
        {
            foreach (var group in modes
                         .GroupBy(m => (m.Width, m.Height))
                         .OrderByDescending(g => (long)g.Key.Width * g.Key.Height)
                         .ThenByDescending(g => g.Key.Width))
            {
                var width = group.Key.Width;
                var height = group.Key.Height;
                var target = ModeSelection.WithResolution(modes, current, width, height);
                resolutionMenu.Items.Add(MakeItem(
                    $"{width}×{height}",
                    true,
                    current.Width == width && current.Height == height,
                    target is null ? null : () => _coordinator.SelectMode(target),
                    enabled: target is not null));
            }

            foreach (var group in ModeSelection.FilterFrameRates(modes, current.Width, current.Height, current.Format)
                         .GroupBy(m => Math.Round(m.FrameRate, 2))
                         .OrderByDescending(g => g.Key))
            {
                var representative = group.OrderBy(m => m.NativeIndex).First();
                var target = ModeSelection.WithFrameRate(modes, current, representative.FrameRateNumerator, representative.FrameRateDenominator);
                fpsMenu.Items.Add(MakeItem(
                    representative.FrameRateLabel,
                    true,
                    Math.Abs(current.FrameRate - representative.FrameRate) < 0.02,
                    target is null ? null : () => _coordinator.SelectMode(target),
                    enabled: target is not null));
            }

            foreach (var group in ModeSelection.FilterFormats(modes, current.Width, current.Height)
                         .GroupBy(m => m.Format)
                         .OrderByDescending(g => ModeSelection.FormatPriority(g.Key)))
            {
                var format = group.Key;
                var target = ModeSelection.WithFormat(modes, current, format);
                formatMenu.Items.Add(MakeItem(
                    format.ToDisplayName(),
                    true,
                    current.Format == format,
                    target is null ? null : () => _coordinator.SelectMode(target),
                    enabled: target is not null));
            }
        }
        capture.Items.Add(resolutionMenu);
        capture.Items.Add(fpsMenu);
        capture.Items.Add(formatMenu);
        capture.Items.Add(MakeSeparator());

        var shaderManaged = current is null || current.Format is VideoFormatKind.Mjpeg or VideoFormatKind.H264 or VideoFormatKind.Hevc or VideoFormatKind.Nv12;
        var autoSpace = current is not null ? ColorResolver.Resolve(current, ColorSpacePreference.Auto, ColorRangePreference.Auto).Space.Label() : "";
        var colorSpaceMenu = MakeItem("色彩空间", false, false, null);
        if (!shaderManaged)
            colorSpaceMenu.Items.Add(MakeItem("当前 RGB 路径由 GPU 自动转换", false, false, null, enabled: false));
        colorSpaceMenu.Items.Add(MakeItem(
            string.IsNullOrEmpty(autoSpace) ? "自动" : $"自动（{autoSpace}）",
            true,
            settings.Video.ColorSpace == ColorSpacePreference.Auto,
            () => _coordinator.UpdateSettings(s => s.Video.ColorSpace = ColorSpacePreference.Auto, "color")));
        colorSpaceMenu.Items.Add(MakeItem("BT.709", true, settings.Video.ColorSpace == ColorSpacePreference.Bt709,
            () => _coordinator.UpdateSettings(s => s.Video.ColorSpace = ColorSpacePreference.Bt709, "color"), shaderManaged));
        colorSpaceMenu.Items.Add(MakeItem("BT.601", true, settings.Video.ColorSpace == ColorSpacePreference.Bt601,
            () => _coordinator.UpdateSettings(s => s.Video.ColorSpace = ColorSpacePreference.Bt601, "color"), shaderManaged));
        colorSpaceMenu.Items.Add(MakeItem("BT.2020", true, settings.Video.ColorSpace == ColorSpacePreference.Bt2020,
            () => _coordinator.UpdateSettings(s => s.Video.ColorSpace = ColorSpacePreference.Bt2020, "color"), shaderManaged));
        capture.Items.Add(colorSpaceMenu);

        var autoRange = current is not null ? ColorResolver.Resolve(current, ColorSpacePreference.Auto, ColorRangePreference.Auto).Range.Label() : "";
        var colorRangeMenu = MakeItem("色彩范围", false, false, null);
        if (!shaderManaged)
            colorRangeMenu.Items.Add(MakeItem("当前 RGB 路径由 GPU 自动转换", false, false, null, enabled: false));
        colorRangeMenu.Items.Add(MakeItem(
            string.IsNullOrEmpty(autoRange) ? "自动" : $"自动（{autoRange}）",
            true,
            settings.Video.ColorRange == ColorRangePreference.Auto,
            () => _coordinator.UpdateSettings(s => s.Video.ColorRange = ColorRangePreference.Auto, "color")));
        colorRangeMenu.Items.Add(MakeItem("有限范围（16–235）", true, settings.Video.ColorRange == ColorRangePreference.Limited,
            () => _coordinator.UpdateSettings(s => s.Video.ColorRange = ColorRangePreference.Limited, "color"), shaderManaged));
        colorRangeMenu.Items.Add(MakeItem("全范围（0–255）", true, settings.Video.ColorRange == ColorRangePreference.Full,
            () => _coordinator.UpdateSettings(s => s.Video.ColorRange = ColorRangePreference.Full, "color"), shaderManaged));
        capture.Items.Add(colorRangeMenu);
        capture.Items.Add(MakeSeparator());

        var decoderMenu = MakeItem("解码方式", false, false, null);
        foreach (var value in Enum.GetValues<DecoderPreference>())
        {
            var captured = value;
            decoderMenu.Items.Add(MakeItem(value.Label(), true, settings.Video.Decoder == value,
                () => _coordinator.UpdateSettings(s => s.Video.Decoder = captured, "decoder")));
        }
        capture.Items.Add(decoderMenu);

        var bufferMenu = MakeItem("缓冲策略", false, false, null);
        foreach (var value in Enum.GetValues<BufferProfile>())
        {
            var captured = value;
            bufferMenu.Items.Add(MakeItem(value.Label(), true, settings.Video.Buffering == value,
                () => _coordinator.UpdateSettings(s => s.Video.Buffering = captured, "buffering")));
        }
        capture.Items.Add(bufferMenu);
        capture.Items.Add(MakeSeparator());
        capture.Items.Add(MakeItem("重新探测采集卡", false, false, _coordinator.RequestReconnect));
        return capture;
    }

    private MenuItem BuildLocalDecoderMenu(AppSettings settings)
    {
        var decoderMenu = MakeItem("本地播放解码", false, false, null);
        foreach (var value in Enum.GetValues<DecoderPreference>())
        {
            var captured = value;
            decoderMenu.Items.Add(MakeItem(
                value == DecoderPreference.SoftwareOnly ? "仅软件解码" : "自动（硬件解码优先，失败时回退）",
                true,
                settings.Video.Decoder == value,
                () => _coordinator.UpdateSettings(s => s.Video.Decoder = captured, "decoder")));
        }
        return decoderMenu;
    }

    private void OpenLocalFileDialog()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择本地视频文件（不会关联系统文件类型）",
            Filter = "常见视频文件|*.mp4;*.m4v;*.mkv;*.webm;*.avi;*.mov;*.wmv;*.flv;*.ts;*.m2ts;*.mpg;*.mpeg;*.3gp;*.ogv;*.vob|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) == true)
            _coordinator.PlayLocalFile(dialog.FileName);
    }

    private void OpenStandbyGalleryDialog()
    {
        SetHoverEdge(0);
        ForceCursorVisible();
        _openingSettings = true;
        RefreshPerformanceOverlay();
        try
        {
            var dialog = new StandbySettingsWindow(_coordinator) { Owner = this };
            dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            _log.Warn("打开待机画面设置失败：" + ex.Message);
            MessageBox.Show(this, "无法打开待机画面设置：\n" + ex.Message, "USB Video Player",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _openingSettings = false;
            RefreshCursorForCurrentPointer();
            RefreshPerformanceOverlay();
        }
    }

#if FRAME_RATE_BETA
    private void AppendFrameRateSummary(Panel panel, PlaybackStatus status)
    {
        var settings = _coordinator.GetSettingsSnapshot();
        if (!settings.FrameRate.Enabled)
        {
            panel.Children.Add(InfoLine("帧率监测  已关闭（测试版功能）", Hex("#B7C3D6")));
            return;
        }
        if (status.IsStandbyShowing || _coordinator.SignalStatus.Presence != SignalPresence.Present)
        {
            panel.Children.Add(InfoLine("帧率监测  等待采集卡有效信号…", Hex("#B7C3D6")));
            return;
        }
        var reading = _coordinator.FrameRateReading;
        string state;
        if (reading.IsStaticScene)
            state = reading.LastValidFps > 0.1
                ? $"画面静止（暂停更新，上次 {reading.LastValidFps:F1} fps）"
                : "画面静止（无法可靠测帧）";
        else if (!reading.HasEnoughData)
            state = "采样中…";
        else
            state = $"{reading.MeasuredFps:F1} fps · 帧时 {reading.AverageFrameTimeMs:F1} ms · 重复帧 {reading.DuplicateFramePercent:F0}%";
        panel.Children.Add(InfoLine("帧率监测  " + state, Hex("#9CD8F5")));
        if (reading.HasEnoughData && !reading.IsStaticScene)
        {
            panel.Children.Add(InfoLine(
                $"  帧时 P95 {reading.P95FrameTimeMs:F1} ms · 撕裂帧 {reading.TornFrames}/{reading.TotalFrames} · 采集 {reading.SourceCaptureFps:F1} Hz",
                Hex("#B7C3D6")));
        }
        if (settings.FrameRate.NativeResolutionEnabled)
        {
            var native = _coordinator.NativeResolutionReading;
            var nativeText = !settings.FrameRate.Enabled
                ? "需启用帧率监测"
                : native.HasEstimate
                    ? $"{native.EstimateLabel}（实验性估计 · 置信度 {native.ConfidenceLabel}）"
                    : native.IsInsufficientDetail ? "细节不足，暂无法判断" : "分析中…";
            panel.Children.Add(InfoLine("原生分辨率  " + nativeText, Hex("#C4B5FD")));
        }
    }

    private MenuItem BuildFrameRateMenu(AppSettings settings)
    {
        var menu = MakeItem("帧率监测（测试版）", false, false, null);
        var reading = _coordinator.FrameRateReading;
        if (!settings.FrameRate.Enabled)
        {
            menu.Items.Add(MakeItem("帧率监测已关闭", false, false, null, enabled: false));
        }
        else if (reading.IsStaticScene)
        {
            menu.Items.Add(MakeItem("画面静止，暂停统计（上次 " + $"{reading.LastValidFps:F1} fps）", false, false, null, enabled: false));
        }
        else if (!reading.HasEnoughData)
        {
            menu.Items.Add(MakeItem("采样中…（需要约 1 秒以上活动画面）", false, false, null, enabled: false));
        }
        else
        {
            menu.Items.Add(MakeItem($"实测帧率  {reading.MeasuredFps:F1} fps", false, false, null, enabled: false));
            menu.Items.Add(MakeItem($"平均帧时  {reading.AverageFrameTimeMs:F1} ms · 中位 {reading.MedianFrameTimeMs:F1} ms · P95 {reading.P95FrameTimeMs:F1} ms", false, false, null, enabled: false));
            menu.Items.Add(MakeItem($"重复帧  {reading.DuplicateFramePercent:F1}% · 撕裂帧  {reading.TornFrames}/{reading.TotalFrames}（{reading.TornFramePercent:F1}%）", false, false, null, enabled: false));
            menu.Items.Add(MakeItem($"采集采样  {reading.SourceCaptureFps:F1} Hz · 窗口 {reading.WindowSeconds:F1} s · 独特帧 {reading.UniqueFrames}", false, false, null, enabled: false));
        }
        if (settings.FrameRate.NativeResolutionEnabled)
        {
            var native = _coordinator.NativeResolutionReading;
            var nativeLine = !settings.FrameRate.Enabled
                ? "原生分辨率  需启用帧率监测"
                : native.HasEstimate
                    ? $"原生分辨率  {native.EstimateLabel}（实验性估计 · 置信度 {native.ConfidenceLabel} · {native.Samples} 帧）"
                    : native.IsInsufficientDetail
                        ? "原生分辨率  细节不足，暂无法判断（需要带纹理的活动画面）"
                        : "原生分辨率  分析中…（约需 1–2 秒）";
            menu.Items.Add(MakeItem(nativeLine, false, false, null, enabled: false));
        }
        menu.Items.Add(MakeSeparator());
        menu.Items.Add(MakeItem("启用帧率监测", true, settings.FrameRate.Enabled,
            () => _coordinator.UpdateSettings(s => s.FrameRate.Enabled = !s.FrameRate.Enabled, "framerate")));
        menu.Items.Add(MakeItem("分析游戏原生分辨率（实验性）", true, settings.FrameRate.NativeResolutionEnabled,
            () => _coordinator.UpdateSettings(s => s.FrameRate.NativeResolutionEnabled = !s.FrameRate.NativeResolutionEnabled, "framerate")));
        menu.Items.Add(MakeItem("显示帧率叠加层（HUD）", true, settings.FrameRate.OverlayEnabled,
            () => _coordinator.UpdateSettings(s => s.FrameRate.OverlayEnabled = !s.FrameRate.OverlayEnabled, "framerate-overlay")));
        var positionMenu = MakeItem("叠加层位置", false, false, null);
        foreach (var value in Enum.GetValues<FrameRateOverlayPosition>())
        {
            var captured = value;
            positionMenu.Items.Add(MakeItem(OverlayPositionLabel(value), true, settings.FrameRate.OverlayPosition == value,
                () => _coordinator.UpdateSettings(s => s.FrameRate.OverlayPosition = captured, "framerate-overlay")));
        }
        menu.Items.Add(positionMenu);
        var layoutMenu = MakeItem("叠加层布局", false, false, null);
        foreach (var value in Enum.GetValues<FrameRateOverlayLayout>())
        {
            var captured = value;
            layoutMenu.Items.Add(MakeItem(OverlayLayoutLabel(value), true, settings.FrameRate.OverlayLayout == value,
                () => _coordinator.UpdateSettings(s => s.FrameRate.OverlayLayout = captured, "framerate-overlay")));
        }
        menu.Items.Add(layoutMenu);
        var chartMenu = MakeItem("叠加层图表", false, false, null);
        foreach (var value in Enum.GetValues<FrameRateOverlayChart>())
        {
            var captured = value;
            chartMenu.Items.Add(MakeItem(OverlayChartLabel(value), true, settings.FrameRate.OverlayChart == value,
                () => _coordinator.UpdateSettings(s => s.FrameRate.OverlayChart = captured, "framerate-overlay")));
        }
        menu.Items.Add(chartMenu);
        menu.Items.Add(MakeSeparator());
        var windowMenu = MakeItem("统计窗口", false, false, null);
        foreach (var seconds in new[] { 2.0, 3.0, 5.0 })
        {
            var captured = seconds;
            windowMenu.Items.Add(MakeItem($"{seconds:0} 秒", true, Math.Abs(settings.FrameRate.WindowSeconds - seconds) < 0.01,
                () => _coordinator.UpdateSettings(s => s.FrameRate.WindowSeconds = captured, "framerate")));
        }
        menu.Items.Add(windowMenu);
        var sensitivityMenu = MakeItem("灵敏度", false, false, null);
        foreach (var value in Enum.GetValues<FrameRateSensitivity>())
        {
            var captured = value;
            var label = value switch
            {
                FrameRateSensitivity.Low => "低（更抗噪）",
                FrameRateSensitivity.High => "高（更灵敏）",
                _ => "标准",
            };
            sensitivityMenu.Items.Add(MakeItem(label, true, settings.FrameRate.Sensitivity == value,
                () => _coordinator.UpdateSettings(s => s.FrameRate.Sensitivity = captured, "framerate")));
        }
        menu.Items.Add(sensitivityMenu);
        menu.Items.Add(MakeItem("重置统计", false, false, _coordinator.ResetFrameRateReading));
        menu.Items.Add(MakeSeparator());
        menu.Items.Add(MakeItem("逐帧比较固定频率采集的独特画面，类 Digital Foundry 帧率分析（实验性）", false, false, null, enabled: false));
        menu.Items.Add(MakeItem("原生分辨率为基于重采样一致性的实验性估计，TAAU / FSR / 棋盘渲染可能影响结果", false, false, null, enabled: false));
        return menu;
    }

    private static string OverlayPositionLabel(FrameRateOverlayPosition value) => value switch
    {
        FrameRateOverlayPosition.TopRight => "右上角",
        FrameRateOverlayPosition.BottomLeft => "左下角",
        FrameRateOverlayPosition.BottomRight => "右下角",
        FrameRateOverlayPosition.TopCenter => "上方居中",
        FrameRateOverlayPosition.BottomCenter => "下方居中",
        _ => "左上角",
    };

    private static string OverlayLayoutLabel(FrameRateOverlayLayout value) => value switch
    {
        FrameRateOverlayLayout.Minimal => "简约（仅 FPS）",
        FrameRateOverlayLayout.Compact => "紧凑（单行）",
        FrameRateOverlayLayout.Detailed => "详细数据",
        _ => "标准卡片",
    };

    private static string OverlayChartLabel(FrameRateOverlayChart value) => value switch
    {
        FrameRateOverlayChart.FrameTime => "帧时间曲线",
        FrameRateOverlayChart.Fps => "帧率曲线",
        FrameRateOverlayChart.Both => "双图（帧时间 + 帧率）",
        _ => "关闭图表",
    };

    private PerformanceOverlaySnapshot GetPerformanceOverlaySnapshot()
    {
        var settings = _coordinator.GetSettingsSnapshot();
        var frameRate = settings.FrameRate;
        var status = _coordinator.Status;
        var show = _ready
            && IsVisible
            && WindowState == WindowState.Normal
            && !_menuOpen
            && !_openingSettings
            && frameRate.Enabled
            && frameRate.OverlayEnabled
            && status.PlaybackMode == PlaybackMode.Capture
            && !status.IsStandbyShowing
            && _coordinator.SignalStatus.Presence == SignalPresence.Present;
        return new PerformanceOverlaySnapshot(settings, _coordinator.FrameRateReading, _coordinator.NativeResolutionReading, show);
    }
#endif

    private MenuItem MakeItem(string header, bool checkable, bool isChecked, Action? onClick, bool enabled = true)
    {
        var item = new MenuItem
        {
            Header = header,
            Style = _menuItemStyle,
            ItemContainerStyle = _menuItemStyle,
            IsCheckable = checkable,
            IsChecked = isChecked,
            IsEnabled = enabled,
        };
        if (onClick is not null && enabled) item.Click += (_, _) => onClick();
        return item;
    }

    private Separator MakeSeparator() => new() { Style = _separatorStyle };

    private static SolidColorBrush Hex(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    private void OpenSettingsDialog()
    {
        SetHoverEdge(0);
        ForceCursorVisible();
        _openingSettings = true;
        RefreshPerformanceOverlay();
        try
        {
            var dialog = new SettingsWindow(_coordinator, _coordinator.GetSettingsSnapshot(), _coordinator.Status)
            {
                Owner = this,
            };
            if (dialog.ShowDialog() == true && dialog.ResultSettings is { } next)
            {
                _coordinator.UpdateSettings(s =>
                {
                    s.Video.Decoder = next.Video.Decoder;
                    s.Video.Buffering = next.Video.Buffering;
                    s.Video.ColorSpace = next.Video.ColorSpace;
                    s.Video.ColorRange = next.Video.ColorRange;

                    s.Audio.Enabled = next.Audio.Enabled;
                    s.Audio.OutputDeviceId = next.Audio.OutputDeviceId;
                    s.Audio.Volume = next.Audio.Volume;
                    s.Audio.Buffering = next.Audio.Buffering;

                    s.Window.Topmost = next.Window.Topmost;
                    s.Window.AutoHideCursor = next.Window.AutoHideCursor;
                    s.Window.RememberBounds = next.Window.RememberBounds;
                    if (!next.Window.RememberBounds)
                    {
                        s.Window.Left = null;
                        s.Window.Top = null;
                        s.Window.Width = null;
                        s.Window.Height = null;
                    }
                }, "settings-dialog");
            }
        }
        finally
        {
            _openingSettings = false;
            RefreshCursorForCurrentPointer();
            RefreshPerformanceOverlay();
        }
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + path + "\"",
                UseShellExecute = true,
            });
        }
        catch
        {
            // Explorer unavailable (rare server core / locked-down session).
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, out PixelRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out PixelRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);

}
