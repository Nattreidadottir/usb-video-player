using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Usb3Video.Core.Analytics;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Usb3Video.Media;

/// <summary>
/// Zero-copy-style D3D11 presentation: each decoded GPU frame is copied into a presenter-owned
/// texture (so Media Foundation can recycle its sample immediately) and drawn with a fullscreen
/// shader. The back buffer is filled completely; aspect-ratio correctness is enforced by the window.
/// </summary>
public sealed class D3D11VideoPresenter : IVideoFrameSink
{
    private const string ShaderSource = """
        struct VSOut
        {
            float4 pos : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        VSOut VSMain(uint id : SV_VertexID)
        {
            float2 uv = float2((id << 1) & 2, id & 2);
            VSOut o;
            o.uv = uv;
            o.pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
            return o;
        }

        SamplerState LinearSampler : register(s0);
        cbuffer ColorBuffer : register(b0)
        {
            float4 C0; // yScale, yOffset, unused, unused
            float4 C1; // rCr, gCb, gCr, bCb
            float4 C2; // viewportWidth, viewportHeight, hoverEdge (0=none, 1..8), thicknessPx
        };

        float4 ApplyEdgeAffordance(float4 color, float4 svPos, float4 e)
        {
            int edge = (int)(e.z + 0.5);
            if (edge == 0) return color;
            float w = max(e.x, 1.0);
            float h = max(e.y, 1.0);
            float t = max(e.w, 1.0);
            float dl = svPos.x;
            float dr = w - svPos.x;
            float dt = svPos.y;
            float db = h - svPos.y;
            bool left = (edge == 1 || edge == 4 || edge == 7);
            bool right = (edge == 2 || edge == 5 || edge == 8);
            bool top = (edge == 3 || edge == 4 || edge == 5);
            bool bottom = (edge == 6 || edge == 7 || edge == 8);
            float active = 0.0;
            if (left) active = max(active, saturate(t - dl + 0.5));
            if (right) active = max(active, saturate(t - dr + 0.5));
            if (top) active = max(active, saturate(t - dt + 0.5));
            if (bottom) active = max(active, saturate(t - db + 0.5));
            float minDist = min(min(dl, dr), min(dt, db));
            float faintWidth = max(1.0, t * 0.42);
            float faint = saturate(faintWidth - minDist + 0.5);
            float alpha = saturate(max(active * 0.68, faint * 0.28));
            float3 accent = float3(0.56, 0.76, 1.0);
            return float4(lerp(color.rgb, accent, alpha), 1.0);
        }

        Texture2D<float> LumaTexture : register(t0);
        Texture2D<float2> ChromaTexture : register(t1);

        float4 PSNv12(VSOut i) : SV_TARGET
        {
            float y = (LumaTexture.Sample(LinearSampler, i.uv).r - C0.y) * C0.x;
            float2 c = ChromaTexture.Sample(LinearSampler, i.uv).rg - 0.5;
            float r = y + c.y * C1.x;
            float g = y + c.x * C1.y + c.y * C1.z;
            float b = y + c.x * C1.w;
            return ApplyEdgeAffordance(float4(saturate(float3(r, g, b)), 1.0), i.pos, C2);
        }

        Texture2D<float4> BgraTexture : register(t0);

        float4 PSBgra(VSOut i) : SV_TARGET
        {
            return ApplyEdgeAffordance(float4(BgraTexture.Sample(LinearSampler, i.uv).rgb, 1.0), i.pos, C2);
        }

        // Analysis-sample shaders: identical colour handling but without hover affordances.
        float4 PSSampleNv12(VSOut i) : SV_TARGET
        {
            float y = (LumaTexture.Sample(LinearSampler, i.uv).r - C0.y) * C0.x;
            float2 c = ChromaTexture.Sample(LinearSampler, i.uv).rg - 0.5;
            float r = y + c.y * C1.x;
            float g = y + c.x * C1.y + c.y * C1.z;
            float b = y + c.x * C1.w;
            return float4(saturate(float3(r, g, b)), 1.0);
        }

        float4 PSSampleBgra(VSOut i) : SV_TARGET
        {
            return float4(BgraTexture.Sample(LinearSampler, i.uv).rgb, 1.0);
        }

        // Native-resolution analysis: build a 2x2 mosaic of 256x256 native-pixel tiles sampled
        // 1:1 from the four quadrant centres of the *source frame* (never from the swap-chain
        // back buffer, so the window size cannot affect the measurement). Tiles are Load()ed
        // without filtering so the CPU analyser sees true output pixel pitch.
        float4 PSCropNv12(VSOut i) : SV_TARGET
        {
            uint w, h;
            LumaTexture.GetDimensions(w, h);
            float s = min(256.0, (float)min(w, h) * 0.5);
            float2 q = floor(i.uv * 2.0);
            float2 local = i.uv * 2.0 - q;
            float2 center = (float2(0.25, 0.25) + q * 0.5) * float2(w, h);
            float2 origin = floor(center - s * 0.5);
            int2 ip = int2(clamp(origin + floor(local * s), float2(0.0, 0.0), float2((float)w - 1.0, (float)h - 1.0)));
            float y = LumaTexture.Load(int3(ip, 0));
            return float4(y, y, y, 1.0);
        }

        float4 PSCropBgra(VSOut i) : SV_TARGET
        {
            uint w, h;
            BgraTexture.GetDimensions(w, h);
            float s = min(256.0, (float)min(w, h) * 0.5);
            float2 q = floor(i.uv * 2.0);
            float2 local = i.uv * 2.0 - q;
            float2 center = (float2(0.25, 0.25) + q * 0.5) * float2(w, h);
            float2 origin = floor(center - s * 0.5);
            int2 ip = int2(clamp(origin + floor(local * s), float2(0.0, 0.0), float2((float)w - 1.0, (float)h - 1.0)));
            float4 c = BgraTexture.Load(int3(ip, 0));
            return float4(c.rgb, 1.0);
        }
        """;

    private static readonly Color4 ClearColor = new(0.027f, 0.031f, 0.039f, 1.0f);

