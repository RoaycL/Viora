#if VIORA_ENGINE || VIORA_MPV_TEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Viora.WinUI.Mpv;

/// <summary>
/// libmpv's picture in a composition swap chain (for a SwapChainPanel): mpv draws
/// with OpenGL ES through ANGLE on the swap chain's D3D11 device. All GL,
/// immediate-context operations and presentation stay on the same thread.
/// </summary>
internal sealed unsafe class MpvRenderer : IDisposable
{
    private readonly MpvPlayer _player;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GCHandle _self;
    private volatile bool _stop, _terminated;
    private sealed record PanelSize(int Width, int Height, float ScaleX, float ScaleY,
        bool Hdr = false, int VideoWidth = 0, int VideoHeight = 0);
    private readonly bool _rtxAdapter;
    private RtxSuperResolution? _rtx;
    private volatile string? _rtxStatus;
    private volatile bool _rtxFailed, _hdrRejected, _changingColor, _hdrActive;
    private bool _wasHdr;
    public event Action? HdrFailed;
    public bool HdrRejected => _hdrRejected;
    public bool HdrActive => _hdrActive;
    private volatile bool _hdrPresented, _rtxPresented;
    public bool HdrPresented => _hdrPresented;
    public bool RtxPresented => _rtxPresented;
    public bool HdrRequested => Volatile.Read(ref _wanted).Hdr;
    public string? RtxStatus => _rtxStatus;
    public bool IsSoftware { get; }
    private bool _redraw;
    private Action<long>? _onPresent;

    // A probe or resize can redraw the previous file. Count only a new frame
    // acquired after the player announces the new media, and only on successful Present.
    public void OnNextPresentation(Action<long>? report) => Volatile.Write(ref _onPresent, report);
    private MpvFrameSampler? _sampler;
    private IReadOnlyList<MpvBlur.Area>? _blurWanted, _blurDrawn;
    private MpvBlur? _blur;
    private bool _blurFailed;

    /// <summary>
    /// Areas of the picture to show frosted (under the open popups), in swap chain pixels; null or
    /// empty for none. A new list redraws the frame, also while paused.
    /// </summary>
    public void Blur(IReadOnlyList<MpvBlur.Area>? areas)
    {
        lock (_wake)
        {
            if (_stop || _terminated) return;
            if (areas is not { Count: > 0 } && _blurWanted is not { Count: > 0 }) return;
            Volatile.Write(ref _blurWanted, areas is { Count: > 0 } ? areas : null);
            _wake.Set();
        }
    }
    internal sealed record Analysis(Func<bool> CanAccept, Func<long> Position, Action<byte[], int, int, long, long> Submit, Action Clear);
    private Analysis? _analysis, _sampling;
    private volatile string? _sampleError;
    public string? SampleError => _sampleError;

    internal void Analyze(Analysis? analysis)
    {
        lock (_wake)
        {
            if (_stop || _terminated) return;
            _analysis?.Clear();
            Volatile.Write(ref _analysis, analysis);
            _sampleError = null;
            _wake.Set();
        }
    }

    private void DropSampler()
    {
        _sampler?.Dispose();
        _sampler = null;
        _sampling?.Clear();
        _sampling = null;
    }

    private void Sample()
    {
        var job = _sampling;
        if (job is null || _sampleError != null || !job.CanAccept()) return;
        try
        {
            _sampler ??= new MpvFrameSampler(_device, _context, _back!);
            _sampler.Capture(_backView != null, job.Position(), SubmitSample);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _sampleError = $"无法采样画面（0x{e.HResult:X8}）";
            TraceOutput("danmaku_sample", _sampleError);
            DropSampler();
        }
    }
    private void SubmitSample(byte[] bgra, int width, int height, long captured, long position)
    {
        lock (_wake)
        {
            if (!_stop && ReferenceEquals(_sampling, _analysis)) _sampling?.Submit(bgra, width, height, captured, position);
        }
    }
#if VIORA_MPV_TEST
    internal Action<uint>? TestPixel;
#if VIORA_MPV_TEST
    /// <summary>The middle column of every presented SDR frame, top to bottom (popup blur test).</summary>
    internal Action<uint[]>? TestColumn;
#endif
#endif

