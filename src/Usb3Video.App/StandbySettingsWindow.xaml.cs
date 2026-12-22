using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;

namespace Usb3Video.App;

/// <summary>
/// Standby-screen gallery: the first tile of the first row is always "Add"; history items are shown
/// as thumbnails and a single click applies them. The built-in artwork remains one click away.
/// </summary>
public partial class StandbySettingsWindow : Window
{
    private const double TileWidth = 232;
    private const double TileImageHeight = 124;
    private const double TileMargin = 8;
    private readonly IStandbyGalleryHost _host;
    private readonly SolidColorBrush _accent = Freeze(new SolidColorBrush(Color.FromRgb(59, 130, 246)));
    private readonly SolidColorBrush _normalBorder = Freeze(new SolidColorBrush(Color.FromRgb(223, 229, 238)));
    private readonly SolidColorBrush _tileBackground = Freeze(new SolidColorBrush(Color.FromRgb(248, 250, 252)));
    private readonly SolidColorBrush _tileHover = Freeze(new SolidColorBrush(Color.FromRgb(239, 245, 255)));
    private readonly SolidColorBrush _addBorder = Freeze(new SolidColorBrush(Color.FromRgb(191, 219, 254)));
    private readonly SolidColorBrush _mutedText = Freeze(new SolidColorBrush(Color.FromRgb(100, 116, 139)));
    private readonly SolidColorBrush _darkText = Freeze(new SolidColorBrush(Color.FromRgb(23, 32, 51)));

    public StandbySettingsWindow(IStandbyGalleryHost host)
    {
        _host = host;
        InitializeComponent();
        Loaded += (_, _) => RefreshTiles();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    private void RefreshTiles()
    {
        TilesPanel.Children.Clear();
        TilesPanel.Children.Add(BuildAddTile());
        foreach (var item in _host.StandbyItems)
            TilesPanel.Children.Add(BuildHistoryTile(item));

        var active = _host.ActiveStandbyId;
        if (string.IsNullOrEmpty(active))
        {
            CurrentText.Text = "当前：内置待机画面（深色「等待信号」画面）";
        }
        else
        {
            var match = _host.StandbyItems.FirstOrDefault(i => string.Equals(i.Id, active, StringComparison.Ordinal));
            CurrentText.Text = match is null
                ? "当前：内置待机画面（所选历史项已不存在）"
                : $"当前待机画面：{match.DisplayName}";
        }
    }

    private Button TileButton(UIElement content, string accessibleName, string automationId, Action onClick)
    {
        var button = new Button
        {
            Style = (Style)FindResource("TileButtonStyle"),
            Content = content,
            ToolTip = accessibleName,
        };
        AutomationProperties.SetName(button, accessibleName);
        AutomationProperties.SetAutomationId(button, automationId);
        button.Click += (_, _) => onClick();
        return button;
    }

    private Border BuildAddTile()
    {
        var inner = new Border
        {
            Height = TileImageHeight,
            Background = Brushes.White,
            BorderBrush = _addBorder,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            IsHitTestVisible = false,
        };
        var dashed = new System.Windows.Shapes.Rectangle
        {
            Stroke = _accent,
            StrokeThickness = 1.4,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            RadiusX = 8,
            RadiusY = 8,
            IsHitTestVisible = false,
            Margin = new Thickness(1),
        };
        var plus = new TextBlock
        {
            Text = "＋",
            FontSize = 42,
            FontWeight = FontWeights.Light,
            Foreground = _accent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        var addLabel = new TextBlock
        {
            Text = "添加待机画面",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = _darkText,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 2),
            IsHitTestVisible = false,
        };
        var hint = new TextBlock
        {
            Text = "图片 · GIF 动图 · 视频（循环）",
            FontSize = 11,
            Foreground = _mutedText,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
        };
        var grid = new Grid();
        grid.Children.Add(inner);
        grid.Children.Add(dashed);
        grid.Children.Add(plus);
        var content = new StackPanel();
        content.Children.Add(grid);
        content.Children.Add(addLabel);
        content.Children.Add(hint);
        var button = TileButton(content, "添加待机画面", "AddStandbyButton", AddFromDialog);
        var tile = new Border
        {
            Width = TileWidth,
            Margin = new Thickness(TileMargin),
            Background = _tileBackground,
            BorderBrush = _addBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7),
            Child = button,
        };
        button.MouseEnter += (_, _) => { tile.Background = _tileHover; tile.BorderBrush = _accent; };
        button.MouseLeave += (_, _) => { tile.Background = _tileBackground; tile.BorderBrush = _addBorder; };
        return tile;
    }