    private readonly GraphicsDeviceContext _gfx;
    private readonly IAppLog _log;
    private readonly object _gate = new();
    private readonly IntPtr _hwnd;
    private BufferProfile _profile;
    private ColorTransform _color = new(ColorSpaceKind.Bt709, ColorRangeKind.Limited, false);
    private int _hoverEdge;
    private float _hoverThicknessPx = 6f;

    private ID3D11VertexShader? _vertexShader;
    private ID3D11PixelShader? _psNv12;
    private ID3D11PixelShader? _psBgra;
    private ID3D11PixelShader? _psSampleNv12;
    private ID3D11PixelShader? _psSampleBgra;
    private ID3D11PixelShader? _psCropNv12;
    private ID3D11PixelShader? _psCropBgra;
    private ID3D11SamplerState? _sampler;
    private ID3D11Buffer? _colorConstants;

    private const int SampleWidth = 160;
    private const int SampleHeight = 90;
    private ID3D11Texture2D? _sampleTarget;
    private ID3D11RenderTargetView? _sampleRtv;
    private ID3D11Texture2D? _sampleStaging;
    private readonly byte[] _sampleReadBuffer = new byte[SampleWidth * SampleHeight * 4];
    private IVideoFrameObserver? _frameObserver;
    private int _analysisIntervalMs = 150;
    private long _lastAnalysisTimestamp;

    // Dedicated higher-resolution sampler for signal detection. Frame-rate analysis keeps its 160×90
    // raster at full capture rate; signal analysis reads 480×270 (129,600 pixels, 9× the old 160×90
    // count) at a relaxed interval so dark-scene details and small bright features are not averaged away.
    private const int SignalSampleWidth = 480;
    private const int SignalSampleHeight = 270;
    private ID3D11Texture2D? _signalSampleTarget;
    private ID3D11RenderTargetView? _signalSampleRtv;
    private ID3D11Texture2D? _signalSampleStaging;
    private readonly byte[] _signalSampleReadBuffer = new byte[SignalSampleWidth * SignalSampleHeight * 4];
    private IVideoFrameObserver? _signalObserver;
    private int _signalIntervalMs = 150;
    private long _lastSignalTimestamp;

    // Dedicated 1:1 native-pixel mosaic sampler (2x2 tiles from quadrant centres) for native-resolution analysis.
    // Tiles are Load()ed from the source frame texture, never from the swap-chain back buffer, so the
    // player window size has no influence on the measurement.
    private const int ResolutionSampleSize = 512;
    private ID3D11Texture2D? _resolutionSampleTarget;
    private ID3D11RenderTargetView? _resolutionSampleRtv;
    private ID3D11Texture2D? _resolutionSampleStaging;
    private readonly byte[] _resolutionSampleReadBuffer = new byte[ResolutionSampleSize * ResolutionSampleSize * 4];
    private IVideoFrameObserver? _resolutionObserver;
    private int _resolutionIntervalMs = 700;
    private long _lastResolutionTimestamp;
    private DrawKind _lastDrawKind;

    private IDXGISwapChain1? _swapChain;
    private ID3D11RenderTargetView? _renderTarget;
    private int _targetWidth;
    private int _targetHeight;

    private ID3D11Texture2D? _gpuCopyTexture;
    private Format _gpuCopyFormat = Format.Unknown;
    private int _gpuCopyWidth;
    private int _gpuCopyHeight;
    private ID3D11ShaderResourceView? _lumaSrv;
    private ID3D11ShaderResourceView? _chromaSrv;
    private ID3D11ShaderResourceView? _bgraSrv;

    private ID3D11Texture2D? _cpuTexture;
    private ID3D11ShaderResourceView? _cpuSrv;
    private int _cpuWidth;
    private int _cpuHeight;

    private ID3D11Texture2D? _overlayTexture;
    private ID3D11ShaderResourceView? _overlaySrv;
    private int _overlayWidth;
    private int _overlayHeight;
    private bool _standbyOverride;

    private bool _disposed;
    private bool _presentLoggedError;
    private long _renderedFrames;
    private bool _hasFrame;

    private enum DrawKind
    {
        None,
        Nv12,
        GpuBgra,
        CpuBgra,
        OverlayBgra,
    }

    public D3D11VideoPresenter(GraphicsDeviceContext gfx, IntPtr hwnd, BufferProfile profile, IAppLog log)
    {
        _gfx = gfx;
        _hwnd = hwnd;
        _profile = profile;
        _log = log;
        CreatePipelineResources();
        ApplyFrameLatency();
    }

    public long RenderedFrames => Interlocked.Read(ref _renderedFrames);
    public bool HasFrame { get { lock (_gate) return _hasFrame; } }
    public string AdapterName => _gfx.AdapterName;
    public IntPtr HostWindowHandle => _hwnd;

    /// <summary>Optional synchronous consumer of small analysis frames (capture signal/FPS detectors).</summary>
    public IVideoFrameObserver? FrameObserver
    {
        get { lock (_gate) return _frameObserver; }
        set
        {
            lock (_gate)
            {
                if (ReferenceEquals(_frameObserver, value)) return;
                _frameObserver = value;
                _lastAnalysisTimestamp = 0;
            }
        }
    }

    /// <summary>Minimum milliseconds between analysis samples; 0 samples every presented frame.</summary>
    public int AnalysisIntervalMs
    {
        get { lock (_gate) return _analysisIntervalMs; }
        set
        {
            lock (_gate)
            {
                var clamped = Math.Clamp(value, 0, 5000);
                if (_analysisIntervalMs == clamped) return;
                _analysisIntervalMs = clamped;
                _lastAnalysisTimestamp = 0;
            }
        }
    }

    /// <summary>Optional synchronous consumer of 480×270 signal-detection frames (true-black detector).</summary>
    public IVideoFrameObserver? SignalObserver
    {
        get { lock (_gate) return _signalObserver; }
        set
        {
            lock (_gate)
            {
                if (ReferenceEquals(_signalObserver, value)) return;
                _signalObserver = value;
                _lastSignalTimestamp = 0;
            }
        }
    }

