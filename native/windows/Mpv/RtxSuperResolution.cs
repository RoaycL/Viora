#if VIORA_ENGINE || VIORA_MPV_TEST
using System;
using System.Collections.Generic;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Viora.WinUI.Mpv;

/// <summary>
/// Owned by one render thread for the lifetime of a single SDR back buffer.
/// ANGLE → BGRA → NV12 → NVIDIA video processor → BGRA swap chain. Both blits
/// run on the same D3D11 device, with no CPU readback or interop copies.
/// </summary>
internal sealed class RtxSuperResolution : IDisposable
{
    private const ColorSpaceType Rgb = ColorSpaceType.RgbFullG22NoneP709;
    private const ColorSpaceType Yuv = ColorSpaceType.YcbcrStudioG22LeftP709;
    private readonly ID3D11DeviceContext _context;
    private readonly List<IDisposable> _resources = new(10);
    private ID3D11VideoContext1 _video = null!;
    private ID3D11RenderTargetView _inputView = null!;
    private Pass _convert, _scale;
    private bool _bound;
    private uint _frame;

    internal ID3D11Texture2D Input { get; private set; } = null!;
    internal int Width { get; }
    internal int Height { get; }

    private RtxSuperResolution(ID3D11DeviceContext context, int width, int height) =>
        (_context, Width, Height) = (context, width, height);

    internal static bool IsSupportedAdapter(int vendorId, string? description) =>
        vendorId == 0x10DE && description?.Contains("RTX", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsCandidate(int videoWidth, int videoHeight, int outputWidth, int outputHeight) =>
        InputSize(videoWidth, videoHeight, outputWidth, outputHeight) != default;

    // mpv still applies its own aspect, crop, zoom, and subtitle margins. Give
    // it a canvas proportional to the window with room for the native image.
    // NV12 requires even dimensions, including any letterbox or pillarbox bars.
    internal static (int Width, int Height) InputSize(int videoWidth, int videoHeight, int outputWidth, int outputHeight)
    {
        if (videoWidth < 16 || videoHeight < 16 || outputWidth > 8192 || outputHeight > 8192 ||
            videoWidth >= outputWidth || videoHeight >= outputHeight) return default;
        static int EvenCeiling(int n, int d) => ((n + 2 * d - 1) / (2 * d)) * 2;
        int scaled = Math.Max(videoWidth * outputHeight, videoHeight * outputWidth);
        int width = EvenCeiling(scaled, outputHeight);
        int height = EvenCeiling(scaled, outputWidth);
        return width < outputWidth && height < outputHeight ? (width, height) : default;
    }

    internal static RtxSuperResolution? TryCreate(ID3D11Device device, ID3D11DeviceContext context,
        ID3D11Texture2D back, int videoWidth, int videoHeight, out string status)
    {
        var output = back.Description;
        if (output.Format != Format.B8G8R8A8_UNorm)
        {
            status = "仅支持 SDR 输出";
            return null;
        }
        var (w, h) = InputSize(videoWidth, videoHeight, (int)output.Width, (int)output.Height);
        if (w == 0)
        {
            status = "等待画面放大";
            return null;
        }
        var session = new RtxSuperResolution(context, w, h);
        string stage = "显卡检测";
        try
        {
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgi.GetAdapter();
            var info = adapter.Description;
            if (!IsSupportedAdapter((int)info.VendorId, info.Description))
            {
                status = "当前渲染设备不支持 RTX";
                return null;
            }
            stage = "视频处理器初始化";
            using var video = device.QueryInterface<ID3D11VideoDevice>();
            session._video = session.Own(context.QueryInterface<ID3D11VideoContext1>());
            var texture = new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            };
            session.Input = session.Own(device.CreateTexture2D(texture));
            session._inputView = session.Own(device.CreateRenderTargetView(session.Input));
            texture.Format = Format.NV12;
            texture.BindFlags = BindFlags.RenderTarget;
            var nv12 = session.Own(device.CreateTexture2D(texture));
            stage = "视频格式转换";
            session._convert = session.CreatePass(video, session.Input, Rgb, nv12, Yuv);
            session._scale = session.CreatePass(video, nv12, Yuv, back, Rgb);
            stage = "驱动扩展";
            int result = session.RequestVsr();
            if (result != 0)
            {
                session.Dispose();
                status = $"驱动未接受请求（0x{result:X8}）";
                return null;
            }
            // The driver's control-panel setting and runtime limits can still
            // bypass enhancement. S_OK only acknowledges the extension.
            status = "已请求驱动增强";
            return session;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            session.Dispose();
            status = $"{stage}失败（0x{e.HResult:X8}）";
            return null;
        }
    }

