#if DEBUG
using System;
using System.Runtime.InteropServices;
using Windows.Graphics.DirectX.Direct3D11;

internal static class FrameSurface
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Description
    {
        public uint Width, Height, MipLevels, ArraySize, Format, Samples, Quality, Usage, BindFlags, CpuAccess, MiscFlags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTexture(IntPtr device, in Description description, IntPtr initialData, out IntPtr texture);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driver, IntPtr software, uint flags,
        IntPtr levels, uint levelCount, uint sdk, out IntPtr device, IntPtr selectedLevel, IntPtr immediateContext);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateDirect3D11SurfaceFromDXGISurface(IntPtr dxgiSurface, out IntPtr inspectable);

    internal static IDirect3DSurface Create()
    {
        IntPtr device = IntPtr.Zero, texture = IntPtr.Zero, dxgi = IntPtr.Zero, inspectable = IntPtr.Zero;
        try
        {
            const uint bgraSupport = 0x20;
            int hr = D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, bgraSupport,
                IntPtr.Zero, 0, 7, out device, IntPtr.Zero, IntPtr.Zero);
            if (hr < 0)
            {
                Release(device);
                Marshal.ThrowExceptionForHR(D3D11CreateDevice(IntPtr.Zero, 5, IntPtr.Zero, bgraSupport,
                    IntPtr.Zero, 0, 7, out device, IntPtr.Zero, IntPtr.Zero));
            }
            // ID3D11Device::CreateTexture2D; C# projection doesn't provide D3D11 device APIs.
            var create = Marshal.GetDelegateForFunctionPointer<CreateTexture>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(device), 5 * IntPtr.Size));
            var desc = new Description
            {
                Width = 640, Height = 360, MipLevels = 1, ArraySize = 1, Format = 87, Samples = 1, BindFlags = 0x28,
            };
            Marshal.ThrowExceptionForHR(create(device, in desc, IntPtr.Zero, out texture));
            // IDXGISurface on the back buffer required by the WinRT Direct3D bridge.
            Guid surface = new("cafcb56c-6ac3-4889-bf47-9e23bbd260ec");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(texture, in surface, out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11SurfaceFromDXGISurface(dxgi, out inspectable));
            return WinRT.MarshalInterface<IDirect3DSurface>.FromAbi(inspectable);
        }
        finally
        {
            Release(inspectable);
            Release(dxgi);
            Release(texture);
            Release(device);
        }
    }

    private static void Release(IntPtr pointer)
    {
        if (pointer != IntPtr.Zero) Marshal.Release(pointer);
    }
}
#endif