    /// <summary>Minimum milliseconds between high-resolution signal samples (default 150 ms).</summary>
    public int SignalIntervalMs
    {
        get { lock (_gate) return _signalIntervalMs; }
        set
        {
            lock (_gate)
            {
                var clamped = Math.Clamp(value, 0, 5000);
                if (_signalIntervalMs == clamped) return;
                _signalIntervalMs = clamped;
                _lastSignalTimestamp = 0;
            }
        }
    }

    /// <summary>Optional synchronous consumer of 512×512 mosaics (2x2 native-pixel tiles) for native-resolution analysis.</summary>
    public IVideoFrameObserver? ResolutionObserver
    {
        get { lock (_gate) return _resolutionObserver; }
        set
        {
            lock (_gate)
            {
                if (ReferenceEquals(_resolutionObserver, value)) return;
                _resolutionObserver = value;
                _lastResolutionTimestamp = 0;
            }
        }
    }

    /// <summary>Minimum milliseconds between native-resolution crop samples (default 700 ms).</summary>
    public int ResolutionIntervalMs
    {
        get { lock (_gate) return _resolutionIntervalMs; }
        set
        {
            lock (_gate)
            {
                var clamped = Math.Clamp(value, 100, 5000);
                if (_resolutionIntervalMs == clamped) return;
                _resolutionIntervalMs = clamped;
                _lastResolutionTimestamp = 0;
            }
        }
    }

    /// <summary>
    /// While enabled, capture-session frames are still analysed for signal/FPS detection but are not
    /// shown; the last overlay frame submitted via RenderOverlayCpu is presented instead.
    /// Local-file playback does not use this flag (it calls RenderCpu with the capture session stopped).
    /// </summary>
    public bool StandbyOverride
    {
        get { lock (_gate) return _standbyOverride; }
        set
        {
            lock (_gate)
            {
                if (_disposed || _standbyOverride == value) return;
                _standbyOverride = value;
            }
        }
    }

