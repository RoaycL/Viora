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
/// with OpenGL ES through ANGLE on the swap chain's D3D11 device. All GL,
/// immediate-context operations and presentation stay on the same thread.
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
    private volatile bool _stop, _terminated;
    private sealed record PanelSize(int Width, int Height, float ScaleX, float ScaleY);
    private PanelSize _wanted;
    private PanelSize? _applied;
    private ID3D11Texture2D? _target, _back;
    private ID3D11RenderTargetView? _backView;
    public event Action<int>? RenderFailed;
    private volatile string _path = "copy";
    internal string PathName => _path;
    private long _renderTicks, _submitTicks, _presentTicks, _sampleStart;
    private int _frames;
    private string? _timing;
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
        _mpv = player.Handle;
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
        // D3D11CreateDevice(Hardware) may still return Microsoft's software adapter.
        // Keep real GPUs and explicit picture settings on the full shader path.
        if (warp || adapter.Description is { VendorId: 0x1414, DeviceId: 0x008C })
        {
            Device = "D3D11 WARP";
            if (!enhanced)
            {
                bool simple = player.Set("scale", "bilinear") && player.Set("dscale", "bilinear") &&
                              player.Set("cscale", "bilinear") && player.Set("gpu-dumb-mode", "yes");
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
        var size = new PanelSize(Math.Clamp(width, 16, 8192), Math.Clamp(height, 16, 8192),
            scaleX > 0 ? scaleX : 1, scaleY > 0 ? scaleY : 1);
        lock (_wake)
        {
            if (_stop || _terminated || size == _wanted) return;
            Volatile.Write(ref _wanted, size);
            _wake.Set();
        }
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
                var flags = MpvNative.RenderContextUpdate(_render);
                bool updated = (flags & MpvNative.RenderUpdateFrame) != 0;
                hasFrame |= updated;
                if (!hasFrame) probe?.TrySetResult(null);
                else if (updated || resized || probe != null) Draw(probe);
            }
            catch (Exception e)
            {
                probe?.TrySetResult(null);
                MpvTrace.Write($"render path={_path}: {e.GetType().Name} 0x{e.HResult:X8}");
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

    private void ReleaseSurface()
    {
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

    private bool EnsureSize()
    {
        var size = Volatile.Read(ref _wanted);
        if (size == _applied) return false;
        var (w, h, sx, sy) = size;
        if (_applied?.Width != w || _applied.Height != h)
        {
            _applied = null;
            ReleaseSurface();
            SwapChain.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.None).CheckError();
            _back = SwapChain.GetBuffer<ID3D11Texture2D>(0);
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
                    Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                });
                if (!Attach(_target, w, h)) throw new InvalidOperationException($"egl texture 0x{AngleNative.GetError():X}");
            }
        }
        using (var scaled = SwapChain.QueryInterfaceOrNull<IDXGISwapChain2>())
        {
            if (scaled is not null)
                scaled.MatrixTransform = System.Numerics.Matrix3x2.CreateScale(1 / sx, 1 / sy);
        }
        _applied = size;
        _sampleStart = Stopwatch.GetTimestamp();
        _frames = 0;
        _renderTicks = _submitTicks = _presentTicks = 0;
        Volatile.Write(ref _timing, null);
        return true;
    }

    private void Draw(FrameProbe? probe)
    {
        var fbo = new MpvNative.OpenGlFbo { Fbo = 0, W = _applied!.Width, H = _applied.Height };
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
        _submit();
        if (_target is not null) _context.CopyResource(_back!, _target);
        var submitted = Stopwatch.GetTimestamp();
        (uint, uint)? sample = null;
        if (probe != null)
        {
            try { sample = ReadBack(probe.File, fbo.W, fbo.H); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                MpvTrace.Write($"readback failed: {e.GetType().Name} 0x{e.HResult:X8}");
            }
        }
        SwapChain.Present(1, PresentFlags.None).CheckError();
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
        _frames++;
        if (now - _sampleStart < Stopwatch.Frequency * 2) return;
        var ms = 1000.0 / Stopwatch.Frequency / _frames;
        Volatile.Write(ref _timing, $"{_renderTicks * ms:0.0} / {_submitTicks * ms:0.0} / {_presentTicks * ms:0.0} ms");
        _sampleStart = now;
        _frames = 0;
        _renderTicks = _submitTicks = _presentTicks = 0;
    }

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
            if (file != null) SaveBmp(file, (byte*)map.DataPointer, (int)map.RowPitch, w, h);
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
        }
        if (_display != IntPtr.Zero)
        {
            AngleNative.MakeCurrent(_display, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_surface != IntPtr.Zero) AngleNative.DestroySurface(_display, _surface);
            if (_glContext != IntPtr.Zero) AngleNative.DestroyContext(_display, _glContext);
            AngleNative.Terminate(_display);
        }
        if (_eglDevice != IntPtr.Zero) AngleNative.ReleaseDeviceANGLE(_eglDevice);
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
