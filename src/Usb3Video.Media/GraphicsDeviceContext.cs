using SharpGen.Runtime;
using Usb3Video.Core.Contracts;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace Usb3Video.Media;

/// <summary>Owns the D3D11 device shared by Media Foundation decoding and the video presenter.</summary>
public sealed class GraphicsDeviceContext : IDisposable
{
    private IDisposable? _mfLease;
    private bool _disposed;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public IMFDXGIDeviceManager DeviceManager { get; }
    public string AdapterName { get; }
    public FeatureLevel FeatureLevel { get; }

    private GraphicsDeviceContext(
        IDisposable mfLease,
        ID3D11Device device,
        ID3D11DeviceContext context,
        FeatureLevel featureLevel,
        IMFDXGIDeviceManager deviceManager,
        string adapterName)
    {
        _mfLease = mfLease;
        Device = device;
        Context = context;
        FeatureLevel = featureLevel;
        DeviceManager = deviceManager;
        AdapterName = adapterName;
    }

    public static GraphicsDeviceContext Create(IAppLog? log = null)
    {
        var lease = MediaFoundationRuntime.Acquire();
        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        IMFDXGIDeviceManager? manager = null;
        try
        {
            var levels = new[]
            {
                FeatureLevel.Level_11_1,
                FeatureLevel.Level_11_0,
                FeatureLevel.Level_10_1,
                FeatureLevel.Level_10_0,
            };
            var flags = DeviceCreationFlags.VideoSupport | DeviceCreationFlags.BgraSupport;
            var result = D3D11.D3D11CreateDevice(
                null, DriverType.Hardware, flags, levels,
                out device, out FeatureLevel actualLevel, out context);
            result.CheckError();
            if (device is null || context is null)
                throw new InvalidOperationException("无法创建 Direct3D 11 设备。");

            using (var multithread = device.QueryInterface<ID3D11Multithread>())
                multithread.SetMultithreadProtected(true);

            manager = MediaFactory.MFCreateDXGIDeviceManager();
            manager.ResetDevice(device).CheckError();

            var adapterName = "硬件 GPU";
            try
            {
                using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
                using var adapter = dxgiDevice.GetAdapter();
                var desc = adapter.Description;
                if (!string.IsNullOrWhiteSpace(desc.Description)) adapterName = desc.Description.Trim();
            }
            catch
            {
                // Adapter name is diagnostics-only.
            }

            log?.Info($"Direct3D 11 已就绪：{adapterName}，Feature Level {actualLevel}，已启用视频解码支持。");
            return new GraphicsDeviceContext(lease, device, context, actualLevel, manager, adapterName);
        }
        catch
        {
            try { manager?.Dispose(); } catch { }
            try { context?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
            lease.Dispose();
            throw;
        }
    }

    /// <summary>Controls the number of frames DXGI may queue ahead of presentation.</summary>
    public void SetMaximumFrameLatency(uint frames)
    {
        using var dxgiDevice = Device.QueryInterface<IDXGIDevice1>();
        dxgiDevice.SetMaximumFrameLatency(frames);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { DeviceManager.Dispose(); } catch { }
        try { Context.Dispose(); } catch { }
        try { Device.Dispose(); } catch { }
        _mfLease?.Dispose();
        _mfLease = null;
    }
}