    private void CreatePipelineResources()
    {
        try
        {
            var vs = Compiler.Compile(ShaderSource, "VSMain", "Usb3Video.hlsl", "vs_5_0", ShaderFlags.OptimizationLevel3);
            var psNv12 = Compiler.Compile(ShaderSource, "PSNv12", "Usb3Video.hlsl", "ps_5_0", ShaderFlags.OptimizationLevel3);
            var psBgra = Compiler.Compile(ShaderSource, "PSBgra", "Usb3Video.hlsl", "ps_5_0", ShaderFlags.OptimizationLevel3);
            var psSampleNv12 = Compiler.Compile(ShaderSource, "PSSampleNv12", "Usb3Video.hlsl", "ps_5_0", ShaderFlags.OptimizationLevel3);
            var psSampleBgra = Compiler.Compile(ShaderSource, "PSSampleBgra", "Usb3Video.hlsl", "ps_5_0", ShaderFlags.OptimizationLevel3);
            var psCropNv12 = Compiler.Compile(ShaderSource, "PSCropNv12", "Usb3Video.hlsl", "ps_5_0", ShaderFlags.OptimizationLevel3);
            var psCropBgra = Compiler.Compile(ShaderSource, "PSCropBgra", "Usb3Video.hlsl", "ps_5_0", ShaderFlags.OptimizationLevel3);
            _vertexShader = _gfx.Device.CreateVertexShader(vs.Span);
            _psNv12 = _gfx.Device.CreatePixelShader(psNv12.Span);
            _psBgra = _gfx.Device.CreatePixelShader(psBgra.Span);
            _psSampleNv12 = _gfx.Device.CreatePixelShader(psSampleNv12.Span);
            _psSampleBgra = _gfx.Device.CreatePixelShader(psSampleBgra.Span);
            _psCropNv12 = _gfx.Device.CreatePixelShader(psCropNv12.Span);
            _psCropBgra = _gfx.Device.CreatePixelShader(psCropBgra.Span);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("无法编译视频呈现着色器：" + ex.Message, ex);
        }

        _sampler = _gfx.Device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunction.Always,
            MaxLOD = float.MaxValue,
        });
        _colorConstants = _gfx.Device.CreateBuffer(new BufferDescription(48, BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
        _sampleTarget = _gfx.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = SampleWidth,
            Height = SampleHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        });
        _sampleRtv = _gfx.Device.CreateRenderTargetView(_sampleTarget);
        _sampleStaging = _gfx.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = SampleWidth,
            Height = SampleHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        });
        _signalSampleTarget = _gfx.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = SignalSampleWidth,
            Height = SignalSampleHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        });
        _signalSampleRtv = _gfx.Device.CreateRenderTargetView(_signalSampleTarget);
        _signalSampleStaging = _gfx.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = SignalSampleWidth,
            Height = SignalSampleHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        });
        _resolutionSampleTarget = _gfx.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = ResolutionSampleSize,
            Height = ResolutionSampleSize,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        });
        _resolutionSampleRtv = _gfx.Device.CreateRenderTargetView(_resolutionSampleTarget);
        _resolutionSampleStaging = _gfx.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = ResolutionSampleSize,
            Height = ResolutionSampleSize,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        });
        UploadColorConstantsLocked();
    }

    private void ApplyFrameLatency()
    {
        var latency = _profile switch
        {
            BufferProfile.LowLatency => 1u,
            BufferProfile.Smooth => 3u,
            _ => 2u,
        };
        try { _gfx.SetMaximumFrameLatency(latency); }
        catch (Exception ex) { _log.Warn("设置 DXGI 最大帧延迟失败：" + ex.Message); }
    }

    private static uint BufferCountFor(BufferProfile profile) => profile switch
    {
        BufferProfile.LowLatency => 2u,
        BufferProfile.Smooth => 4u,
        _ => 3u,
    };

    public void SetBufferProfile(BufferProfile profile)
    {
        lock (_gate)
        {
            if (_disposed || _profile == profile) return;
            _profile = profile;
            ApplyFrameLatency();
            if (_swapChain is not null && _targetWidth > 0 && _targetHeight > 0)
            {
                try
                {
                    CreateSwapChainLocked(_targetWidth, _targetHeight);
                    _log.Info($"呈现缓冲已切换为：{profile}（{BufferCountFor(profile)} 缓冲）。");
                }
                catch (Exception ex)
                {
                    _log.Error("切换呈现缓冲失败", ex);
                }
            }
        }
    }

    public void UpdateColorTransform(ColorTransform color)
    {
        lock (_gate)
        {
            _color = color;
            if (!_disposed)
            {
                UploadColorConstantsLocked();
                RedrawLastFrameLocked();
            }
        }
    }

    /// <summary>
    /// Shows a subtle resize-handle highlight on the hovered edge(s). edge: 0 = none,
    /// 1 = left, 2 = right, 3 = top, 4 = top-left, 5 = top-right, 6 = bottom, 7 = bottom-left, 8 = bottom-right.
    /// </summary>
    public void SetHoverEdge(int edge, float thicknessPx)
    {
        lock (_gate)
        {
            if (_disposed) return;
            edge = Math.Clamp(edge, 0, 8);
            thicknessPx = Math.Clamp(float.IsFinite(thicknessPx) ? thicknessPx : 6f, 1f, 24f);
            if (_hoverEdge == edge && Math.Abs(_hoverThicknessPx - thicknessPx) < 0.01f) return;
            _hoverEdge = edge;
            _hoverThicknessPx = thicknessPx;
            UploadColorConstantsLocked();
            RedrawLastFrameLocked();
        }
    }

    private void UploadColorConstantsLocked()
    {
        if (_colorConstants is null) return;
        var c = _color.GetShaderCoefficients();
        var mapped = _gfx.Context.Map(_colorConstants, MapMode.WriteDiscard);
        unsafe
        {
            var p = (float*)mapped.DataPointer;
            p[0] = c[0];
            p[1] = c[1];
            p[2] = 0f;
            p[3] = 0f;
            p[4] = c[2];
            p[5] = c[3];
            p[6] = c[4];
            p[7] = c[5];
            p[8] = _targetWidth;
            p[9] = _targetHeight;
            p[10] = _hoverEdge;
            p[11] = _hoverThicknessPx;
        }
        _gfx.Context.Unmap(_colorConstants);
    }

    public void Resize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                if (_swapChain is not null && _targetWidth == width && _targetHeight == height) return;
                CreateSwapChainLocked(width, height);
            }
            catch (Exception ex)
            {
                _log.Error("调整视频交换链大小失败", ex);
            }
        }
    }

    private bool EnsureSwapChainLocked()
    {
        if (_disposed || _hwnd == IntPtr.Zero || !NativeMethods.IsWindow(_hwnd)) return false;
        if (!NativeMethods.GetClientRect(_hwnd, out var rect)) return false;
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return false;
        if (_swapChain is null || _targetWidth != width || _targetHeight != height)
            CreateSwapChainLocked(width, height);
        return _swapChain is not null && _renderTarget is not null;
    }

    private void CreateSwapChainLocked(int width, int height)
    {
        DestroySwapChainLocked();
        var desc = new SwapChainDescription1
        {
            Width = (uint)width,
            Height = (uint)height,
            Format = Format.B8G8R8A8_UNorm,
            BufferCount = BufferCountFor(_profile),
            BufferUsage = Vortice.DXGI.Usage.RenderTargetOutput,
            SampleDescription = new SampleDescription(1, 0),
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore,
            Flags = SwapChainFlags.None,
        };
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
        _swapChain = factory.CreateSwapChainForHwnd(_gfx.Device, _hwnd, desc);
        using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _renderTarget = _gfx.Device.CreateRenderTargetView(backBuffer);
        _targetWidth = width;
        _targetHeight = height;
        _hasFrame = false;
        _presentLoggedError = false;
        UploadColorConstantsLocked();
        RedrawLastFrameLocked();
    }

    private void DestroySwapChainLocked()
    {
        try { _renderTarget?.Dispose(); } catch { }
        _renderTarget = null;
        try { _swapChain?.Dispose(); } catch { }
        _swapChain = null;
        _targetWidth = 0;
        _targetHeight = 0;
        _hasFrame = false;
    }

    public bool RenderGpu(nint texture, uint subresource, VideoFrameInfo frame)
    {
        if (texture == IntPtr.Zero || frame.Width <= 0 || frame.Height <= 0) return false;
        lock (_gate)
        {
            if (_disposed) return false;
            try
            {
                if (!EnsureSwapChainLocked()) return false;
                using var source = new ID3D11Texture2D(texture);
                Format copyFormat;
                if (frame.PixelFormat == FramePixelFormat.Nv12)
                {
                    copyFormat = Format.NV12;
                }
                else
                {
                    copyFormat = source.Description.Format;
                    if (copyFormat is not (Format.B8G8R8X8_UNorm or Format.B8G8R8A8_UNorm or Format.R8G8B8A8_UNorm))
                        copyFormat = Format.B8G8R8X8_UNorm;
                }
                EnsureGpuCopyTextureLocked(frame.Width, frame.Height, copyFormat);
                _gfx.Context.CopySubresourceRegion(_gpuCopyTexture!, 0, 0, 0, 0, source, subresource);
                var nv12 = frame.PixelFormat == FramePixelFormat.Nv12;
                var captureSrv0 = nv12 ? _lumaSrv : _bgraSrv;
                SampleSignalGpuLocked(nv12, captureSrv0, _chromaSrv);
                SampleResolutionGpuLocked(nv12, captureSrv0);
                SampleGpuLocked(nv12, captureSrv0, _chromaSrv);
                if (_standbyOverride)
                {
                    if (_overlaySrv is null) return true;
                    DrawLocked(false, _overlaySrv, null);
                    _lastDrawKind = DrawKind.OverlayBgra;
                    return PresentLocked();
                }
                DrawLocked(nv12, captureSrv0, _chromaSrv);
                _lastDrawKind = nv12 ? DrawKind.Nv12 : DrawKind.GpuBgra;
                return PresentLocked();
            }
            catch (Exception ex)
            {
                _log.Error("呈现 GPU 视频帧失败", ex);
                return false;
            }
        }
    }

    public bool RenderCpu(ReadOnlySpan<byte> bgra, int rowPitch, VideoFrameInfo frame)
    {
        if (rowPitch <= 0 || bgra.Length < rowPitch || frame.Width <= 0 || frame.Height <= 0) return false;
        lock (_gate)
        {
            if (_disposed) return false;
            try
            {
                if (!EnsureSwapChainLocked()) return false;
                SampleSignalCpuLocked(bgra, rowPitch, frame.Width, frame.Height);
                SampleResolutionCpuLocked(bgra, rowPitch, frame.Width, frame.Height);
                SampleCpuLocked(bgra, rowPitch, frame.Width, frame.Height);
                if (_standbyOverride)
                {
                    if (_overlaySrv is null) return true;
                    DrawLocked(false, _overlaySrv, null);
                    _lastDrawKind = DrawKind.OverlayBgra;
                    return PresentLocked();
                }
                EnsureCpuTextureLocked(frame.Width, frame.Height);
                var mapped = _gfx.Context.Map(_cpuTexture!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                unsafe
                {
                    var copyBytes = Math.Min(rowPitch, (int)mapped.RowPitch);
                    fixed (byte* src = &MemoryMarshal.GetReference(bgra))
                    {
                        var dst = (byte*)mapped.DataPointer;
                        for (var y = 0; y < frame.Height; y++)
                            Buffer.MemoryCopy(src + (long)y * rowPitch, dst + (long)y * mapped.RowPitch, copyBytes, copyBytes);
                    }
                }
                _gfx.Context.Unmap(_cpuTexture!, 0);
                DrawLocked(false, _cpuSrv, null);
                _lastDrawKind = DrawKind.CpuBgra;
                return PresentLocked();
            }
            catch (Exception ex)
            {
                _log.Error("上传并呈现 CPU 视频帧失败", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// Presents a standby-screen frame (static image, GIF frame or looping standby video). This keeps
    /// a separate texture from capture frames and never feeds the capture signal/FPS observers.
    /// </summary>
    public bool RenderOverlayCpu(ReadOnlySpan<byte> bgra, int rowPitch, VideoFrameInfo frame)
    {
        if (rowPitch <= 0 || bgra.Length < rowPitch || frame.Width <= 0 || frame.Height <= 0) return false;
        lock (_gate)
        {
            if (_disposed) return false;
            try
            {
                if (!EnsureSwapChainLocked()) return false;
                EnsureOverlayTextureLocked(frame.Width, frame.Height);
                var mapped = _gfx.Context.Map(_overlayTexture!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                unsafe
                {
                    var copyBytes = Math.Min(rowPitch, (int)mapped.RowPitch);
                    fixed (byte* src = &MemoryMarshal.GetReference(bgra))
                    {
                        var dst = (byte*)mapped.DataPointer;
                        for (var y = 0; y < frame.Height; y++)
                            Buffer.MemoryCopy(src + (long)y * rowPitch, dst + (long)y * mapped.RowPitch, copyBytes, copyBytes);
                    }
                }
                _gfx.Context.Unmap(_overlayTexture!, 0);
                _standbyOverride = true;
                DrawLocked(false, _overlaySrv, null);
                _lastDrawKind = DrawKind.OverlayBgra;
                return PresentLocked();
            }
            catch (Exception ex)
            {
                _log.Error("呈现待机画面帧失败", ex);
                return false;
            }
        }
    }

    private void DrawLocked(bool nv12, ID3D11ShaderResourceView? srv0, ID3D11ShaderResourceView? srv1)
    {
        var ctx = _gfx.Context;
        ctx.OMSetRenderTargets(_renderTarget!);
        ctx.RSSetViewport(0, 0, _targetWidth, _targetHeight);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_vertexShader!);
        ctx.PSSetShader(nv12 ? _psNv12! : _psBgra!);
        ctx.PSSetSampler(0, _sampler!);
        ctx.PSSetConstantBuffer(0, _colorConstants!);
        ctx.PSSetShaderResource(0, srv0!);
        ctx.PSSetShaderResource(1, srv1!);
        ctx.Draw(3, 0);
        ctx.PSSetShaderResource(0, null!);
        ctx.PSSetShaderResource(1, null!);
    }

    private bool PresentLocked()
    {
        var syncInterval = _profile == BufferProfile.LowLatency ? 0u : 1u;
        var result = _swapChain!.Present(syncInterval, PresentFlags.None);
        if (result.Failure)
        {
            if (!_presentLoggedError)
            {
                _presentLoggedError = true;
                _log.Warn("DXGI Present 返回失败：" + result);
            }
            return false;
        }
        _hasFrame = true;
        Interlocked.Increment(ref _renderedFrames);
        return true;
    }

    /// <summary>
    /// Redraws the currently retained frame (GPU copy or CPU texture) with the latest colour and hover
    /// constants. Called on swap-chain resize/profile changes and when only the overlay state changes,
    /// which keeps static standby images/custom frames visible without a continuous video stream.
    /// </summary>
    private void RedrawLastFrameLocked()
    {
        if (_disposed || _swapChain is null || _renderTarget is null) return;
        if (_standbyOverride)
        {
            if (_overlaySrv is null) return;
            DrawLocked(false, _overlaySrv, null);
            _lastDrawKind = DrawKind.OverlayBgra;
            PresentLocked();
            return;
        }
        if (_lastDrawKind == DrawKind.None) return;
        switch (_lastDrawKind)
        {
            case DrawKind.Nv12:
                if (_lumaSrv is null || _chromaSrv is null) return;
                DrawLocked(true, _lumaSrv, _chromaSrv);
                break;
            case DrawKind.GpuBgra:
                if (_bgraSrv is null) return;
                DrawLocked(false, _bgraSrv, null);
                break;
            case DrawKind.CpuBgra:
                if (_cpuSrv is null) return;
                DrawLocked(false, _cpuSrv, null);
                break;
            case DrawKind.OverlayBgra:
                if (_overlaySrv is null) return;
                DrawLocked(false, _overlaySrv, null);
                break;
            default:
                return;
        }
        PresentLocked();
    }

    private static bool ShouldSampleLocked(ref long lastTimestamp, int intervalMs, long nowTicks)
    {
        if (intervalMs <= 0)
        {
            lastTimestamp = nowTicks;
            return true;
        }
        var minTicks = intervalMs * Stopwatch.Frequency / 1000L;
        if (lastTimestamp != 0 && nowTicks - lastTimestamp < minTicks) return false;
        lastTimestamp = nowTicks;
        return true;
    }

    private void SampleGpuLocked(bool nv12, ID3D11ShaderResourceView? srv0, ID3D11ShaderResourceView? srv1)
    {
        var observer = _frameObserver;
        if (observer is null || _sampleTarget is null || _sampleRtv is null || _sampleStaging is null ||
            _vertexShader is null || _sampler is null || _colorConstants is null || srv0 is null) return;
        var now = Stopwatch.GetTimestamp();
        if (!ShouldSampleLocked(ref _lastAnalysisTimestamp, _analysisIntervalMs, now)) return;

        var ctx = _gfx.Context;
        ctx.OMSetRenderTargets(_sampleRtv);
        ctx.RSSetViewport(0, 0, SampleWidth, SampleHeight);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_vertexShader);
        ctx.PSSetShader(nv12 ? _psSampleNv12! : _psSampleBgra!);
        ctx.PSSetSampler(0, _sampler);
        ctx.PSSetConstantBuffer(0, _colorConstants);
        ctx.PSSetShaderResource(0, srv0);
        ctx.PSSetShaderResource(1, nv12 ? srv1! : null!);
        ctx.Draw(3, 0);
        ctx.PSSetShaderResource(0, null!);
        ctx.PSSetShaderResource(1, null!);

        ctx.CopyResource(_sampleStaging, _sampleTarget);
        var mapped = ctx.Map(_sampleStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            unsafe
            {
                var bytesPerRow = SampleWidth * 4;
                fixed (byte* dstBase = _sampleReadBuffer)
                {
                    var srcBase = (byte*)mapped.DataPointer;
                    for (var y = 0; y < SampleHeight; y++)
                        Buffer.MemoryCopy(srcBase + (long)y * mapped.RowPitch, dstBase + (long)y * bytesPerRow, bytesPerRow, bytesPerRow);
                }
            }
        }
        finally
        {
            ctx.Unmap(_sampleStaging, 0);
        }

        try
        {
            observer.OnSampledFrame(_sampleReadBuffer, SampleWidth, SampleHeight, now / (double)Stopwatch.Frequency);
        }
        catch (Exception ex)
        {
            _frameObserver = null;
            _log.Warn("视频帧观察器异常，已停用分析采样：" + ex.Message);
        }
    }

    private void SampleSignalGpuLocked(bool nv12, ID3D11ShaderResourceView? srv0, ID3D11ShaderResourceView? srv1)
    {
        var observer = _signalObserver;
        if (observer is null || _signalSampleTarget is null || _signalSampleRtv is null || _signalSampleStaging is null ||
            _vertexShader is null || _sampler is null || _colorConstants is null || srv0 is null) return;
        var now = Stopwatch.GetTimestamp();
        if (!ShouldSampleLocked(ref _lastSignalTimestamp, _signalIntervalMs, now)) return;

        var ctx = _gfx.Context;
        ctx.OMSetRenderTargets(_signalSampleRtv);
        ctx.RSSetViewport(0, 0, SignalSampleWidth, SignalSampleHeight);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_vertexShader);
        ctx.PSSetShader(nv12 ? _psSampleNv12! : _psSampleBgra!);
        ctx.PSSetSampler(0, _sampler);
        ctx.PSSetConstantBuffer(0, _colorConstants);
        ctx.PSSetShaderResource(0, srv0);
        ctx.PSSetShaderResource(1, nv12 ? srv1! : null!);
        ctx.Draw(3, 0);
        ctx.PSSetShaderResource(0, null!);
        ctx.PSSetShaderResource(1, null!);

        ctx.CopyResource(_signalSampleStaging, _signalSampleTarget);
        var mapped = ctx.Map(_signalSampleStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            unsafe
            {
                var bytesPerRow = SignalSampleWidth * 4;
                fixed (byte* dstBase = _signalSampleReadBuffer)
                {
                    var srcBase = (byte*)mapped.DataPointer;
                    for (var y = 0; y < SignalSampleHeight; y++)
                        Buffer.MemoryCopy(srcBase + (long)y * mapped.RowPitch, dstBase + (long)y * bytesPerRow, bytesPerRow, bytesPerRow);
                }
            }
        }
        finally
        {
            ctx.Unmap(_signalSampleStaging, 0);
        }

        try
        {
            observer.OnSampledFrame(_signalSampleReadBuffer, SignalSampleWidth, SignalSampleHeight, now / (double)Stopwatch.Frequency);
        }
        catch (Exception ex)
        {
            _signalObserver = null;
            _log.Warn("信号检测观察器异常，已停用信号采样：" + ex.Message);
        }
    }

    private void SampleResolutionGpuLocked(bool nv12, ID3D11ShaderResourceView? srv0)
    {
        var observer = _resolutionObserver;
        if (observer is null || _resolutionSampleTarget is null || _resolutionSampleRtv is null || _resolutionSampleStaging is null ||
            _vertexShader is null || _colorConstants is null || srv0 is null) return;
        var now = Stopwatch.GetTimestamp();
        if (!ShouldSampleLocked(ref _lastResolutionTimestamp, _resolutionIntervalMs, now)) return;

        try
        {
            var ctx = _gfx.Context;
            ctx.OMSetRenderTargets(_resolutionSampleRtv);
            ctx.RSSetViewport(0, 0, ResolutionSampleSize, ResolutionSampleSize);
            ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            ctx.VSSetShader(_vertexShader);
            ctx.PSSetShader(nv12 ? _psCropNv12! : _psCropBgra!);
            ctx.PSSetConstantBuffer(0, _colorConstants);
            ctx.PSSetShaderResource(0, srv0);
            ctx.PSSetShaderResource(1, null!);
            ctx.Draw(3, 0);
            ctx.PSSetShaderResource(0, null!);
            ctx.PSSetShaderResource(1, null!);

            ctx.CopyResource(_resolutionSampleStaging, _resolutionSampleTarget);
            var mapped = ctx.Map(_resolutionSampleStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                unsafe
                {
                    var bytesPerRow = ResolutionSampleSize * 4;
                    fixed (byte* dstBase = _resolutionSampleReadBuffer)
                    {
                        var srcBase = (byte*)mapped.DataPointer;
                        for (var y = 0; y < ResolutionSampleSize; y++)
                            Buffer.MemoryCopy(srcBase + (long)y * mapped.RowPitch, dstBase + (long)y * bytesPerRow, bytesPerRow, bytesPerRow);
                    }
                }
            }
            finally
            {
                ctx.Unmap(_resolutionSampleStaging, 0);
            }
        }
        catch (Exception ex)
        {
            _resolutionObserver = null;
            _log.Warn("原生分辨率分析采样失败，已停用：" + ex.Message);
            return;
        }

        try
        {
            observer.OnSampledFrame(_resolutionSampleReadBuffer, ResolutionSampleSize, ResolutionSampleSize, now / (double)Stopwatch.Frequency);
        }
        catch (Exception ex)
        {
            _resolutionObserver = null;
            _log.Warn("原生分辨率分析观察器异常，已停用：" + ex.Message);
        }
    }

    private void SampleResolutionCpuLocked(ReadOnlySpan<byte> bgra, int rowPitch, int width, int height)
    {
        var observer = _resolutionObserver;
        if (observer is null || width <= 0 || height <= 0) return;
        var now = Stopwatch.GetTimestamp();
        if (!ShouldSampleLocked(ref _lastResolutionTimestamp, _resolutionIntervalMs, now)) return;

        var size = ResolutionSampleSize;
        var half = size / 2;
        var crop = Math.Min(half, Math.Min(width, height) / 2);
        if (crop <= 0) return;
        var destination = _resolutionSampleReadBuffer;
        var length = bgra.Length;
        // 2x2 mosaic of native-pixel tiles at the quadrant centres (mirrors PSCropNv12/PSCropBgra).
        for (var tile = 0; tile < 4; tile++)
        {
            var tileCol = tile & 1;
            var tileRow = tile >> 1;
            var centerX = width * (0.25 + tileCol * 0.5);
            var centerY = height * (0.25 + tileRow * 0.5);
            var offsetX = Math.Clamp((int)Math.Floor(centerX - crop * 0.5), 0, Math.Max(0, width - crop));
            var offsetY = Math.Clamp((int)Math.Floor(centerY - crop * 0.5), 0, Math.Max(0, height - crop));
            var baseX = tileCol * half;
            var baseY = tileRow * half;
            for (var y = 0; y < half; y++)
            {
                var sy = offsetY + (int)((long)y * crop / half);
                var srcRow = sy * rowPitch;
                var dstRow = ((baseY + y) * size + baseX) * 4;
                for (var x = 0; x < half; x++)
                {
                    var sx = offsetX + (int)((long)x * crop / half);
                    var src = srcRow + sx * 4;
                    var dst = dstRow + x * 4;
                    if (src + 2 >= length) continue;
                    destination[dst] = bgra[src];
                    destination[dst + 1] = bgra[src + 1];
                    destination[dst + 2] = bgra[src + 2];
                    destination[dst + 3] = 255;
                }
            }
        }

        try
        {
            observer.OnSampledFrame(destination, size, size, now / (double)Stopwatch.Frequency);
        }
        catch (Exception ex)
        {
            _resolutionObserver = null;
            _log.Warn("原生分辨率分析观察器异常，已停用：" + ex.Message);
        }
    }

    private static void DownsampleCpu(ReadOnlySpan<byte> bgra, int rowPitch, int width, int height,
        byte[] destination, int outWidth, int outHeight)
    {
        // Nearest-neighbour box sampling. The capture path normally uses the GPU sample shader; this CPU
        // path is used by software decode frames and by unit/integration harnesses.
        var length = bgra.Length;
        for (var sy = 0; sy < outHeight; sy++)
        {
            var srcY = (int)((long)sy * height / outHeight);
            var rowOffset = (long)srcY * rowPitch;
            var dstRow = sy * outWidth * 4;
            for (var sx = 0; sx < outWidth; sx++)
            {
                var srcX = (int)((long)sx * width / outWidth);
                var srcOffset = rowOffset + (long)srcX * 4;
                var dstOffset = dstRow + sx * 4;
                if (srcOffset + 4 > length) continue;
                destination[dstOffset] = bgra[(int)srcOffset];
                destination[dstOffset + 1] = bgra[(int)srcOffset + 1];
                destination[dstOffset + 2] = bgra[(int)srcOffset + 2];
                destination[dstOffset + 3] = bgra[(int)srcOffset + 3];
            }
        }
    }

    private void SampleCpuLocked(ReadOnlySpan<byte> bgra, int rowPitch, int width, int height)
    {
        var observer = _frameObserver;
        if (observer is null || width <= 0 || height <= 0) return;
        var now = Stopwatch.GetTimestamp();
        if (!ShouldSampleLocked(ref _lastAnalysisTimestamp, _analysisIntervalMs, now)) return;
        DownsampleCpu(bgra, rowPitch, width, height, _sampleReadBuffer, SampleWidth, SampleHeight);
        try
        {
            observer.OnSampledFrame(_sampleReadBuffer, SampleWidth, SampleHeight, now / (double)Stopwatch.Frequency);
        }
        catch (Exception ex)
        {
            _frameObserver = null;
            _log.Warn("视频帧观察器异常，已停用分析采样：" + ex.Message);
        }
    }

    private void SampleSignalCpuLocked(ReadOnlySpan<byte> bgra, int rowPitch, int width, int height)
    {
        var observer = _signalObserver;
        if (observer is null || width <= 0 || height <= 0) return;
        var now = Stopwatch.GetTimestamp();
        if (!ShouldSampleLocked(ref _lastSignalTimestamp, _signalIntervalMs, now)) return;
        DownsampleCpu(bgra, rowPitch, width, height, _signalSampleReadBuffer, SignalSampleWidth, SignalSampleHeight);
        try
        {
            observer.OnSampledFrame(_signalSampleReadBuffer, SignalSampleWidth, SignalSampleHeight, now / (double)Stopwatch.Frequency);
        }
        catch (Exception ex)
        {
            _signalObserver = null;
            _log.Warn("信号检测观察器异常，已停用信号采样：" + ex.Message);
        }
    }

    private void EnsureGpuCopyTextureLocked(int width, int height, Format format)
    {
        if (_gpuCopyTexture is not null && _gpuCopyWidth == width && _gpuCopyHeight == height && _gpuCopyFormat == format)
            return;
        DisposeGpuCopyLocked();
        _gpuCopyTexture = _gfx.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        });
        _gpuCopyWidth = width;
        _gpuCopyHeight = height;
        _gpuCopyFormat = format;

        if (format == Format.NV12)
        {
            _lumaSrv = _gfx.Device.CreateShaderResourceView(_gpuCopyTexture, new ShaderResourceViewDescription
            {
                Format = Format.R8_UNorm,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 },
            });
            _chromaSrv = _gfx.Device.CreateShaderResourceView(_gpuCopyTexture, new ShaderResourceViewDescription
            {
                Format = Format.R8G8_UNorm,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 },
            });
        }
        else
        {
            _bgraSrv = _gfx.Device.CreateShaderResourceView(_gpuCopyTexture, new ShaderResourceViewDescription
            {
                Format = format,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Texture2D = new Texture2DShaderResourceView { MipLevels = 1, MostDetailedMip = 0 },
            });
        }
    }

    private void EnsureCpuTextureLocked(int width, int height)
    {
        if (_cpuTexture is not null && _cpuWidth == width && _cpuHeight == height) return;
        DisposeCpuTextureLocked();
        _cpuTexture = _gfx.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.Write,
            MiscFlags = ResourceOptionFlags.None,
        });
        _cpuSrv = _gfx.Device.CreateShaderResourceView(_cpuTexture);
        _cpuWidth = width;
        _cpuHeight = height;
    }

    private void EnsureOverlayTextureLocked(int width, int height)
    {
        if (_overlayTexture is not null && _overlayWidth == width && _overlayHeight == height) return;
        DisposeOverlayTextureLocked();
        _overlayTexture = _gfx.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.Write,
            MiscFlags = ResourceOptionFlags.None,
        });
        _overlaySrv = _gfx.Device.CreateShaderResourceView(_overlayTexture);
        _overlayWidth = width;
        _overlayHeight = height;
    }

    private void DisposeOverlayTextureLocked()
    {
        try { _overlaySrv?.Dispose(); } catch { }
        _overlaySrv = null;
        try { _overlayTexture?.Dispose(); } catch { }
        _overlayTexture = null;
        _overlayWidth = _overlayHeight = 0;
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                if (!EnsureSwapChainLocked()) return;
                var ctx = _gfx.Context;
                ctx.OMSetRenderTargets(_renderTarget!);
                ctx.ClearRenderTargetView(_renderTarget!, ClearColor);
                ctx.PSSetShaderResource(0, null!);
                ctx.PSSetShaderResource(1, null!);
                _swapChain!.Present(1, PresentFlags.None);
                _hasFrame = false;
                _lastDrawKind = DrawKind.None;
                Interlocked.Increment(ref _renderedFrames);
            }
            catch (Exception ex)
            {
                _log.Warn("清空视频画面失败：" + ex.Message);
            }
        }
    }

    private void DisposeGpuCopyLocked()
    {
        try { _lumaSrv?.Dispose(); } catch { }
        try { _chromaSrv?.Dispose(); } catch { }
        try { _bgraSrv?.Dispose(); } catch { }
        _lumaSrv = _chromaSrv = _bgraSrv = null;
        try { _gpuCopyTexture?.Dispose(); } catch { }
        _gpuCopyTexture = null;
        _gpuCopyWidth = _gpuCopyHeight = 0;
        _gpuCopyFormat = Format.Unknown;
    }

    private void DisposeCpuTextureLocked()
    {
        try { _cpuSrv?.Dispose(); } catch { }
        _cpuSrv = null;
        try { _cpuTexture?.Dispose(); } catch { }
        _cpuTexture = null;
        _cpuWidth = _cpuHeight = 0;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { DestroySwapChainLocked(); } catch { }
            try { DisposeGpuCopyLocked(); } catch { }
            try { DisposeCpuTextureLocked(); } catch { }
            try { DisposeOverlayTextureLocked(); } catch { }
            try { _sampleRtv?.Dispose(); } catch { }
            try { _sampleStaging?.Dispose(); } catch { }
            try { _sampleTarget?.Dispose(); } catch { }
            try { _signalSampleRtv?.Dispose(); } catch { }
            try { _signalSampleStaging?.Dispose(); } catch { }
            try { _signalSampleTarget?.Dispose(); } catch { }
            try { _resolutionSampleRtv?.Dispose(); } catch { }
            try { _resolutionSampleStaging?.Dispose(); } catch { }
            try { _resolutionSampleTarget?.Dispose(); } catch { }
            try { _colorConstants?.Dispose(); } catch { }
            try { _sampler?.Dispose(); } catch { }
            try { _psCropNv12?.Dispose(); } catch { }
            try { _psCropBgra?.Dispose(); } catch { }
            try { _psSampleNv12?.Dispose(); } catch { }
            try { _psSampleBgra?.Dispose(); } catch { }
            try { _psNv12?.Dispose(); } catch { }
            try { _psBgra?.Dispose(); } catch { }
            try { _vertexShader?.Dispose(); } catch { }
        }
    }
}

internal static class NativeMethods
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
}