    private Border BuildHistoryTile(StandbyItem item)
    {
        var active = string.Equals(_host.ActiveStandbyId, item.Id, StringComparison.Ordinal);
        var preview = new Grid { Height = TileImageHeight, ClipToBounds = true };
        preview.Clip = new RectangleGeometry(new Rect(0, 0, TileWidth - 16, TileImageHeight), 6, 6);
        var thumbPath = _host.GetStandbyThumbnailPath(item);
        if (!string.IsNullOrEmpty(thumbPath) && File.Exists(thumbPath))
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(thumbPath, UriKind.Absolute);
            bitmap.DecodePixelWidth = 464;
            bitmap.EndInit();
            bitmap.Freeze();
            preview.Children.Add(new Image
            {
                Source = bitmap,
                Stretch = Stretch.UniformToFill,
                IsHitTestVisible = false,
            });
        }
        else
        {
            preview.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Background = new LinearGradientBrush(Color.FromRgb(15, 23, 42), Color.FromRgb(30, 58, 95), 35),
                IsHitTestVisible = false,
            });
            preview.Children.Add(new TextBlock
            {
                Text = item.Kind == StandbyMediaKind.Video ? "▶" : "▧",
                FontSize = 32,
                Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            });
            preview.Children.Add(new TextBlock
            {
                Text = (item.Extension ?? "").TrimStart('.').ToUpperInvariant() + (item.Kind == StandbyMediaKind.Video ? " · 视频 · 循环" : " · 图片"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(191, 219, 254)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 12),
                IsHitTestVisible = false,
            });
        }
        var kindText = item.Kind switch
        {
            StandbyMediaKind.Video => "视频 · 静音循环",
            StandbyMediaKind.Animation => "动态图片 · 循环",
            _ => "静态图片",
        };
        var footer = new StackPanel();
        footer.Children.Add(new TextBlock
        {
            Text = item.DisplayName,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = _darkText,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = item.DisplayName,
            Margin = new Thickness(1, 7, 1, 0),
            IsHitTestVisible = false,
        });
        footer.Children.Add(new TextBlock
        {
            Text = kindText + (active ? "  ·  当前使用中" : "  ·  点击应用"),
            FontSize = 11,
            Foreground = active ? _accent : _mutedText,
            Margin = new Thickness(1, 3, 1, 0),
            IsHitTestVisible = false,
        });
        var content = new StackPanel();
        content.Children.Add(preview);
        content.Children.Add(footer);
        var button = TileButton(content, "应用待机画面 " + item.DisplayName, "ApplyStandby_" + item.Id, () =>
        {
            _host.ApplyStandby(item.Id);
            RefreshTiles();
        });
        var tile = new Border
        {
            Width = TileWidth,
            Margin = new Thickness(TileMargin),
            Background = active ? new SolidColorBrush(Color.FromRgb(239, 246, 255)) : _tileBackground,
            BorderBrush = active ? _accent : _normalBorder,
            BorderThickness = new Thickness(active ? 2 : 1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7),
            Child = button,
        };
        var normalBg = active ? new SolidColorBrush(Color.FromRgb(239, 246, 255)) : _tileBackground;
        var normalBrush = active ? _accent : _normalBorder;
        button.MouseEnter += (_, _) => { if (!active) { tile.Background = _tileHover; tile.BorderBrush = _accent; } };
        button.MouseLeave += (_, _) => { if (!active) { tile.Background = normalBg; tile.BorderBrush = normalBrush; } };

        var delete = new Button
        {
            Content = "×",
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            FontSize = 14,
            Background = new SolidColorBrush(Color.FromArgb(210, 15, 23, 42)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = "从待机画面历史中移除（不删除原始文件）",
        };
        AutomationProperties.SetName(delete, "移除待机画面 " + item.DisplayName);
        delete.Click += (_, e) =>
        {
            e.Handled = true;
            var answer = MessageBox.Show(this,
                $"从待机画面历史中移除“{item.DisplayName}”？\n\n只移除软件内的副本与缩略图，不会删除原始文件。",
                "移除待机画面", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
            {
                _host.RemoveStandbyItem(item.Id);
                RefreshTiles();
            }
        };
        var wrapper = new Grid { Width = TileWidth + 2 * TileMargin };
        wrapper.Children.Add(tile);
        wrapper.Children.Add(delete);
        delete.HorizontalAlignment = HorizontalAlignment.Right;
        delete.VerticalAlignment = VerticalAlignment.Top;
        delete.Margin = new Thickness(0, 4, 4, 0);
        return new Border { Child = wrapper, Background = Brushes.Transparent };
    }

    private void AddFromDialog()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "添加待机画面",
            Filter = StandbyMediaTypes.BuildDialogFilter(),
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true) return;
        var item = _host.ImportStandbyFile(dialog.FileName, out var error);
        if (item is null)
        {
            MessageBox.Show(this, error ?? "添加失败", "待机画面", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        RefreshTiles();
    }

    private void OnBuiltInClick(object sender, RoutedEventArgs e)
    {
        _host.ApplyStandby("");
        RefreshTiles();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
