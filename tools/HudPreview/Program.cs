using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Usb3Video.App;
using Usb3Video.Core.Analytics;
using Usb3Video.Core.Models;

namespace HudPreview;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var options = HudOptions.Parse(args);
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        var background = BuildBackground(options);
        background.Show();

        var settings = new FrameRateMonitorSettings
        {
            Enabled = true,
            OverlayEnabled = true,
            NativeResolutionEnabled = true,
            OverlayPosition = options.Position,
            OverlayLayout = options.Layout,
            OverlayChart = options.Chart,
        };
        var appSettings = new AppSettings { FrameRate = settings };
        FrameRateReading reading = BuildReading(0);
        NativeResolutionReading native = new()
        {
            HasEstimate = true,
            OutputWidth = 3840,
            OutputHeight = 2160,
            EstimatedWidth = 2560,
            EstimatedHeight = 1440,
            Confidence = 0.76,
            Samples = 5,
            StateLabel = "≈ 2560×1440",
        };
        var overlay = new PerformanceOverlayWindow(background,
            () => new PerformanceOverlaySnapshot(appSettings, reading, native, true));

        var started = DateTime.UtcNow;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        timer.Tick += (_, _) =>
        {
            var t = (DateTime.UtcNow - started).TotalSeconds;
            reading = BuildReading(t);
            titleText.Text = $"HUD preview · {(int)options.Layout} / {(int)options.Chart} / {(int)options.Position}";
        };
        timer.Start();
        app.Run(background);
    }

    private static TextBlock titleText = null!;
    private static readonly List<double> intervalBuffer = new();

    private static Window BuildBackground(HudOptions options)
    {
        var grid = new Grid();
        grid.Background = new LinearGradientBrush(Color.FromRgb(16, 32, 58), Color.FromRgb(64, 24, 54), 35);
        for (var i = 0; i < 7; i++)
        {
            var bar = new Border
            {
                Width = 150,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(120 + i * 170, 0, 0, 0),
                Background = new SolidColorBrush(Color.FromArgb((byte)(35 + i * 10), (byte)(60 + i * 23), 160, (byte)(230 - i * 20))),
                IsHitTestVisible = false,
            };
            grid.Children.Add(bar);
        }
        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
        };
        stack.Children.Add(new TextBlock
        {
            Text = "HUD 预览背景",
            FontSize = 54,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
        });
        titleText = new TextBlock
        {
            FontSize = 22,
            Foreground = new SolidColorBrush(Color.FromRgb(200, 222, 255)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 0),
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
        };
        stack.Children.Add(titleText);
        stack.Children.Add(new TextBlock
        {
            Text = "POSITION " + options.Position + "   LAYOUT " + options.Layout + "   CHART " + options.Chart,
            FontSize = 16,
            Foreground = new SolidColorBrush(Color.FromRgb(160, 188, 226)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0),
            FontFamily = new FontFamily("Consolas"),
        });
        grid.Children.Add(stack);
        var window = new Window
        {
            Title = "HUD Preview Background",
            Width = 1280,
            Height = 720,
            Left = 100,
            Top = 80,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            Background = Brushes.Black,
            Topmost = true,
            Content = grid,
        };
        return window;
    }

    private static FrameRateReading BuildReading(double t)
    {
        var fps = 60.0 + 1.8 * Math.Sin(t * 2.1) - (t % 7 > 4.8 ? 8.0 : 0.0);
        var avg = 1000.0 / Math.Max(20.0, fps);
        intervalBuffer.Clear();
        for (var i = 0; i < 90; i++)
        {
            var tt = t - (89 - i) * 0.0167;
            intervalBuffer.Add(16.667 + 1.4 * Math.Sin(tt * 4.2) + 2.2 * Math.Max(0, Math.Sin(tt * 0.9)));
        }
        return new FrameRateReading
        {
            HasEnoughData = true,
            IsStaticScene = false,
            StateLabel = "实时帧率",
            MeasuredFps = fps,
            AverageFrameTimeMs = avg,
            MedianFrameTimeMs = avg - 0.25,
            P95FrameTimeMs = avg + 2.6,
            MinFrameIntervalMs = avg - 1.8,
            MaxFrameIntervalMs = avg + 5.4,
            DuplicateFramePercent = Math.Max(0, 60.0 / Math.Max(30, fps) - 1) * 100,
            TornFramePercent = 0.6,
            UniqueFrames = 178,
            TotalFrames = 180,
            TornFrames = 1,
            WindowSeconds = 3.0,
            LastFrameIntervalMs = intervalBuffer[^1],
            SourceCaptureFps = 60.0,
            LastValidFps = fps,
            TimestampSeconds = t,
            RecentFrameIntervalsMs = intervalBuffer.ToArray(),
        };
    }
}

internal sealed record HudOptions(
    FrameRateOverlayLayout Layout,
    FrameRateOverlayChart Chart,
    FrameRateOverlayPosition Position)
{
    public static HudOptions Parse(string[] args)
    {
        var layout = FrameRateOverlayLayout.Standard;
        var chart = FrameRateOverlayChart.FrameTime;
        var position = FrameRateOverlayPosition.TopLeft;
        for (var i = 0; i < args.Length - 1; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--layout":
                    Enum.TryParse(args[i + 1], true, out layout);
                    break;
                case "--chart":
                    Enum.TryParse(args[i + 1], true, out chart);
                    break;
                case "--position":
                    Enum.TryParse(args[i + 1], true, out position);
                    break;
            }
        }
        return new HudOptions(layout, chart, position);
    }
}
