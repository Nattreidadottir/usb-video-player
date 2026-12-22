#if FRAME_RATE_BETA
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Usb3Video.Core.Analytics;
using Usb3Video.Core.Models;

namespace Usb3Video.App;

internal readonly record struct PerformanceOverlaySnapshot(
    AppSettings Settings,
    FrameRateReading Reading,
    NativeResolutionReading NativeResolution,
    bool Visible);

/// <summary>
/// Test-build-only, click-through PC-style FPS HUD drawn in a separate transparent top-level
/// window owned by MainWindow. It can be anchored to any corner or top/bottom center, offers
/// several layouts, and optional frame-time / FPS sparkline charts. Never shown over local
/// playback or standby screens; it also hides while the context menu/settings dialogs are open.
/// </summary>
internal sealed class PerformanceOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExLayered = 0x00080000;
    private const int MaxHistory = 120;

    private static readonly FontFamily UiFont = new("Segoe UI, Microsoft YaHei UI, Microsoft YaHei");
    private static readonly FontFamily NumberFont = new("Bahnschrift, Segoe UI, Microsoft YaHei UI");
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Microsoft YaHei UI");
    private static readonly SolidColorBrush PanelBrush = Frozen(Color.FromArgb(232, 11, 16, 27));
    private static readonly SolidColorBrush PanelBorder = Frozen(Color.FromArgb(0x38, 255, 255, 255));
    private static readonly SolidColorBrush WhiteBrush = Frozen(Color.FromRgb(244, 248, 255));
    private static readonly SolidColorBrush MutedBrush = Frozen(Color.FromRgb(158, 174, 198));
    private static readonly SolidColorBrush GreenBrush = Frozen(Color.FromRgb(115, 250, 165));
    private static readonly SolidColorBrush YellowBrush = Frozen(Color.FromRgb(255, 211, 105));
    private static readonly SolidColorBrush RedBrush = Frozen(Color.FromRgb(255, 131, 120));
    private static readonly SolidColorBrush CyanBrush = Frozen(Color.FromRgb(95, 220, 255));
    private static readonly SolidColorBrush FpsChartBrush = Frozen(Color.FromRgb(255, 211, 105));
    private static readonly SolidColorBrush TimeChartBrush = Frozen(Color.FromRgb(95, 220, 255));

    private readonly Window _ownerWindow;
    private readonly Func<PerformanceOverlaySnapshot> _provider;
    private readonly DispatcherTimer _timer;
    private readonly Grid _root;
    private readonly Viewbox _viewbox;
    private readonly Queue<double> _fpsHistory = new(MaxHistory);
    private readonly List<double> _fpsHistoryBuffer = new(MaxHistory);

    private string _visualKey = "";
    private TextBlock? _fpsNumber;
    private TextBlock? _fpsUnit;
    private TextBlock? _stateText;
    private TextBlock? _compactText;
    private TextBlock? _metricsText;
    private TextBlock? _nativeResText;
    private TextBlock[]? _detailLines;
    private Ellipse? _dot;
    private OverlayChartView? _frameTimeChart;
    private OverlayChartView? _fpsChart;
    private bool _shownOnce;
    private double _lastReadingTimestamp;
    private int _lastTotalFrames;
    private bool _closed;

    public PerformanceOverlayWindow(Window ownerWindow, Func<PerformanceOverlaySnapshot> provider)
    {
        _ownerWindow = ownerWindow;
        _provider = provider;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Topmost = false;
        Owner = ownerWindow;
        Title = "USB Video Player FPS Overlay";
        Left = ownerWindow.Left;
        Top = ownerWindow.Top;
        Width = Math.Max(1, ownerWindow.ActualWidth);
        Height = Math.Max(1, ownerWindow.ActualHeight);
        _root = new Grid { Margin = new Thickness(14), IsHitTestVisible = false };
        _viewbox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _root.Children.Add(_viewbox);
        Content = _root;
        SourceInitialized += (_, _) => ApplyClickThroughStyles();
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(90),
        };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        try { _timer.Stop(); } catch { }
        base.OnClosed(e);
    }

    public void Shutdown()
    {
        if (_closed) return;
        try { _timer.Stop(); } catch { }
        try { Close(); } catch { }
    }

    /// <summary>Hide/show immediately when menu/dialog state changes, rather than waiting for the next tick.</summary>
    public void RequestRefresh()
    {
        if (_closed) return;
        if (Dispatcher.CheckAccess()) Tick();
        else Dispatcher.BeginInvoke(Tick);
    }

    public void SyncGeometry()
    {
        if (_closed || !IsVisible) return;
        try
        {
            if (_ownerWindow.WindowState == WindowState.Minimized) return;
            var width = Math.Max(1, _ownerWindow.ActualWidth);
            var height = Math.Max(1, _ownerWindow.ActualHeight);
            if (Math.Abs(Left - _ownerWindow.Left) > 0.1) Left = _ownerWindow.Left;
            if (Math.Abs(Top - _ownerWindow.Top) > 0.1) Top = _ownerWindow.Top;
            if (Math.Abs(Width - width) > 0.1) Width = width;
            if (Math.Abs(Height - height) > 0.1) Height = height;
        }
        catch { }
    }

    private void ApplyClickThroughStyles()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
            style |= WsExTransparent | WsExToolWindow | WsExNoActivate | WsExLayered;
            SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style));
        }
        catch { }
    }

    private void Tick()
    {
        if (_closed) return;
        PerformanceOverlaySnapshot snap;
        try { snap = _provider(); }
        catch { return; }
        if (!snap.Visible || _ownerWindow.WindowState == WindowState.Minimized || !_ownerWindow.IsVisible)
        {
            if (IsVisible) Hide();
            return;
        }

        var settings = snap.Settings.FrameRate;
        SyncGeometry();
        var key = $"{(int)settings.OverlayLayout}|{(int)settings.OverlayChart}";
        if (!string.Equals(key, _visualKey, StringComparison.Ordinal))
        {
            BuildVisuals(settings);
            _visualKey = key;
        }
        ApplyPlacement(settings.OverlayPosition);
        if (!IsVisible)
        {
            Show();
            ApplyClickThroughStyles();
            _shownOnce = true;
            SyncGeometry();
        }
        else if (!_shownOnce)
        {
            ApplyClickThroughStyles();
            _shownOnce = true;
        }
        UpdateVisuals(snap.Reading, snap.NativeResolution, settings);
    }

    private void ApplyPlacement(FrameRateOverlayPosition position)
    {
        var (horizontal, vertical) = position switch
        {
            FrameRateOverlayPosition.TopRight => (HorizontalAlignment.Right, VerticalAlignment.Top),
            FrameRateOverlayPosition.BottomLeft => (HorizontalAlignment.Left, VerticalAlignment.Bottom),
            FrameRateOverlayPosition.BottomRight => (HorizontalAlignment.Right, VerticalAlignment.Bottom),
            FrameRateOverlayPosition.TopCenter => (HorizontalAlignment.Center, VerticalAlignment.Top),
            FrameRateOverlayPosition.BottomCenter => (HorizontalAlignment.Center, VerticalAlignment.Bottom),
            _ => (HorizontalAlignment.Left, VerticalAlignment.Top),
        };
        if (_viewbox.HorizontalAlignment != horizontal) _viewbox.HorizontalAlignment = horizontal;
        if (_viewbox.VerticalAlignment != vertical) _viewbox.VerticalAlignment = vertical;
    }

    private void BuildVisuals(FrameRateMonitorSettings settings)
    {
        _fpsNumber = null; _fpsUnit = null; _stateText = null; _compactText = null; _metricsText = null;
        _nativeResText = null;
        _detailLines = null; _dot = null; _frameTimeChart = null; _fpsChart = null;
        var layout = settings.OverlayLayout;
        var chart = settings.OverlayChart;
        var outer = new Border
        {
            Background = PanelBrush,
            BorderBrush = PanelBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(layout == FrameRateOverlayLayout.Minimal ? 7 : 10),
            Padding = layout switch
            {
                FrameRateOverlayLayout.Minimal => new Thickness(11, 5, 12, 6),
                FrameRateOverlayLayout.Compact => new Thickness(11, 6, 12, 6),
                FrameRateOverlayLayout.Detailed => new Thickness(14, 10, 14, 11),
                _ => new Thickness(13, 9, 13, 10),
            },
            Effect = new DropShadowEffect
            {
                BlurRadius = 14,
                ShadowDepth = 2,
                Direction = 270,
                Opacity = 0.42,
                Color = Colors.Black,
            },
        };

        switch (layout)
        {
            case FrameRateOverlayLayout.Minimal:
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                _dot = MakeDot();
                row.Children.Add(_dot);
                _fpsNumber = MakeText("—", 22, WhiteBrush, NumberFont, FontWeights.SemiBold);
                _fpsNumber.Margin = new Thickness(7, 0, 4, 0);
                row.Children.Add(_fpsNumber);
                _fpsUnit = MakeText("FPS", 11, MutedBrush, NumberFont, FontWeights.SemiBold);
                _fpsUnit.VerticalAlignment = VerticalAlignment.Bottom;
                _fpsUnit.Margin = new Thickness(0, 0, 0, 4);
                row.Children.Add(_fpsUnit);
                _nativeResText = MakeText("", 10, MutedBrush, UiFont, FontWeights.Normal);
                _nativeResText.VerticalAlignment = VerticalAlignment.Center;
                _nativeResText.Margin = new Thickness(10, 0, 2, 0);
                row.Children.Add(_nativeResText);
                outer.Child = row;
                break;
            }
            case FrameRateOverlayLayout.Compact:
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                _dot = MakeDot();
                row.Children.Add(_dot);
                _fpsNumber = MakeText("—", 21, WhiteBrush, NumberFont, FontWeights.SemiBold);
                _fpsNumber.Margin = new Thickness(7, 0, 3, 0);
                row.Children.Add(_fpsNumber);
                _fpsUnit = MakeText("FPS", 10, MutedBrush, NumberFont, FontWeights.SemiBold);
                _fpsUnit.VerticalAlignment = VerticalAlignment.Bottom;
                _fpsUnit.Margin = new Thickness(0, 0, 10, 4);
                row.Children.Add(_fpsUnit);
                _compactText = MakeText("采样中…", 12, MutedBrush, UiFont, FontWeights.Normal);
                _compactText.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(_compactText);
                _nativeResText = MakeText("", 11, CyanBrush, UiFont, FontWeights.Normal);
                _nativeResText.VerticalAlignment = VerticalAlignment.Center;
                _nativeResText.Margin = new Thickness(10, 0, 2, 0);
                row.Children.Add(_nativeResText);
                if (chart != FrameRateOverlayChart.None)
                {
                    var charts = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    if (chart is FrameRateOverlayChart.FrameTime or FrameRateOverlayChart.Both)
                    {
                        var plot = new Sparkline(TimeChartBrush, new[] { 16.667, 33.333 }, "ms") { Width = 92, Height = 27, Margin = new Thickness(2, 0, 0, 0) };
                        _frameTimeChart = new OverlayChartView("", plot, null);
                        charts.Children.Add(_frameTimeChart);
                    }
                    if (chart is FrameRateOverlayChart.Fps or FrameRateOverlayChart.Both)
                    {
                        var plot = new Sparkline(FpsChartBrush, new[] { 30.0, 60.0 }, "fps") { Width = 92, Height = 27, Margin = new Thickness(5, 0, 0, 0) };
                        _fpsChart = new OverlayChartView("", plot, null);
                        charts.Children.Add(_fpsChart);
                    }
                    row.Children.Add(charts);
                }
                outer.Child = row;
                break;
            }
            case FrameRateOverlayLayout.Detailed:
            {
                var stack = new StackPanel { Width = 318 };
                var header = new Grid { Margin = new Thickness(0, 0, 0, 3) };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var brand = MakeText("PERFORMANCE", 9.5, CyanBrush, NumberFont, FontWeights.Bold);
                brand.Margin = new Thickness(0, 0, 0, 0);
                TextBlock? headerRight;
                headerRight = MakeText("实时帧率", 10, MutedBrush, UiFont, FontWeights.Normal);
                headerRight.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(headerRight, 1);
                header.Children.Add(brand);
                header.Children.Add(headerRight);
                _stateText = headerRight;
                stack.Children.Add(header);

                var bigRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
                _dot = MakeDot(5.5);
                _dot.VerticalAlignment = VerticalAlignment.Center;
                _dot.Margin = new Thickness(0, 5, 8, 0);
                bigRow.Children.Add(_dot);
                _fpsNumber = MakeText("—", 38, WhiteBrush, NumberFont, FontWeights.SemiBold);
                _fpsNumber.VerticalAlignment = VerticalAlignment.Center;
                bigRow.Children.Add(_fpsNumber);
                _fpsUnit = MakeText("FPS", 12, MutedBrush, NumberFont, FontWeights.SemiBold);
                _fpsUnit.VerticalAlignment = VerticalAlignment.Bottom;
                _fpsUnit.Margin = new Thickness(5, 0, 0, 7);
                bigRow.Children.Add(_fpsUnit);
                stack.Children.Add(bigRow);

                var details = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
                _detailLines = new TextBlock[4];
                for (var i = 0; i < _detailLines.Length; i++)
                {
                    _detailLines[i] = MakeText(i == 0 ? "等待采样…" : "", 11, i == 0 ? WhiteBrush : MutedBrush, MonoFont, FontWeights.Normal);
                    _detailLines[i].Margin = new Thickness(0, 1, 0, 1);
                    details.Children.Add(_detailLines[i]);
                }
                stack.Children.Add(details);
                _nativeResText = MakeText("", 11, CyanBrush, MonoFont, FontWeights.Normal);
                _nativeResText.Margin = new Thickness(0, 4, 0, 0);
                stack.Children.Add(_nativeResText);
                AddCharts(stack, chart, detailed: true);
                outer.Child = stack;
                break;
            }
            default:
            {
                var stack = new StackPanel { Width = 288 };
                var header = new Grid();
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var fpsRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
                _dot = MakeDot(5);
                _dot.VerticalAlignment = VerticalAlignment.Center;
                _dot.Margin = new Thickness(0, 2, 6, 0);
                fpsRow.Children.Add(_dot);
                _fpsNumber = MakeText("—", 29, WhiteBrush, NumberFont, FontWeights.SemiBold);
                fpsRow.Children.Add(_fpsNumber);
                _fpsUnit = MakeText("FPS", 11, MutedBrush, NumberFont, FontWeights.SemiBold);
                _fpsUnit.VerticalAlignment = VerticalAlignment.Bottom;
                _fpsUnit.Margin = new Thickness(4, 0, 0, 5);
                fpsRow.Children.Add(_fpsUnit);
                Grid.SetColumn(fpsRow, 0);
                header.Children.Add(fpsRow);
                _stateText = MakeText("采样中…", 11, MutedBrush, UiFont, FontWeights.Normal);
                _stateText.HorizontalAlignment = HorizontalAlignment.Right;
                _stateText.VerticalAlignment = VerticalAlignment.Center;
                _stateText.TextTrimming = TextTrimming.CharacterEllipsis;
                _stateText.Margin = new Thickness(8, 0, 0, 0);
                Grid.SetColumn(_stateText, 1);
                header.Children.Add(_stateText);
                stack.Children.Add(header);
                _metricsText = MakeText("帧时 — ms · P95 — ms · 重复 —% · 撕裂 —", 11, MutedBrush, UiFont, FontWeights.Normal);
                _metricsText.Margin = new Thickness(0, 3, 0, 0);
                stack.Children.Add(_metricsText);
                _nativeResText = MakeText("", 11, CyanBrush, UiFont, FontWeights.Normal);
                _nativeResText.Margin = new Thickness(0, 2, 0, 0);
                stack.Children.Add(_nativeResText);
                AddCharts(stack, chart, detailed: false);
                outer.Child = stack;
                break;
            }
        }

        _viewbox.Child = outer;
    }

    private void AddCharts(StackPanel stack, FrameRateOverlayChart chart, bool detailed)
    {
        if (chart == FrameRateOverlayChart.None) return;
        var width = detailed ? 318.0 : 288.0;
        if (chart == FrameRateOverlayChart.Both)
        {
            if (detailed)
            {
                var timePlot = new Sparkline(TimeChartBrush, new[] { 16.667, 33.333 }, "ms") { Height = 32, Margin = new Thickness(0, 2, 0, 0) };
                _frameTimeChart = new OverlayChartView("帧时间", timePlot, "ms");
                _frameTimeChart.Margin = new Thickness(0, 7, 0, 0);
                stack.Children.Add(_frameTimeChart);
                var fpsPlot = new Sparkline(FpsChartBrush, new[] { 30.0, 60.0 }, "fps") { Height = 32, Margin = new Thickness(0, 2, 0, 0) };
                _fpsChart = new OverlayChartView("帧率", fpsPlot, "FPS");
                _fpsChart.Margin = new Thickness(0, 6, 0, 0);
                stack.Children.Add(_fpsChart);
            }
            else
            {
                var grid = new Grid { Margin = new Thickness(0, 7, 0, 0) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var left = new StackPanel();
                var timePlot = new Sparkline(TimeChartBrush, new[] { 16.667, 33.333 }, "ms") { Height = 34, Margin = new Thickness(0, 2, 0, 0) };
                _frameTimeChart = new OverlayChartView("帧时间", timePlot, "ms");
                left.Children.Add(_frameTimeChart);
                grid.Children.Add(left);
                var right = new StackPanel();
                Grid.SetColumn(right, 2);
                var fpsPlot = new Sparkline(FpsChartBrush, new[] { 30.0, 60.0 }, "fps") { Height = 34, Margin = new Thickness(0, 2, 0, 0) };
                _fpsChart = new OverlayChartView("帧率", fpsPlot, "FPS");
                right.Children.Add(_fpsChart);
                grid.Children.Add(right);
                stack.Children.Add(grid);
            }
        }
        else if (chart == FrameRateOverlayChart.FrameTime)
        {
            var plot = new Sparkline(TimeChartBrush, new[] { 16.667, 33.333 }, "ms") { Width = width, Height = detailed ? 46 : 40, Margin = new Thickness(0, 2, 0, 0) };
            _frameTimeChart = new OverlayChartView("帧时间", plot, "ms");
            _frameTimeChart.Margin = new Thickness(0, 7, 0, 0);
            stack.Children.Add(_frameTimeChart);
        }
        else
        {
            var plot = new Sparkline(FpsChartBrush, new[] { 30.0, 60.0 }, "fps") { Width = width, Height = detailed ? 46 : 40, Margin = new Thickness(0, 2, 0, 0) };
            _fpsChart = new OverlayChartView("帧率", plot, "FPS");
            _fpsChart.Margin = new Thickness(0, 7, 0, 0);
            stack.Children.Add(_fpsChart);
        }
    }

    private void UpdateVisuals(FrameRateReading reading, NativeResolutionReading native, FrameRateMonitorSettings settings)
    {
        var hasData = reading.HasEnoughData && !reading.IsStaticScene;
        var active = reading.HasEnoughData && !reading.IsStaticScene && reading.MeasuredFps > 0.05;
        if (reading.TotalFrames == 0 || reading.TimestampSeconds + 0.25 < _lastReadingTimestamp || reading.TotalFrames < _lastTotalFrames)
            _fpsHistory.Clear();
        _lastReadingTimestamp = Math.Max(_lastReadingTimestamp, reading.TimestampSeconds);
        _lastTotalFrames = reading.TotalFrames;
        if (active && settings.OverlayChart != FrameRateOverlayChart.None)
        {
            _fpsHistory.Enqueue(reading.MeasuredFps);
            while (_fpsHistory.Count > MaxHistory) _fpsHistory.Dequeue();
        }

        var accent = !hasData ? MutedBrush : reading.MeasuredFps >= 55 ? GreenBrush : reading.MeasuredFps >= 40 ? YellowBrush : RedBrush;
        if (_dot is not null) _dot.Fill = accent;
        if (_fpsNumber is not null)
        {
            _fpsNumber.Text = hasData ? reading.MeasuredFps.ToString("0.#", CultureInfo.InvariantCulture) : (reading.IsStaticScene ? "—" : "…");
            _fpsNumber.Foreground = hasData ? WhiteBrush : MutedBrush;
        }
        var state = reading.IsStaticScene
            ? reading.LastValidFps > 0.1 ? $"画面静止 · 上次 {reading.LastValidFps:0.#} FPS" : "画面静止"
            : !reading.HasEnoughData ? "采样中…" : "实时帧率";
        if (_stateText is not null) _stateText.Text = state;
        if (_compactText is not null)
        {
            _compactText.Text = reading.IsStaticScene
                ? (reading.LastValidFps > 0.1 ? $"画面静止 · 上次 {reading.LastValidFps:0.#} FPS" : "画面静止")
                : !reading.HasEnoughData ? "采样中…"
                : $"帧时 {reading.AverageFrameTimeMs:0.0} ms · 重复 {reading.DuplicateFramePercent:0}%";
        }
        if (_metricsText is not null)
        {
            _metricsText.Text = reading.HasEnoughData
                ? $"帧时 {reading.AverageFrameTimeMs:0.0} ms · P95 {reading.P95FrameTimeMs:0.0} ms · 重复 {reading.DuplicateFramePercent:0}% · 撕裂 {reading.TornFrames}/{reading.TotalFrames}"
                : "帧时 — ms · P95 — ms · 重复 —% · 撕裂 —";
        }
        if (_detailLines is not null)
        {
            if (!reading.HasEnoughData)
            {
                _detailLines[0].Text = "等待采样…（需要活动画面）";
                _detailLines[1].Text = "";
                _detailLines[2].Text = "";
                _detailLines[3].Text = "";
            }
            else
            {
                _detailLines[0].Text = $"帧时  平均 {reading.AverageFrameTimeMs:0.0} ms  ·  中位 {reading.MedianFrameTimeMs:0.0} ms";
                _detailLines[1].Text = $"      P95 {reading.P95FrameTimeMs:0.0} ms  ·  最小 {reading.MinFrameIntervalMs:0.0} / 最大 {reading.MaxFrameIntervalMs:0.0} ms";
                _detailLines[2].Text = $"重复 {reading.DuplicateFramePercent:0.0}%  ·  撕裂 {reading.TornFrames}/{reading.TotalFrames} ({reading.TornFramePercent:0.0}%)";
                _detailLines[3].Text = $"采集 {reading.SourceCaptureFps:0.0} Hz  ·  独特 {reading.UniqueFrames}/{reading.TotalFrames}  ·  窗口 {reading.WindowSeconds:0.0} s";
            }
        }

        if (_nativeResText is not null)
        {
            if (!settings.NativeResolutionEnabled)
            {
                _nativeResText.Visibility = Visibility.Collapsed;
            }
            else
            {
                _nativeResText.Visibility = Visibility.Visible;
                _nativeResText.Text = FormatNativeResolution(native, settings.OverlayLayout);
            }
        }

        if (_frameTimeChart is not null)
        {
            _frameTimeChart.SetValue(reading.HasEnoughData ? $"{reading.LastFrameIntervalMs:0.0} ms" : "—");
            var values = reading.IsStaticScene || !reading.HasEnoughData ? Array.Empty<double>() : reading.RecentFrameIntervalsMs;
            _frameTimeChart.Plot.SetSeries(values, 40.0);
        }
        if (_fpsChart is not null)
        {
            _fpsChart.SetValue(reading.IsStaticScene ? "静止" : reading.HasEnoughData ? $"{reading.MeasuredFps:0.0} FPS" : "—");
            _fpsHistoryBuffer.Clear();
            _fpsHistoryBuffer.AddRange(_fpsHistory);
            _fpsChart.Plot.SetSeries(_fpsHistoryBuffer, 70.0);
        }
    }

    private static string FormatNativeResolution(NativeResolutionReading native, FrameRateOverlayLayout layout)
    {
        if (!native.HasEstimate)
        {
            var pending = native.IsInsufficientDetail ? "细节不足" : "分析中…";
            return layout == FrameRateOverlayLayout.Detailed ? $"原生分辨率  {pending}" : $"原生 {pending}";
        }
        var value = native.IsOutputResolution
            ? $"{native.EstimatedWidth}×{native.EstimatedHeight}"
            : $"≈ {native.EstimatedWidth}×{native.EstimatedHeight}";
        return layout switch
        {
            FrameRateOverlayLayout.Minimal => $"原生 {value}",
            FrameRateOverlayLayout.Compact => $"原生 {value}",
            FrameRateOverlayLayout.Detailed =>
                $"原生分辨率  {value}  ·  置信度 {native.ConfidenceLabel}  ·  {native.Samples} 帧  ·  实验性",
            _ => $"原生分辨率  {value}（估计 · 置信度 {native.ConfidenceLabel} · 实验性）",
        };
    }

    private static Ellipse MakeDot(double size = 6.5) => new()
    {
        Width = size,
        Height = size,
        Fill = MutedBrush,
        IsHitTestVisible = false,
    };

    private static TextBlock MakeText(string text, double size, Brush brush, FontFamily family, FontWeight weight)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = brush,
            FontFamily = family,
            FontWeight = weight,
            IsHitTestVisible = false,
        };
        TextOptions.SetTextFormattingMode(block, TextFormattingMode.Display);
        return block;
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
}