    private unsafe int RequestVsr()
    {
        // NVIDIA PPE stream extension ABI used by Chromium's
        // ToggleNvidiaVpSuperResolution in ui/gl/swap_chain_presenter.cc.
        Guid extension = new("d43ce1b3-1f4b-48ac-baee-c3c25375e6f7");
        uint* request = stackalloc uint[] { 1, 2, 1 }; // version, super-resolution method, enable
        return _video.VideoProcessorSetStreamExtension(_scale.Processor, 0, extension, 3 * sizeof(uint), (IntPtr)request).Code;
    }

    private readonly record struct Pass(ID3D11VideoProcessor Processor, ID3D11VideoProcessorOutputView Output,
        VideoProcessorStream[] Streams);

    private Pass CreatePass(ID3D11VideoDevice video, ID3D11Texture2D input, ColorSpaceType from,
        ID3D11Texture2D output, ColorSpaceType to)
    {
        var src = input.Description;
        var dst = output.Description;
        using var formats = video.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = src.Width, InputHeight = src.Height, InputFrameRate = new Rational(60, 1),
            OutputWidth = dst.Width, OutputHeight = dst.Height, OutputFrameRate = new Rational(60, 1),
            Usage = VideoUsage.PlaybackNormal,
        });
        using var check = formats.QueryInterface<ID3D11VideoProcessorEnumerator1>();
        if (!check.CheckVideoProcessorFormatConversion(src.Format, from, dst.Format, to))
            throw new NotSupportedException();
        var processor = Own(video.CreateVideoProcessor(formats, 0));
        var source = Own(video.CreateVideoProcessorInputView(input, formats,
            new VideoProcessorInputViewDescription { ViewDimension = VideoProcessorInputViewDimension.Texture2D }));
        var target = Own(video.CreateVideoProcessorOutputView(output, formats,
            new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D }));
        var full = new RawRect(0, 0, (int)dst.Width, (int)dst.Height);
        _video.VideoProcessorSetOutputTargetRect(processor, true, full);
        _video.VideoProcessorSetStreamDestRect(processor, 0, true, full);
        _video.VideoProcessorSetStreamSourceRect(processor, 0, true, new RawRect(0, 0, (int)src.Width, (int)src.Height));
        _video.VideoProcessorSetStreamFrameFormat(processor, 0, VideoFrameFormat.Progressive);
        _video.VideoProcessorSetStreamColorSpace1(processor, 0, from);
        _video.VideoProcessorSetOutputColorSpace1(processor, to);
        return new Pass(processor, target, [new VideoProcessorStream { Enable = true, InputSurface = source }]);
    }

    internal bool TryBlit(out string? error)
    {
        error = null;
        try
        {
            // Input was ANGLE's framebuffer. Don't read it while it's an RTV.
            _context.OMSetRenderTargets(0, [], null);
            _video.VideoProcessorBlt(_convert.Processor, _convert.Output, _frame, _convert.Streams).CheckError();
            _video.VideoProcessorBlt(_scale.Processor, _scale.Output, _frame, _scale.Streams).CheckError();
            _frame++;
            _context.OMSetRenderTargets(_inputView, null);
            _bound = true;
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            error = $"视频处理失败（0x{e.HResult:X8}）";
            return false;
        }
    }

    // A rejected conversion or extension must unwind partially created views,
    // including the output view which would otherwise block ResizeBuffers.
    private T Own<T>(T resource) where T : IDisposable
    {
        _resources.Add(resource);
        return resource;
    }

    public void Dispose()
    {
        if (_bound) _context.OMSetRenderTargets(0, [], null);
        _bound = false;
        for (int i = _resources.Count - 1; i >= 0; i--) _resources[i].Dispose();
        _resources.Clear();
    }
}
#endif
