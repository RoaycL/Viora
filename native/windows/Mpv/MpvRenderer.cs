#if VIORA_ENGINE || VIORA_MPV_TEST
using System;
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
/// with OpenGL ES through ANGLE into a Direct3D 11 texture on our own device, and
/// each frame is copied into the swap chain and presented. The same route media_kit
/// takes in the stable app. Everything GL and the device context live on one thread.
/// </summary>
internal sealed unsafe class MpvRenderer : IDisposable
{
    private readonly IntPtr _mpv;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GCHandle _self;
    private volatile bool _stop;
    private int _wantWidth, _wantHeight;
    private float _scaleX = 1, _scaleY = 1;
    private int _width, _height;
    private ID3D11Texture2D? _target, _back;
    private long _renderTicks, _finishTicks, _presentTicks, _sampleStart;
    private int _frames;
    private string? _timing;
    public string Device { get; } = "D3D11";
    public string? Timing => Volatile.Read(ref _timing);
    private IntPtr _display, _eglDevice, _config, _glContext, _surface, _render;
    private delegate* unmanaged[Stdcall]<void> _glFinish;
    private TaskCompletionSource<(uint Top, uint Bottom)?>? _probe;
    private string? _probeFile;

    /// <summary>For the SwapChainPanel (ISwapChainPanelNative.SetSwapChain).</summary>
    public IDXGISwapChain1 SwapChain { get; }

    /// <summary>Done once mpv's renderer is up on the render thread; faults when it can't start.</summary>
    public Task Ready => _ready.Task;

    /// <summary>Flips the picture vertically when drawing (VIORA_MPV_FLIP=1 to test the other way).</summary>
    public static bool FlipY { get; set; } = Environment.GetEnvironmentVariable("VIORA_MPV_FLIP") == "1";

    public MpvRenderer(IntPtr mpv, int width, int height)
    {
        _mpv = mpv;
        _wantWidth = Math.Max(16, width);
        _wantHeight = Math.Max(16, height);
        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
        var flags = DeviceCreationFlags.BgraSupport;
        if (D3D11.D3D11CreateDevice(null, DriverType.Hardware, flags, levels, out var device, out _, out var context).Failure)
        {
            // No usable GPU (virtual machines, CI): the WARP software device draws the same way.
            Device = "D3D11 WARP";
            D3D11.D3D11CreateDevice(null, DriverType.Warp, flags, levels, out device, out _, out context).CheckError();
        }
        _device = device!;
        MpvTrace.Write($"{Device} device {_device.FeatureLevel}");
        _context = context!;
        using (var multithread = _device.QueryInterfaceOrNull<ID3D11Multithread>()) multithread?.SetMultithreadProtected(true);
        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        SwapChain = factory.CreateSwapChainForComposition(_device, new SwapChainDescription1
        {
            Width = (uint)_wantWidth,
            Height = (uint)_wantHeight,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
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
        Volatile.Write(ref _scaleX, scaleX > 0 ? scaleX : 1);
        Volatile.Write(ref _scaleY, scaleY > 0 ? scaleY : 1);
        Volatile.Write(ref _wantWidth, Math.Clamp(width, 16, 8192));
        Volatile.Write(ref _wantHeight, Math.Clamp(height, 16, 8192));
        _wake.Set();
    }

    /// <summary>The colour near the top and the bottom of the last frame (0xAARRGGBB), read back from the texture.</summary>
    public Task<(uint Top, uint Bottom)?> Probe(string? saveBmp = null)
    {
        _probeFile = saveBmp;
        var probe = new TaskCompletionSource<(uint, uint)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _probe, probe);
        _wake.Set();
        return probe.Task;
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
            return;
        }
        bool first = true;
        while (!_stop)
        {
            _wake.WaitOne(500);
            if (_stop) break;
            try
            {
                bool resized = EnsureSize();
                var flags = MpvNative.RenderContextUpdate(_render);
                if ((flags & MpvNative.RenderUpdateFrame) != 0 || resized || first)
                {
                    first = false;
                    Draw();
                }
                if (Interlocked.Exchange(ref _probe, null) is { } probe)
                {
                    try { probe.TrySetResult(ReadBack()); }
                    catch { probe.TrySetResult(null); throw; }
                }
            }
            catch (Exception e)
            {
                MpvTrace.Write($"render: {e.GetType().Name} 0x{e.HResult:X8} {e.Message}");
                Interlocked.Exchange(ref _probe, null)?.TrySetResult(null);
            }
        }
        StopGl();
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
        EnsureSize();
        MpvTrace.Write($"pbuffer {_width}x{_height}");
        _glFinish = (delegate* unmanaged[Stdcall]<void>)AngleNative.GetProcAddress("glFinish");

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
            var error = MpvNative.RenderContextCreate(out _render, _mpv, parameters);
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

    /// <summary>A new texture, pbuffer and swap-chain size when the panel changed size.</summary>
    private bool EnsureSize()
    {
        int w = Volatile.Read(ref _wantWidth), h = Volatile.Read(ref _wantHeight);
        if (w == _width && h == _height && _back is not null) return false;
        _back?.Dispose();
        _back = null;
        AngleNative.MakeCurrent(_display, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_surface != IntPtr.Zero) AngleNative.DestroySurface(_display, _surface);
        _surface = IntPtr.Zero;
        _target?.Dispose();
        _target = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        int* surfaceAttribs = stackalloc int[] { AngleNative.Width, w, AngleNative.Height, h, AngleNative.None };
        _surface = AngleNative.CreatePbufferFromClientBuffer(_display, AngleNative.D3DTextureAngle, _target.NativePointer, _config, surfaceAttribs);
        if (_surface == IntPtr.Zero) throw new InvalidOperationException($"eglCreatePbufferFromClientBuffer 0x{AngleNative.GetError():X}");
        if (!AngleNative.MakeCurrent(_display, _surface, _surface, _glContext))
            throw new InvalidOperationException($"eglMakeCurrent 0x{AngleNative.GetError():X}");
        SwapChain.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.None).CheckError();
        // The buffers are in physical pixels; the panel lays out in its own units.
        using (var scaled = SwapChain.QueryInterfaceOrNull<IDXGISwapChain2>())
        {
            if (scaled is not null)
                scaled.MatrixTransform = System.Numerics.Matrix3x2.CreateScale(1 / Volatile.Read(ref _scaleX), 1 / Volatile.Read(ref _scaleY));
        }
        _width = w;
        _height = h;
        // D3D11 keeps logical buffer 0 valid until ResizeBuffers. Avoid a
        // GetBuffer, COM wrapper and Release on every single presentation.
        _back = SwapChain.GetBuffer<ID3D11Texture2D>(0);
        _sampleStart = Stopwatch.GetTimestamp();
        _frames = 0;
        _renderTicks = _finishTicks = _presentTicks = 0;
        Volatile.Write(ref _timing, null);
        return true;
    }

