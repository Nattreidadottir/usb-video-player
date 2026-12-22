using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Usb3Video.Core.Models;

namespace Usb3Video.App;

/// <summary>
/// TV-style signal information banner shown in the top-right corner of the video for 5 seconds
/// whenever a signal is acquired or the video source / capture mode changes. Implemented as a
/// click-through transparent top-level window owned by MainWindow so it never intercepts the mouse
/// and works over both the D3D11 capture output and the VLC local-file video output.
/// </summary>
internal sealed class SignalInfoBannerWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExLayered = 0x00080000;

    private const double VisibleSeconds = 5.0;
    private const double FadeInSeconds = 0.12;
    private const double FadeOutSeconds = 0.35;

    private static readonly FontFamily UiFont = new("Segoe UI, Microsoft YaHei UI, Microsoft YaHei");
    private static readonly FontFamily NumberFont = new("Bahnschrift, Segoe UI, Microsoft YaHei UI");
    private static readonly SolidColorBrush PanelBrush = Frozen(Color.FromArgb(235, 11, 16, 27));
    private static readonly SolidColorBrush PanelBorder = Frozen(Color.FromArgb(0x44, 255, 255, 255));
    private static readonly SolidColorBrush WhiteBrush = Frozen(Color.FromRgb(244, 248, 255));
    private static readonly SolidColorBrush SoftBrush = Frozen(Color.FromRgb(213, 223, 238));
    private static readonly SolidColorBrush MutedBrush = Frozen(Color.FromRgb(169, 183, 204));
    private static readonly SolidColorBrush AccentBrush = Frozen(Color.FromRgb(95, 220, 255));
    private static readonly SolidColorBrush FormatChipBrush = Frozen(Color.FromArgb(0x33, 77, 163, 255));
    private static readonly SolidColorBrush WarnBrush = Frozen(Color.FromRgb(255, 211, 105));
    private static readonly SolidColorBrush WarnChipBrush = Frozen(Color.FromArgb(0x2E, 255, 211, 105));

    private readonly Window _ownerWindow;
    private readonly Border _card;
    private readonly TextBlock _kindText = new();
    private readonly TextBlock _sourceText = new();
    private readonly TextBlock _resolutionText = new();
    private readonly TextBlock _fpsText = new();
    private readonly TextBlock _formatText = new();
    private readonly TextBlock _bitrateText = new();
    private readonly TextBlock _footerText = new();
    private readonly Border _experimentalBadge;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private bool _closed;

    public SignalInfoBannerWindow(Window ownerWindow)
    {
        _ownerWindow = ownerWindow;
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
        Title = "USB Video Player Signal Info";
        Left = ownerWindow.Left;
        Top = ownerWindow.Top;
        Width = Math.Max(1, ownerWindow.ActualWidth);
        Height = Math.Max(1, ownerWindow.ActualHeight);

        var header = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var kindPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        kindPanel.Children.Add(new Border
        {
            Width = 3,
            Height = 12,
            CornerRadius = new CornerRadius(2),
            Background = AccentBrush,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        _kindText.FontFamily = UiFont;
        _kindText.FontSize = 11;
        _kindText.Foreground = MutedBrush;
        _kindText.VerticalAlignment = VerticalAlignment.Center;
        kindPanel.Children.Add(_kindText);
        Grid.SetColumn(kindPanel, 0);
        header.Children.Add(kindPanel);

        _sourceText.FontFamily = UiFont;
        _sourceText.FontSize = 12;
        _sourceText.FontWeight = FontWeights.SemiBold;
        _sourceText.Foreground = WhiteBrush;
        _sourceText.HorizontalAlignment = HorizontalAlignment.Right;
        _sourceText.VerticalAlignment = VerticalAlignment.Center;
        _sourceText.TextTrimming = TextTrimming.CharacterEllipsis;
        _sourceText.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(_sourceText, 1);
        header.Children.Add(_sourceText);

        var headline = new StackPanel { Orientation = Orientation.Horizontal };
        _resolutionText.FontFamily = NumberFont;
        _resolutionText.FontSize = 29;
        _resolutionText.FontWeight = FontWeights.SemiBold;
        _resolutionText.Foreground = WhiteBrush;
        headline.Children.Add(_resolutionText);
        _fpsText.FontFamily = UiFont;
        _fpsText.FontSize = 16;
        _fpsText.FontWeight = FontWeights.SemiBold;
        _fpsText.Foreground = AccentBrush;
        _fpsText.VerticalAlignment = VerticalAlignment.Bottom;
        _fpsText.Margin = new Thickness(10, 0, 0, 5);
        headline.Children.Add(_fpsText);

        var meta = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        var formatChip = new Border
        {
            Background = FormatChipBrush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _formatText.FontFamily = UiFont;
        _formatText.FontSize = 11.5;
        _formatText.FontWeight = FontWeights.SemiBold;
        _formatText.Foreground = WhiteBrush;
        formatChip.Child = _formatText;
        meta.Children.Add(formatChip);

        _bitrateText.FontFamily = UiFont;
        _bitrateText.FontSize = 12.5;
        _bitrateText.Foreground = SoftBrush;
        _bitrateText.VerticalAlignment = VerticalAlignment.Center;
        _bitrateText.Margin = new Thickness(10, 0, 0, 0);
        meta.Children.Add(_bitrateText);

        _experimentalBadge = new Border
        {
            Background = WarnChipBrush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "实验性设备",
                FontFamily = UiFont,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = WarnBrush,
            },
        };
        meta.Children.Add(_experimentalBadge);

        _footerText.FontFamily = UiFont;
        _footerText.FontSize = 11.5;
        _footerText.Foreground = MutedBrush;
        _footerText.Margin = new Thickness(0, 6, 0, 0);
        _footerText.TextTrimming = TextTrimming.CharacterEllipsis;
        _footerText.TextWrapping = TextWrapping.NoWrap;

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(headline);
        stack.Children.Add(meta);
        stack.Children.Add(_footerText);

        _card = new Border
        {
            Width = 368,
            Background = PanelBrush,
            BorderBrush = PanelBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 11, 16, 11),
            Opacity = 0,
            Child = stack,
        };

        var viewbox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = _card,
        };
        Content = new Grid
        {
            Margin = new Thickness(18),
            IsHitTestVisible = false,
            Children = { viewbox },
        };

        SourceInitialized += (_, _) => ApplyClickThroughStyles();
        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) => Tick();
    }

    public void ShowInfo(SignalInfo info)
    {
        if (_closed) return;
        _kindText.Text = info.SourceKindLabel;
        _sourceText.Text = info.SourceName ?? "";
        _sourceText.Visibility = string.IsNullOrWhiteSpace(info.SourceName) ? Visibility.Collapsed : Visibility.Visible;
        _resolutionText.Text = info.ResolutionLabel;
        _fpsText.Text = info.FrameRateLabel;
        _formatText.Text = string.IsNullOrWhiteSpace(info.FormatLabel) ? "未知格式" : info.FormatLabel;
        _bitrateText.Text = "码率 " + info.BitrateLabel;
        _experimentalBadge.Visibility = info.IsExperimental ? Visibility.Visible : Visibility.Collapsed;

        var footerParts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(info.ColorSummary)) footerParts.Add(info.ColorSummary);
        if (!string.IsNullOrWhiteSpace(info.DecoderSummary)) footerParts.Add(info.DecoderSummary);
        if (!string.IsNullOrWhiteSpace(info.ExtraSummary)) footerParts.Add(info.ExtraSummary);
        _footerText.Text = string.Join(" · ", footerParts);
        _footerText.Visibility = footerParts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        SyncGeometry();
        _clock.Restart();
        _card.Opacity = 0;
        if (!IsVisible) Show();
        if (!_timer.IsEnabled) _timer.Start();
    }

    public void Shutdown()
    {
        if (_closed) return;
        _closed = true;
        try { _timer.Stop(); } catch { }
        try { Close(); } catch { }
    }

    public void SyncGeometry()
    {
        if (_closed) return;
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
        catch
        {
            // Owner may be closing.
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        try { _timer.Stop(); } catch { }
        base.OnClosed(e);
    }

    private void Tick()
    {
        if (_closed)
        {
            _timer.Stop();
            return;
        }
        if (_ownerWindow.WindowState == WindowState.Minimized || !_ownerWindow.IsVisible)
        {
            HideBanner();
            return;
        }

        SyncGeometry();
        var elapsed = _clock.Elapsed.TotalSeconds;
        if (elapsed >= VisibleSeconds)
        {
            HideBanner();
            return;
        }

        double opacity;
        if (elapsed < FadeInSeconds) opacity = elapsed / FadeInSeconds;
        else if (elapsed > VisibleSeconds - FadeOutSeconds) opacity = (VisibleSeconds - elapsed) / FadeOutSeconds;
        else opacity = 1.0;
        _card.Opacity = Math.Clamp(opacity, 0.0, 1.0);
    }

    private void HideBanner()
    {
        _timer.Stop();
        _clock.Reset();
        _card.Opacity = 0;
        if (IsVisible) Hide();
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
        catch
        {
            // Overlay styles are best-effort; never block the banner.
        }
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
