#if VIORA_ENGINE || VIORA_MPV_TEST
using System;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Viora.WinUI.Mpv;

/// <summary>Downsample on the presenting D3D11 device. Only a 192² image crosses to the CPU.</summary>
internal sealed unsafe class MpvFrameSampler : IDisposable
{
    internal const int Side = 192;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11ComputeShader _shader;
    private readonly ID3D11ShaderResourceView _source;
    private readonly ID3D11Texture2D _sample, _staging;
    private readonly ID3D11UnorderedAccessView _output;
    private readonly byte[] _pixels = new byte[Side * Side * 4];
    private long _pending, _lastCapture, _position;

    // The shader reads normalized RGB from either BGRA8 or RGB10A2. The PQ
    // adjustment is for recognition only and never touches the displayed image.
    private const string Shader = """
        Texture2D<float4> frame : register(t0);
        RWTexture2D<uint> pixels : register(u0);
        [numthreads(8,8,1)]
        void main(uint3 index : SV_DispatchThreadID) {
            uint w,h;
            frame.GetDimensions(w,h);
            float2 stepSize = float2(w,h) / 192;
            float2 p = (float2(index.xy) + .25) * stepSize;
            float2 q = p + stepSize * .5;
            float3 color = (frame.Load(int3(p,0)).rgb + frame.Load(int3(q,0)).rgb +
                            frame.Load(int3(p.x,q.y,0)).rgb + frame.Load(int3(q.x,p.y,0)).rgb) * .25;
        #ifdef PQ
            color = saturate(color * 1.8);
        #endif
            uint3 rgb = uint3(color * 255 + .5);
            pixels[index.xy] = 0xff000000u | (rgb.r << 16) | (rgb.g << 8) | rgb.b;
        }
        """;

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(string source, nuint length, nint file, nint macros, nint include,
        string entry, string target, uint flags, uint extra, out nint code, nint errors);

    internal MpvFrameSampler(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D frame)
    {
        _context = context;
        try
        {
            string shader = frame.Description.Format == Format.R10G10B10A2_UNorm ? "#define PQ\n" + Shader : Shader;
            Marshal.ThrowExceptionForHR(D3DCompile(shader, (nuint)shader.Length, 0, 0, 0, "main", "cs_5_0", 0, 0, out var code, 0));
            using var blob = new Blob(code);
            _shader = device.CreateComputeShader(blob);
            _source = device.CreateShaderResourceView(frame);
            var desc = new Texture2DDescription
            {
                Width = Side, Height = Side, MipLevels = 1, ArraySize = 1,
                Format = Format.R32_UInt, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.UnorderedAccess,
            };
            _sample = device.CreateTexture2D(desc);
            _output = device.CreateUnorderedAccessView(_sample);
            desc.Usage = ResourceUsage.Staging;
            desc.BindFlags = BindFlags.None;
            desc.CPUAccessFlags = CpuAccessFlags.Read;
            _staging = device.CreateTexture2D(desc);
        }
        catch { Dispose(); throw; }
    }

    internal void Capture(bool direct, long position, Action<byte[], int, int, long, long> submit)
    {
        long now = Environment.TickCount64;
        if (_pending != 0)
        {
            // Mapping a freshly submitted texture would serialize GPU and CPU.
            var result = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait, out var map);
            if (result.Code == unchecked((int)0x887A000A)) return; // DXGI_ERROR_WAS_STILL_DRAWING
            result.CheckError();
            try
            {
                for (int row = 0; row < Side; row++)
                    new ReadOnlySpan<byte>((byte*)map.DataPointer + row * map.RowPitch, Side * 4)
                        .CopyTo(_pixels.AsSpan(row * Side * 4));
            }
            finally { _context.Unmap(_staging, 0); }
            if (now - _pending < 250) submit(_pixels, Side, Side, _pending, _position);
            _pending = 0;
        }
        if (_lastCapture != 0 && !PersonMaskGrid.CaptureDue(now - _lastCapture, position - _position)) return;
        // Only direct rendering binds the back buffer as an RTV. The normal
        // post-Present path reinstates that binding for ANGLE.
        if (direct) _context.OMSetRenderTargets(0, [], null);
        try
        {
            _context.CSSetShader(_shader);
            _context.CSSetShaderResource(0, _source);
            _context.CSSetUnorderedAccessView(0, _output);
            _context.Dispatch(Side / 8, Side / 8, 1);
        }
        finally
        {
            _context.CSSetUnorderedAccessView(0, null);
            _context.CSSetShaderResource(0, null);
            _context.CSSetShader(null);
        }
        _context.CopyResource(_staging, _sample);
        _pending = _lastCapture = now;
        _position = position;
    }

    public void Dispose()
    {
        _output?.Dispose();
        _staging?.Dispose();
        _sample?.Dispose();
        _source?.Dispose();
        _shader?.Dispose();
    }
}
#endif