    private PanelSize _wanted;
    private PanelSize? _applied;
    private ID3D11Texture2D? _target, _back;
    private ID3D11RenderTargetView? _backView;
    public event Action<int>? RenderFailed;
    private volatile string _path = "copy";
    internal string PathName => Volatile.Read(ref _rtx) is null ? _path : "rtx";
    private long _renderTicks, _submitTicks, _presentTicks, _sampleStart;
    private int _frames;
    private readonly FrameTimes _distribution = new();
    private string? _timing;
    private string? _percentiles;
    internal string? Percentiles => Volatile.Read(ref _percentiles);
    public string Device { get; } = "D3D11";
    public string? Timing => Volatile.Read(ref _timing);
    private IntPtr _display, _eglDevice, _config, _glContext, _surface, _render;
    private delegate* unmanaged[Stdcall]<void> _submit;
    private sealed class FrameProbe(string? file) : TaskCompletionSource<(uint Top, uint Bottom)?>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public string? File { get; } = file;
    }
    private FrameProbe? _probe;

    /// <summary>For the SwapChainPanel (ISwapChainPanelNative.SetSwapChain).</summary>
    public IDXGISwapChain1 SwapChain { get; }

    /// <summary>Done once mpv's renderer is up on the render thread; faults when it can't start.</summary>
    public Task Ready => _ready.Task;

    /// <summary>Flips the picture vertically when drawing (VIORA_MPV_FLIP=1 to test the other way).</summary>
    public static bool FlipY { get; set; } = Environment.GetEnvironmentVariable("VIORA_MPV_FLIP") == "1";

    public MpvRenderer(MpvPlayer player, int width, int height, bool enhanced)
    {
        _player = player;
        _wanted = new(Math.Clamp(width, 16, 8192), Math.Clamp(height, 16, 8192), 1, 1);
        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
        var flags = DeviceCreationFlags.BgraSupport;
        bool warp = D3D11.D3D11CreateDevice(null, DriverType.Hardware, flags, levels, out var device, out _, out var context).Failure;
        if (warp)
        {
            // No usable GPU (virtual machines, CI): the WARP software device draws the same way.
            D3D11.D3D11CreateDevice(null, DriverType.Warp, flags, levels, out device, out _, out context).CheckError();
        }
        _device = device!;
        _context = context!;
        using (var multithread = _device.QueryInterfaceOrNull<ID3D11Multithread>()) multithread?.SetMultithreadProtected(true);
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        var info = adapter.Description;
        _rtxAdapter = RtxSuperResolution.IsSupportedAdapter((int)info.VendorId, info.Description);
        // D3D11CreateDevice(Hardware) may still return Microsoft's software adapter.
        // Keep real GPUs and explicit picture settings on the full shader path.
        if (warp || info is { VendorId: 0x1414, DeviceId: 0x008C })
        {
            IsSoftware = true;
            Device = "D3D11 WARP";
            if (!enhanced && player.InterpolationHz == 0)
            {
                bool simple = player.Set("scale", "bilinear") && player.Set("dscale", "bilinear") &&
                              player.Set("cscale", "bilinear") && player.Set("correct-downscaling", "no") &&
                              player.Set("gpu-dumb-mode", "yes");
                Device += simple ? " · 简化渲染" : " · 简化渲染未完全启用";
            }
        }
        MpvTrace.Write($"{Device} device {_device.FeatureLevel}");
        using var factory = adapter.GetParent<IDXGIFactory2>();
        SwapChain = factory.CreateSwapChainForComposition(_device, new SwapChainDescription1
        {
            Width = (uint)_wanted.Width,
            Height = (uint)_wanted.Height,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput | Usage.ShaderInput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Ignore,
        });
        MpvTrace.Write("swap chain ready");
        _self = GCHandle.Alloc(this);
        _thread = new Thread(Run) { IsBackground = true, Name = "mpv render" };
        _thread.Start();
    }

    /// <summary>The panel's size in physical pixels; applied before the next frame.</summary>
    public void Resize(int width, int height, float scaleX = 1, float scaleY = 1)
    {
        lock (_wake)
        {
            Request(_wanted with { Width = Math.Clamp(width, 16, 8192), Height = Math.Clamp(height, 16, 8192),
                ScaleX = scaleX > 0 ? scaleX : 1, ScaleY = scaleY > 0 ? scaleY : 1 });
        }
    }

    // The owner serializes these calls on the UI thread. Keep the render
    // callback running while mpv changes its target, but never present mixed
    // primaries or PQ samples in the SDR swap chain.
    public void SetOutput(bool hdr, bool rtx, int width, int height)
    {
        hdr &= !_hdrRejected;
        bool scale = rtx && _rtxAdapter && !hdr && width > 0 && height > 0;
        if (rtx && !_rtxAdapter) _rtxStatus = "当前渲染设备不支持 RTX";
        bool changing = _wanted.Hdr != hdr;
        _changingColor = changing;
        try
        {
            if (_changingColor && !_player.TargetHdr(hdr))
            {
                _hdrRejected = true;
                hdr = false;
            }
            lock (_wake)
            {
                Request(_wanted with { Hdr = hdr, VideoWidth = scale ? width : 0, VideoHeight = scale ? height : 0 });
            }
        }
        finally
        {
            _changingColor = false;
            if (changing) _wake.Set();
        }
    }

    private void Request(PanelSize size)
    {
        if (_stop || _terminated || size == _wanted) return;
        Volatile.Write(ref _wanted, size);
        _wake.Set();
    }

    /// <summary>Read before Present rotates the buffers. A newer request supersedes a pending one.</summary>
    public Task<(uint Top, uint Bottom)?> Probe(string? saveBmp = null)
    {
        lock (_wake)
        {
            if (_stop || _terminated || Ready.IsFaulted) return Task.FromResult<(uint, uint)?>(null);
            var probe = new FrameProbe(saveBmp);
            Interlocked.Exchange(ref _probe, probe)?.TrySetResult(null);
            _wake.Set();
            return probe.Task;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void OnUpdate(IntPtr ctx)
    {
        if (GCHandle.FromIntPtr(ctx).Target is MpvRenderer r) r._wake.Set();
    }

    private void Run()
    {
        try
        {
            StartGl();
            MpvTrace.Write("renderer ready");
            _ready.TrySetResult();
        }
        catch (Exception e)
        {
            MpvTrace.Write($"renderer failed: {e.Message}");
            StopGl();
            _ready.TrySetException(e);
            Interlocked.Exchange(ref _probe, null)?.TrySetResult(null);
            return;
        }
        bool hasFrame = false;
        while (!_stop)
        {
            _wake.WaitOne(500);
            if (_stop) break;
            var probe = Interlocked.Exchange(ref _probe, null);
            try
            {
                bool resized = EnsureSize();
                var analysis = Volatile.Read(ref _analysis);
                if (!ReferenceEquals(analysis, _sampling))
                {
                    DropSampler();
                    _sampling = analysis;
                }
                var present = Volatile.Read(ref _onPresent);
                var flags = MpvNative.RenderContextUpdate(_render);
                bool updated = (flags & MpvNative.RenderUpdateFrame) != 0;
                hasFrame |= updated;
                bool blurChanged = !ReferenceEquals(Volatile.Read(ref _blurWanted), _blurDrawn);
                if (!hasFrame) probe?.TrySetResult(null);
                else if (updated || resized || probe != null || blurChanged ||
                         (_redraw && !_changingColor && _applied!.Hdr == Volatile.Read(ref _wanted).Hdr))
                    Draw(probe, updated ? present : null);
            }
            catch (Exception e)
            {
                probe?.TrySetResult(null);
                MpvTrace.Write($"render path={_path}: {e.GetType().Name} 0x{e.HResult:X8}");
                if (_rtx is not null && !_rtxFailed)
                {
                    RejectRtx($"视频处理失败（0x{e.HResult:X8}）");
                    _applied = null;
                    _wake.Set();
                    continue;
                }
                if (_path == "direct")
                {
                    // Retry this frame once on a private surface, including while paused.
                    Fallback(e.HResult);
                    _applied = null;
                    _wake.Set();
                    continue;
                }
                // Advanced control requires the render loop to keep responding
                // or free the context. Never leave mpv waiting on a dead renderer.
                _terminated = true;
                Interlocked.Exchange(ref _probe, null)?.TrySetResult(null);
                StopGl();
                RenderFailed?.Invoke(e.HResult);
                return;
            }
        }
        StopGl();
    }

    private void Fallback(int error)
    {
        _path = "copy";
        var line = $"operation=playback stage=render outcome=fallback path=copy code=0x{error:X8}";
        MpvTrace.Write(line);
#if VIORA_ENGINE
        EngineTrial.AppLog.Write(line);
#endif
    }

    private void StartGl()
    {
        _eglDevice = AngleNative.CreateDeviceANGLE(AngleNative.D3D11DeviceAngle, _device.NativePointer, null);
        MpvTrace.Write("egl device");
        if (_eglDevice == IntPtr.Zero) throw new InvalidOperationException($"eglCreateDeviceANGLE 0x{AngleNative.GetError():X}");
        _display = AngleNative.GetPlatformDisplay(AngleNative.PlatformDeviceExt, _eglDevice, null);
        if (_display == IntPtr.Zero || !AngleNative.Initialize(_display, out _, out _))
            throw new InvalidOperationException($"eglInitialize 0x{AngleNative.GetError():X}");
        int* configAttribs = stackalloc int[]
        {
            AngleNative.RedSize, 8, AngleNative.GreenSize, 8, AngleNative.BlueSize, 8, AngleNative.AlphaSize, 8,
            AngleNative.DepthSize, 0, AngleNative.StencilSize, 0,
            AngleNative.SurfaceType, AngleNative.PbufferBit, AngleNative.RenderableType, AngleNative.OpenGlEs2Bit,
            AngleNative.None,
        };
        MpvTrace.Write("egl display");
        IntPtr config;
        if (!AngleNative.ChooseConfig(_display, configAttribs, &config, 1, out var count) || count < 1)
            throw new InvalidOperationException($"eglChooseConfig 0x{AngleNative.GetError():X}");
        _config = config;
        int* contextAttribs = stackalloc int[] { AngleNative.ContextClientVersion, 3, AngleNative.None };
        _glContext = AngleNative.CreateContext(_display, _config, IntPtr.Zero, contextAttribs);
        if (_glContext == IntPtr.Zero)
        {
            contextAttribs[1] = 2;
            _glContext = AngleNative.CreateContext(_display, _config, IntPtr.Zero, contextAttribs);
        }
        if (_glContext == IntPtr.Zero) throw new InvalidOperationException($"eglCreateContext 0x{AngleNative.GetError():X}");
        MpvTrace.Write("egl context");
        // ANGLE and DXGI share one D3D11 immediate context. Submit commands in
        // order without waiting for the GPU to finish the frame on the CPU.
        var requested = Environment.GetEnvironmentVariable("VIORA_MPV_PRESENT");
        if (requested != "finish")
            _submit = (delegate* unmanaged[Stdcall]<void>)AngleNative.GetProcAddress("glFlush");
        if (_submit == null)
        {
            _submit = (delegate* unmanaged[Stdcall]<void>)AngleNative.GetProcAddress("glFinish");
            if (_submit == null) throw new InvalidOperationException("ANGLE has no GL submission function");
            _path = "finish";
        }
        else if (requested != "copy") _path = "direct";
        EnsureSize();
        MpvTrace.Write($"pbuffer {_applied!.Width}x{_applied.Height} path={_path}");

        var init = new MpvNative.OpenGlInitParams
        {
            GetProcAddress = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr>)&AngleNative.MpvGetProcAddress,
        };
        var api = Marshal.StringToCoTaskMemUTF8("opengl");
        try
        {
            int advanced = 1;
            var parameters = stackalloc MpvNative.RenderParam[]
            {
                new() { Type = MpvNative.RenderParamApiType, Data = api },
                new() { Type = MpvNative.RenderParamOpenGlInitParams, Data = (IntPtr)(&init) },
                new() { Type = MpvNative.RenderParamAdvancedControl, Data = (IntPtr)(&advanced) },
                new() { Type = MpvNative.RenderParamInvalid },
            };
            var error = MpvNative.RenderContextCreate(out _render, _player.Handle, parameters);
            MpvTrace.Write($"render context {error}");
            if (error < 0) throw new InvalidOperationException("mpv_render_context_create: " + MpvNative.Error(error));
        }
        finally
        {
            Marshal.FreeCoTaskMem(api);
        }
        MpvNative.RenderContextSetUpdateCallback(_render,
            (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&OnUpdate, GCHandle.ToIntPtr(_self));
    }

    private void ReleaseSurface()
    {
        DropSampler();
        if (_surface != IntPtr.Zero)
        {
            // Detach the context entirely. Simply switching the EGL surface
            // can leave ANGLE drawing to the previous framebuffer after resize.
            if (!AngleNative.MakeCurrent(_display, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) ||
                !AngleNative.DestroySurface(_display, _surface))
                throw new InvalidOperationException($"egl release surface 0x{AngleNative.GetError():X}");
            _surface = IntPtr.Zero;
        }
        if (_backView != null) _context.OMSetRenderTargets(0, [], null);
        _rtx?.Dispose();
        _rtx = null;
        _backView?.Dispose();
        _backView = null;
        _back?.Dispose();
        _back = null;
        _target?.Dispose();
        _target = null;
    }

    private bool Attach(ID3D11Texture2D texture, int w, int h)
    {
        int* attribs = stackalloc int[] { AngleNative.Width, w, AngleNative.Height, h, AngleNative.None };
        _surface = AngleNative.CreatePbufferFromClientBuffer(_display, AngleNative.D3DTextureAngle, texture.NativePointer, _config, attribs);
        if (_surface == IntPtr.Zero) return false;
        if (AngleNative.MakeCurrent(_display, _surface, _surface, _glContext)) return true;
        AngleNative.DestroySurface(_display, _surface);
        _surface = IntPtr.Zero;
        return false;
    }

    private void RejectRtx(string reason)
    {
        _rtxStatus = reason;
        _rtxFailed = true;
        TraceOutput("rtx", reason);
    }

    private static void TraceOutput(string feature, string result)
    {
        var line = $"operation=playback stage={feature} result={result}";
        MpvTrace.Write(line);
#if VIORA_ENGINE
        EngineTrial.AppLog.Write(line);
#endif
    }

    private void ConfigureSurface(PanelSize size)
    {
        int w = size.Width, h = size.Height;
        _hdrPresented = _rtxPresented = false;
        ReleaseSurface();
        var format = size.Hdr ? Format.R10G10B10A2_UNorm : Format.B8G8R8A8_UNorm;
        SwapChain.ResizeBuffers(2, (uint)w, (uint)h, format, SwapChainFlags.None).CheckError();
        if (size.Hdr || _wasHdr)
        {
            using var chain = SwapChain.QueryInterface<IDXGISwapChain3>();
            var color = size.Hdr ? ColorSpaceType.RgbFullG2084NoneP2020 : ColorSpaceType.RgbFullG22NoneP709;
            if ((chain.CheckColorSpaceSupport(color) & SwapChainColorSpaceSupportFlags.Present) == 0)
                throw new NotSupportedException("DXGI color space unavailable");
            chain.SetColorSpace1(color);
            _wasHdr = size.Hdr;
        }
        _back = SwapChain.GetBuffer<ID3D11Texture2D>(0);
        if (size.VideoWidth > 0 && !_rtxFailed)
        {
            _rtxStatus = "等待画面放大";
            if (RtxSuperResolution.IsCandidate(size.VideoWidth, size.VideoHeight, w, h))
            {
                _rtx = RtxSuperResolution.TryCreate(_device, _context, _back, size.VideoWidth, size.VideoHeight, out var status);
                if (_rtx != null && Attach(_rtx.Input, _rtx.Width, _rtx.Height))
                {
                    _rtxStatus = status;
                    TraceOutput("rtx", status);
                    return;
                }
                RejectRtx(_rtx is null ? status : "无法绑定超分输入纹理");
                _rtx?.Dispose();
                _rtx = null;
            }
        }
        if (_path == "direct")
        {
            try { _backView = _device.CreateRenderTargetView(_back); }
            catch (SharpGen.Runtime.SharpGenException e) { Fallback(e.HResult); }
            if (_backView != null && !Attach(_back, w, h))
            {
                _backView.Dispose();
                _backView = null;
                Fallback(AngleNative.GetError());
            }
        }
        if (_path != "direct")
        {
            _target = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
                Format = format, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            });
            if (!Attach(_target, w, h)) throw new InvalidOperationException($"egl texture 0x{AngleNative.GetError():X}");
        }
    }

    private bool EnsureSize()
    {
        var size = Volatile.Read(ref _wanted);
        if (_hdrRejected && size.Hdr) size = size with { Hdr = false };
        if (size == _applied) return false;
        if (_applied is not { } old || old.Width != size.Width || old.Height != size.Height ||
            old.Hdr != size.Hdr || old.VideoWidth != size.VideoWidth || old.VideoHeight != size.VideoHeight)
        {
            _applied = null;
            try { ConfigureSurface(size); }
            catch (Exception e) when (size.Hdr && e is not OutOfMemoryException)
            {
                TraceOutput("hdr", $"fallback 0x{e.HResult:X8}");
                _hdrRejected = true;
                HdrFailed?.Invoke();
                size = size with { Hdr = false };
                ConfigureSurface(size);
            }
            _hdrActive = size.Hdr;
        }
        using (var scaled = SwapChain.QueryInterfaceOrNull<IDXGISwapChain2>())
        {
            if (scaled is not null)
                scaled.MatrixTransform = System.Numerics.Matrix3x2.CreateScale(1 / size.ScaleX, 1 / size.ScaleY);
        }
        _applied = size;
        ResetTimings();
        return true;
    }

    private void ResetTimings()
    {
        _sampleStart = Stopwatch.GetTimestamp();
        _frames = 0;
        _renderTicks = _submitTicks = _presentTicks = 0;
        _distribution.Reset(_player.Dropped);
        Volatile.Write(ref _percentiles, null);
        Volatile.Write(ref _timing, null);
    }

    private void Draw(FrameProbe? probe, Action<long>? present)
    {
        var fbo = new MpvNative.OpenGlFbo { Fbo = 0, W = _rtx?.Width ?? _applied!.Width, H = _rtx?.Height ?? _applied!.Height };
        int flip = FlipY ? 1 : 0;
        var parameters = stackalloc MpvNative.RenderParam[]
        {
            new() { Type = MpvNative.RenderParamOpenGlFbo, Data = (IntPtr)(&fbo) },
            new() { Type = MpvNative.RenderParamFlipY, Data = (IntPtr)(&flip) },
            new() { Type = MpvNative.RenderParamInvalid },
        };
        var start = Stopwatch.GetTimestamp();
        var result = MpvNative.RenderContextRender(_render, parameters);
        if (result < 0) throw new InvalidOperationException(MpvNative.Error(result));
        var rendered = Stopwatch.GetTimestamp();
        ApplyBlur(fbo.W, fbo.H);
        _submit();
        if (_rtx != null && !_rtx.TryBlit(out var reason))
        {
            RejectRtx(reason ?? "驱动处理失败");
            _applied = null;
            _wake.Set();
            MpvNative.RenderContextReportSwap(_render);
            probe?.TrySetResult(null);
            return;
        }
        if (_target is not null) _context.CopyResource(_back!, _target);
        if (_changingColor || _applied!.Hdr != Volatile.Read(ref _wanted).Hdr)
        {
            _redraw = true;
            MpvNative.RenderContextReportSwap(_render);
            probe?.TrySetResult(null);
            return;
        }
        _redraw = false;
        if (_sampling is not null) Sample();
#if VIORA_MPV_TEST
        if (TestPixel is { } check && ReadBack(null, _applied.Width, _applied.Height) is { } sampled)
            check(sampled.Item1);
        if (TestColumn is { } column && _back!.Description.Format == Format.B8G8R8A8_UNorm)
            column(ReadColumn(_applied.Width, _applied.Height));
#endif
        var submitted = Stopwatch.GetTimestamp();
        (uint, uint)? sample = null;
        if (probe != null)
        {
            try { sample = ReadBack(probe.File, _applied.Width, _applied.Height); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                MpvTrace.Write($"readback failed: {e.GetType().Name} 0x{e.HResult:X8}");
            }
        }
        var presentation = SwapChain.Present(1, PresentFlags.None);
        presentation.CheckError();
        _hdrPresented = presentation.Code == 0 && _applied!.Hdr;
        _rtxPresented = presentation.Code == 0 && _rtx is not null;
        if (presentation.Code == 0 && present is not null &&
            ReferenceEquals(Interlocked.CompareExchange(ref _onPresent, null, present), present))
        {
            // Two files can use the same swap chain and resolution.
            ResetTimings();
            present(Environment.TickCount64);
        }
        // DXGI unbinds buffer 0 after a flip. Restore the view expected by
        // ANGLE's cached framebuffer state, including on paused redraws.
        if (_backView != null) _context.OMSetRenderTargets(_backView, null);
        MpvNative.RenderContextReportSwap(_render);
        if (probe != null)
        {
            probe.TrySetResult(sample);
            return; // Diagnostic readback forces a stall. Exclude it from normal timings.
        }
        // Wall time includes mpv pacing and vsync. These aren't GPU execution
        // times or source fps. Publish once per interval, off the UI thread.
        var now = Stopwatch.GetTimestamp();
        _renderTicks += rendered - start;
        _submitTicks += submitted - rendered;
        _presentTicks += now - submitted;
        _distribution.Add((now - start) * 1000d / Stopwatch.Frequency);
        _frames++;
        if (now - _sampleStart < Stopwatch.Frequency * 2) return;
        Volatile.Write(ref _percentiles, _distribution.Finish(_player.Dropped).Describe());
        var ms = 1000.0 / Stopwatch.Frequency / _frames;
        Volatile.Write(ref _timing, $"{_renderTicks * ms:0.0} / {_submitTicks * ms:0.0} / {_presentTicks * ms:0.0} ms");
        _sampleStart = now;
        _frames = 0;
        _renderTicks = _submitTicks = _presentTicks = 0;
    }

    private void ApplyBlur(int fboW, int fboH)
    {
        var areas = Volatile.Read(ref _blurWanted);
        _blurDrawn = areas;
        if (areas is not { Count: > 0 } || _blurFailed) return;
        try
        {
            _blur ??= MpvBlur.TryCreate();
            if (_blur is null || !_blur.Apply(areas, fboW, fboH, _applied!.Width, _applied.Height, FlipY))
            {
                _blurFailed = true;
                MpvTrace.Write(_blur is null ? "popup blur: no framebuffer blit" : "popup blur: refused");
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _blurFailed = true;
            MpvTrace.Write($"popup blur: {e.GetType().Name} 0x{e.HResult:X8}");
        }
    }

#if VIORA_MPV_TEST
    private uint[] ReadColumn(int w, int h)
    {
        var desc = _back!.Description;
        desc.MiscFlags = ResourceOptionFlags.None;
        desc.Usage = ResourceUsage.Staging;
        desc.BindFlags = BindFlags.None;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        using var staging = _device.CreateTexture2D(desc);
        _context.CopyResource(staging, _back);
        var map = _context.Map(staging, 0, MapMode.Read);
        try
        {
            var column = new uint[h];
            for (int y = 0; y < h; y++) column[y] = *(uint*)((byte*)map.DataPointer + (long)y * map.RowPitch + (w / 2) * 4);
            return column;
        }
        finally
        {
            _context.Unmap(staging, 0);
        }
    }
#endif

    private (uint, uint)? ReadBack(string? file, int w, int h)
    {
        var desc = _back!.Description;
        desc.MiscFlags = ResourceOptionFlags.None;
        desc.Usage = ResourceUsage.Staging;
        desc.BindFlags = BindFlags.None;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        using var staging = _device.CreateTexture2D(desc);
        _context.CopyResource(staging, _back);
        var map = _context.Map(staging, 0, MapMode.Read);
        try
        {
            uint At(int y) => *(uint*)((byte*)map.DataPointer + (long)y * map.RowPitch + (w / 2) * 4);
            if (file != null && desc.Format == Format.B8G8R8A8_UNorm)
                SaveBmp(file, (byte*)map.DataPointer, (int)map.RowPitch, w, h);
            return (At(h / 8), At(h - 1 - h / 8));
        }
        finally
        {
            _context.Unmap(staging, 0);
        }
    }

    /// <summary>The frame as a top-down 32-bit BMP (debug shots: shows what the texture really holds).</summary>
    private static void SaveBmp(string path, byte* data, int pitch, int w, int h)
    {
        int row = w * 4;
        using var f = System.IO.File.Create(path);
        using var b = new System.IO.BinaryWriter(f);
        b.Write((ushort)0x4D42); b.Write(54 + row * h); b.Write(0); b.Write(54);
        b.Write(40); b.Write(w); b.Write(-h); b.Write((ushort)1); b.Write((ushort)32); b.Write(0); b.Write(row * h);
        b.Write(2835); b.Write(2835); b.Write(0); b.Write(0);
        for (int y = 0; y < h; y++) b.Write(new ReadOnlySpan<byte>(data + (long)y * pitch, row));
    }

    private void StopGl()
    {
        DropSampler();
        if (_render != IntPtr.Zero)
        {
            // ResizeBuffers can fail after the original pbuffer was released.
            // mpv must still have a current context when it frees GL objects.
            if (_surface == IntPtr.Zero)
            {
                int* tiny = stackalloc int[] { AngleNative.Width, 1, AngleNative.Height, 1, AngleNative.None };
                _surface = AngleNative.CreatePbufferSurface(_display, _config, tiny);
                if (!AngleNative.MakeCurrent(_display, _surface, _surface, _glContext))
                    MpvTrace.Write($"egl cleanup context 0x{AngleNative.GetError():X}");
            }
            MpvNative.RenderContextSetUpdateCallback(_render, IntPtr.Zero, IntPtr.Zero);
            MpvNative.RenderContextFree(_render);
            _render = IntPtr.Zero;
            _blur?.Dispose();
            _blur = null;
        }
        if (_display != IntPtr.Zero)
        {
            AngleNative.MakeCurrent(_display, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_surface != IntPtr.Zero) AngleNative.DestroySurface(_display, _surface);
            if (_glContext != IntPtr.Zero) AngleNative.DestroyContext(_display, _glContext);
            AngleNative.Terminate(_display);
        }
        if (_eglDevice != IntPtr.Zero) AngleNative.ReleaseDeviceANGLE(_eglDevice);
        _rtx?.Dispose();
        _backView?.Dispose();
        _back?.Dispose();
        _target?.Dispose();
    }

    /// <summary>Frees mpv's renderer (must happen before mpv itself is destroyed).</summary>
    public void Dispose()
    {
        lock (_wake)
        {
            if (_stop) return;
            _stop = true;
            _wake.Set();
        }
        // The page closes us off the UI thread. A slow driver must never
        // leave a render callback using a freed GCHandle or an invalid device.
        if (Thread.CurrentThread != _thread) _thread.Join();
        Interlocked.Exchange(ref _probe, null)?.TrySetResult(null);
        SwapChain.Dispose();
        _context.Dispose();
        _device.Dispose();
        if (_self.IsAllocated) _self.Free();
        _wake.Dispose();
    }
}
#endif