/// <summary>Optional chart header + sparkline used by the performance HUD.</summary>
internal sealed class OverlayChartView : Grid
{
    public Sparkline Plot { get; }
    private readonly TextBlock? _valueText;

    public OverlayChartView(string title, Sparkline plot, string? unit)
    {
        Plot = plot;
        if (string.IsNullOrEmpty(title))
        {
            Children.Add(plot);
            return;
        }
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = new TextBlock
        {
            Text = title,
            FontSize = 9.5,
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
            Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 172, 190, 214)),
            IsHitTestVisible = false,
        };
        _valueText = new TextBlock
        {
            FontSize = 9.5,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
            Foreground = new SolidColorBrush(Color.FromArgb(0xF0, 228, 237, 250)),
            HorizontalAlignment = HorizontalAlignment.Right,
            IsHitTestVisible = false,
        };
        Grid.SetColumn(_valueText, 1);
        header.Children.Add(label);
        header.Children.Add(_valueText);
        Children.Add(header);
        Grid.SetRow(plot, 1);
        Children.Add(plot);
    }

    public void SetValue(string text)
    {
        if (_valueText is not null) _valueText.Text = text;
    }
}

/// <summary>Small always-on-top sparkline (frame time in ms or FPS history).</summary>
internal sealed class Sparkline : FrameworkElement
{
    private readonly Brush _stroke;
    private readonly double[] _references;
    private readonly string _unit;
    private readonly Typeface _labelTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private double[] _values = Array.Empty<double>();
    private double _yMax = 40.0;

