using System;
using System.Runtime.InteropServices;
using Viora.WinUI.Mpv;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

internal static class RtxTest
{
    public static void Run()
    {
        if (RtxSuperResolution.InputSize(1280, 720, 3840, 2160) != (1280, 720) ||
            RtxSuperResolution.InputSize(640, 480, 1920, 1080) != (854, 480) ||
            RtxSuperResolution.InputSize(1280, 720, 1920, 1200) != (1280, 800) ||
            RtxSuperResolution.IsCandidate(1280, 720, 1280, 1080) ||
            RtxSuperResolution.IsCandidate(1279, 719, 1280, 720) ||
            RtxSuperResolution.IsCandidate(0, 480, 1280, 720) ||
            RtxSuperResolution.IsCandidate(int.MaxValue, 480, 1280, 720))
            throw new InvalidOperationException("VSR would crop the image, use odd NV12 dimensions or double-scale");
        if (!RtxSuperResolution.IsSupportedAdapter(0x10DE, "NVIDIA GeForce RTX 3060") ||
            RtxSuperResolution.IsSupportedAdapter(0x10DE, "NVIDIA GeForce GTX 1080") ||
            RtxSuperResolution.IsSupportedAdapter(0x1414, "RTX") ||
            RtxSuperResolution.IsSupportedAdapter(0x10DE, null))
            throw new InvalidOperationException("RTX adapter detection failed");
        Console.WriteLine("PASS VSR aspect, upscaling and adapter checks");
        if (!OperatingSystem.IsWindows()) return;

        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0];
        if (D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                levels, out var gpu, out _, out var immediate).Failure)
            D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport,
                levels, out gpu, out _, out immediate).CheckError();
        using var device = gpu!;
        using var context = immediate!;
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgi.GetAdapter();
        var info = adapter.Description;
        var desc = new Texture2DDescription
        {
            Width = 1920, Height = 1080, MipLevels = 1, ArraySize = 1, SampleDescription = new SampleDescription(1, 0),
            Format = Format.B8G8R8A8_UNorm, BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        };
        using var target = device.CreateTexture2D(desc);
        using var scaler = RtxSuperResolution.TryCreate(device, context, target, 1280, 720, out var status);
        if (scaler is null)
        {
            if (Environment.GetEnvironmentVariable("VIORA_MPV_REQUIRE_RTX") == "1")
                throw new InvalidOperationException($"VSR required on {info.Description} ({status})");
            Console.WriteLine($"VSR unavailable on {info.Description} ({status}), skipping hardware pixel test");
            return;
        }
        if (!RtxSuperResolution.IsSupportedAdapter((int)info.VendorId, info.Description))
            throw new InvalidOperationException("Non-RTX adapter entered the VSR path");

        using var view = device.CreateRenderTargetView(scaler.Input);
        desc.BindFlags = BindFlags.None;
        desc.Usage = ResourceUsage.Staging;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        using var readback = device.CreateTexture2D(desc);
        foreach (bool red in new[] { true, false })
        {
            context.OMSetRenderTargets(view, null);
            context.ClearRenderTargetView(view, new Color4(red ? 1f : 0f, 0f, red ? 0f : 1f, 1f));
            if (!scaler.TryBlit(out var error)) throw new InvalidOperationException(error);
            context.CopyResource(readback, target);
            var map = context.Map(readback, 0, MapMode.Read);
            try
            {
                int pixel = Marshal.ReadInt32(map.DataPointer, (int)map.RowPitch * 540 + 960 * 4);
                int r = (pixel >> 16) & 255, b = pixel & 255;
                if (red ? r < 180 || b > 70 : b < 180 || r > 70)
                    throw new InvalidOperationException($"Incorrect VSR video processor output 0x{pixel:X8}, red={red}");
            }
            finally { context.Unmap(readback, 0); }
        }
        Console.WriteLine("PASS NVIDIA extension accepted and video processor output changed on consecutive frames");
    }
}