    private void Draw()
    {
        var fbo = new MpvNative.OpenGlFbo { Fbo = 0, W = _width, H = _height };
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
        if (_glFinish != null) _glFinish();
        var finished = Stopwatch.GetTimestamp();
        _context.CopyResource(_back!, _target!);
        SwapChain.Present(1, PresentFlags.None).CheckError();
        MpvNative.RenderContextReportSwap(_render);
        // Wall time includes mpv pacing and vsync. These aren't GPU execution
        // times or source fps. Publish once per interval, off the UI thread.
        var now = Stopwatch.GetTimestamp();
        _renderTicks += rendered - start;
        _finishTicks += finished - rendered;
        _presentTicks += now - finished;
        _frames++;
        if (now - _sampleStart < Stopwatch.Frequency * 2) return;
        var ms = 1000.0 / Stopwatch.Frequency / _frames;
        Volatile.Write(ref _timing, $"{_renderTicks * ms:0.0} / {_finishTicks * ms:0.0} / {_presentTicks * ms:0.0} ms");
        _sampleStart = now;
        _frames = 0;
        _renderTicks = _finishTicks = _presentTicks = 0;
    }

    private (uint, uint)? ReadBack()
    {
        if (_target is null) return null;
        var desc = _target.Description;
        desc.Usage = ResourceUsage.Staging;
        desc.BindFlags = BindFlags.None;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        using var staging = _device.CreateTexture2D(desc);
        _context.CopyResource(staging, _target);
        var map = _context.Map(staging, 0, MapMode.Read);
        try
        {
            uint At(int y) => *(uint*)((byte*)map.DataPointer + (long)y * map.RowPitch + (_width / 2) * 4);
            if (Interlocked.Exchange(ref _probeFile, null) is { } file) SaveBmp(file, (byte*)map.DataPointer, (int)map.RowPitch);
            return (At(Math.Min(_height - 1, _height / 8)), At(_height - 1 - _height / 8));
        }
        finally
        {
            _context.Unmap(staging, 0);
        }
    }

    /// <summary>The frame as a top-down 32-bit BMP (debug shots: shows what the texture really holds).</summary>
    private void SaveBmp(string path, byte* data, int pitch)
    {
        int w = _width, h = _height, row = w * 4;
        using var f = System.IO.File.Create(path);
        using var b = new System.IO.BinaryWriter(f);
        b.Write((ushort)0x4D42); b.Write(54 + row * h); b.Write(0); b.Write(54);
        b.Write(40); b.Write(w); b.Write(-h); b.Write((ushort)1); b.Write((ushort)32); b.Write(0); b.Write(row * h);
        b.Write(2835); b.Write(2835); b.Write(0); b.Write(0);
        for (int y = 0; y < h; y++) b.Write(new ReadOnlySpan<byte>(data + (long)y * pitch, row));
    }

    private void StopGl()
    {
        if (_render != IntPtr.Zero)
        {
            MpvNative.RenderContextSetUpdateCallback(_render, IntPtr.Zero, IntPtr.Zero);
            MpvNative.RenderContextFree(_render);
            _render = IntPtr.Zero;
        }
        if (_display != IntPtr.Zero)
        {
            AngleNative.MakeCurrent(_display, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_surface != IntPtr.Zero) AngleNative.DestroySurface(_display, _surface);
            if (_glContext != IntPtr.Zero) AngleNative.DestroyContext(_display, _glContext);
            AngleNative.Terminate(_display);
        }
        if (_eglDevice != IntPtr.Zero) AngleNative.ReleaseDeviceANGLE(_eglDevice);
        _back?.Dispose();
        _target?.Dispose();
    }

    /// <summary>Frees mpv's renderer (must happen before mpv itself is destroyed).</summary>
    public void Dispose()
    {
        if (_stop) return;
        _stop = true;
        _wake.Set();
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