    public Sparkline(Brush stroke, double[] references, string unit)
    {
        _stroke = stroke;
        _references = references;
        _unit = unit;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    public void SetSeries(IReadOnlyList<double> values, double yMax)
    {
        var count = 0;
        for (var i = 0; i < values.Count; i++)
            if (double.IsFinite(values[i]) && values[i] > 0) count++;
        var next = count == 0 ? Array.Empty<double>() : new double[count];
        var j = 0;
        var max = 0.0;
        for (var i = 0; i < values.Count; i++)
        {
            var v = values[i];
            if (!double.IsFinite(v) || v <= 0) continue;
            next[j++] = v;
            if (v > max) max = v;
        }
        var newMax = Math.Max(yMax, max * 1.08);
        if (newMax != _yMax || next.Length != _values.Length)
        {
            _yMax = newMax;
            _values = next;
            InvalidateVisual();
            return;
        }
        var same = true;
        for (var i = 0; i < next.Length; i++)
        {
            if (Math.Abs(next[i] - _values[i]) > 0.0001) { same = false; break; }
        }
        if (same && newMax == _yMax) return;
        _yMax = newMax;
        _values = next;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 2 || height <= 2) return;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0x1C, 255, 255, 255)), null, new Rect(0, 0, width, height), 4, 4);

        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(0x20, 255, 255, 255)), 1.0);
        gridPen.Freeze();
        for (var i = 1; i <= 3; i++)
        {
            var y = height * i / 4.0;
            dc.DrawLine(gridPen, new Point(0, y), new Point(width, y));
        }

        if (_values.Length < 2)
        {
            DrawLabel(dc, "等待数据", new Point(5, Math.Max(1, height / 2 - 6)), 9.0, Color.FromArgb(0xB0, 158, 174, 198), dpi);
            return;
        }

        foreach (var reference in _references)
        {
            if (reference <= 0 || reference >= _yMax) continue;
            var y = height - reference / _yMax * height;
            var refPen = new Pen(new SolidColorBrush(Color.FromArgb(0x70, 170, 190, 220)), 1.0)
            {
                DashStyle = new DashStyle(new[] { 2.0, 2.5 }, 0),
            };
            refPen.Freeze();
            dc.DrawLine(refPen, new Point(0, y), new Point(width, y));
            if (width >= 150)
                DrawLabel(dc, reference.ToString("0.#", CultureInfo.InvariantCulture), new Point(width - 24, Math.Max(0, y - 11)), 8.0, Color.FromArgb(0x90, 184, 202, 226), dpi);
        }

        var strokeColor = _stroke is SolidColorBrush sb ? sb.Color : Color.FromRgb(95, 220, 255);
        var areaGeometry = new StreamGeometry();
        using (var ctx = areaGeometry.Open())
        {
            ctx.BeginFigure(new Point(0, height), true, true);
            for (var i = 0; i < _values.Length; i++)
            {
                var x = i / (double)(_values.Length - 1) * width;
                var y = height - Math.Clamp(_values[i] / _yMax, 0.0, 1.0) * (height - 3) - 1;
                ctx.LineTo(new Point(x, y), true, false);
            }
            ctx.LineTo(new Point(width, height), true, false);
            areaGeometry.Freeze();
        }
        var fill = new LinearGradientBrush(Color.FromArgb(0x60, strokeColor.R, strokeColor.G, strokeColor.B), Color.FromArgb(0x05, strokeColor.R, strokeColor.G, strokeColor.B), 90);
        fill.Freeze();
        dc.DrawGeometry(fill, null, areaGeometry);

        var lineGeometry = new StreamGeometry();
        using (var ctx = lineGeometry.Open())
        {
            var first = true;
            for (var i = 0; i < _values.Length; i++)
            {
                var x = i / (double)(_values.Length - 1) * width;
                var y = height - Math.Clamp(_values[i] / _yMax, 0.0, 1.0) * (height - 3) - 1;
                if (first) { ctx.BeginFigure(new Point(x, y), false, false); first = false; }
                else ctx.LineTo(new Point(x, y), true, true);
            }
            lineGeometry.Freeze();
        }
        var pen = new Pen(_stroke, 1.35) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawGeometry(null, pen, lineGeometry);

        var lastX = width;
        var lastY = height - Math.Clamp(_values[^1] / _yMax, 0.0, 1.0) * (height - 3) - 1;
        dc.DrawEllipse(_stroke, null, new Point(lastX, lastY), 1.8, 1.8);
    }

    private void DrawLabel(DrawingContext dc, string text, Point origin, double size, Color color, double dpi)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            _labelTypeface, size, brush, dpi);
        dc.DrawText(formatted, origin);
    }
}
#endif
