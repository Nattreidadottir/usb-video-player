using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Usb3Video.App.Services;
using Usb3Video.Core.Models;
using Usb3Video.Core.Services;

namespace Usb3Video.App;

public partial class SettingsWindow : Window
{
    private readonly PlaybackCoordinator _coordinator;
    private readonly AppSettings _original;
    private readonly PlaybackStatus _status;
    private IReadOnlyList<OutputOption> _outputOptions = Array.Empty<OutputOption>();

    public AppSettings? ResultSettings { get; private set; }

    public SettingsWindow(PlaybackCoordinator coordinator, AppSettings settings, PlaybackStatus status)
    {
        _coordinator = coordinator;
        _original = settings.Clone();
        _status = status;
        InitializeComponent();
        BuildInputList();
        BuildOutputList();
        ApplyToControls(_original);
    }

    private void BuildInputList()
    {
        var options = new List<OutputOption> { new("", "自动匹配（推荐）") };
        foreach (var device in _coordinator.GetAudioInputDevices())
            options.Add(new OutputOption(device.Id, device.Name));
        InputCombo.ItemsSource = options;
    }

    private void BuildOutputList()
    {
        var options = new List<OutputOption> { new("", "系统默认输出") };
        foreach (var device in _coordinator.GetAudioOutputDevices())
        {
            options.Add(new OutputOption(device.Id, device.IsDefault ? device.Name + "（当前系统默认）" : device.Name));
        }
        _outputOptions = options;
        OutputCombo.ItemsSource = options;
    }

    private void ApplyToControls(AppSettings settings)
    {
        DecoderCombo.ItemsSource = Enum.GetValues<DecoderPreference>()
            .Select(v => new Option<DecoderPreference>(v, v.Label()))
            .ToList();
        DecoderCombo.SelectedValue = settings.Video.Decoder;

        BufferingCombo.ItemsSource = Enum.GetValues<BufferProfile>()
            .Select(v => new Option<BufferProfile>(v, v.Label()))
            .ToList();
        BufferingCombo.SelectedValue = settings.Video.Buffering;

        ColorSpaceCombo.ItemsSource = Enum.GetValues<ColorSpacePreference>()
            .Select(v => new Option<ColorSpacePreference>(v, v == ColorSpacePreference.Auto ? "自动（读取驱动色彩元数据）" : v.Label()))
            .ToList();
        ColorSpaceCombo.SelectedValue = settings.Video.ColorSpace;

        ColorRangeCombo.ItemsSource = Enum.GetValues<ColorRangePreference>()
            .Select(v => new Option<ColorRangePreference>(v, v == ColorRangePreference.Auto ? "自动（读取驱动色彩元数据）" : v.Label()))
            .ToList();
        ColorRangeCombo.SelectedValue = settings.Video.ColorRange;

        TopmostCheck.IsChecked = settings.Window.Topmost;
        AutoHideCursorCheck.IsChecked = settings.Window.AutoHideCursor;
        RememberBoundsCheck.IsChecked = settings.Window.RememberBounds;

        AudioEnabledCheck.IsChecked = settings.Audio.Enabled;
        InputCombo.SelectedValue = settings.Audio.InputDeviceId ?? "";
        if (InputCombo.SelectedIndex < 0) InputCombo.SelectedIndex = 0;
        OutputCombo.SelectedValue = settings.Audio.OutputDeviceId;
        if (OutputCombo.SelectedIndex < 0) OutputCombo.SelectedIndex = 0;
        VolumeSlider.Value = Math.Clamp(settings.Audio.Volume * 100.0, 0, 100);
        VolumeValue.Text = $"{Math.Round(VolumeSlider.Value):0}%";
        AudioBufferCombo.ItemsSource = Enum.GetValues<AudioBufferProfile>()
            .Select(v => new Option<AudioBufferProfile>(v, v.Label()))
            .ToList();
        AudioBufferCombo.SelectedValue = settings.Audio.Buffering;

        DiagnosticsText.Text = BuildDiagnosticsText();
    }

    private string BuildDiagnosticsText()
    {
        var status = _status;
        var lines = new[]
        {
            $"采集设备：{status.DeviceName ?? "未连接"}{(status.DeviceIsExperimental ? "（实验性支持）" : "")}",
            $"当前模式：{status.Mode?.DisplayName ?? "尚未确定"}",
            $"解码管线：{status.DecoderName ?? "—"}{(status.DecoderName is not null ? (status.IsHardwareDecoding ? "  [硬件解码]" : "  [软件路径]") : "")}",
            $"色彩处理：{status.ColorSummary ?? "—"}",
            $"图形设备：{status.GpuName ?? "—"}",
            $"音频链路：{status.AudioSummary ?? "—"}",
            $"配置文件：{AppPaths.SettingsFile}",
        };
        return string.Join(Environment.NewLine, lines);
    }

    private static T ValueOf<T>(ComboBox combo, T fallback) where T : struct, Enum =>
        combo.SelectedValue is T value ? value : fallback;

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeValue is not null)
            VolumeValue.Text = $"{Math.Round(e.NewValue):0}%";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var result = _original.Clone();
        result.Video.Decoder = ValueOf(DecoderCombo, DecoderPreference.Auto);
        result.Video.Buffering = ValueOf(BufferingCombo, BufferProfile.Balanced);
        result.Video.ColorSpace = ValueOf(ColorSpaceCombo, ColorSpacePreference.Auto);
        result.Video.ColorRange = ValueOf(ColorRangeCombo, ColorRangePreference.Auto);

        result.Audio.Enabled = AudioEnabledCheck.IsChecked == true;
        result.Audio.InputDeviceId = InputCombo.SelectedValue as string ?? "";
        result.Audio.OutputDeviceId = OutputCombo.SelectedValue as string ?? "";
        result.Audio.Volume = Math.Clamp(VolumeSlider.Value / 100.0, 0.0, 1.0);
        result.Audio.Buffering = ValueOf(AudioBufferCombo, AudioBufferProfile.Balanced);

        result.Window.Topmost = TopmostCheck.IsChecked == true;
        result.Window.AutoHideCursor = AutoHideCursorCheck.IsChecked == true;
        result.Window.RememberBounds = RememberBoundsCheck.IsChecked == true;

        ResultSettings = result;
        DialogResult = true;
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        var defaults = AppSettings.CreateDefault();
        defaults.Window.Topmost = false;
        defaults.Window.AutoHideCursor = true;
        defaults.Window.RememberBounds = _original.Window.RememberBounds;
        ApplyToControls(defaults);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OpenConfigFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(AppPaths.Root);

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(AppPaths.LogDirectory);

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + path + "\"",
                UseShellExecute = true,
            });
        }
        catch
        {
            // Explorer may be unavailable; no need to disrupt the dialog.
        }
    }

    private sealed record Option<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record OutputOption(string Id, string Label)
    {
        public override string ToString() => Label;
    }
}
