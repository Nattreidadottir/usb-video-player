using System.Windows;
using System.Windows.Threading;
using Usb3Video.App.Services;
using Usb3Video.Audio;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;
using Usb3Video.Core.Services;

namespace Usb3Video.App;

public partial class App : Application
{
    private FileAppLog? _log;
    private PlaybackCoordinator? _coordinator;
    private IReadOnlyList<IPlayerExtension> _extensions = Array.Empty<IPlayerExtension>();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        try
        {
            _log = new FileAppLog();
            _log.Info($"=== USB Video Player 启动 | {Environment.OSVersion.VersionString} | .NET {Environment.Version} | 数据目录 {AppPaths.Root} ===");

            var store = new SettingsStore();
            var load = store.Load();
            if (load.Message is not null) _log.Warn(load.Message);

            // Create the audio engine idle (it only starts its dispatcher thread here). The
            // coordinator applies settings and starts WASAPI on its worker, so audio device
            // initialization no longer delays creation/showing the main window.
            var audio = new WasapiAudioEngine(_log);
            _coordinator = new PlaybackCoordinator(
                _log,
                store,
                load.Settings,
                audio,
                action => Dispatcher.BeginInvoke(action, DispatcherPriority.Normal));
            if (load.Message is not null) _coordinator.ShowNotificationInMenu(load.Message);

            _extensions = ExtensionLoader.LoadAll(_coordinator, _log);

            var window = new MainWindow(_coordinator, _log);
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            _log?.Error("应用启动失败", ex);
            MessageBox.Show(
                "USB Video Player 启动失败：\n\n" + ex.Message,
                "USB Video Player",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        foreach (var extension in _extensions)
        {
            try { extension.Shutdown(); } catch { }
        }
        _extensions = Array.Empty<IPlayerExtension>();
        _log?.Info("=== USB Video Player 退出 ===");
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _log?.Error("界面线程发生未处理异常", e.Exception);
        e.Handled = true;
        try
        {
            MessageBox.Show(
                "播放器遇到未处理的错误：\n\n" + e.Exception.Message + "\n\n详细信息已写入日志。",
                "USB Video Player",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch
        {
            // Ignore message-box failures during shutdown.
        }
    }
}
