#if VIORA_ENGINE || VIORA_MPV_TEST
using System;
using System.Runtime.InteropServices;

namespace Viora.WinUI.Mpv;

/// <summary>ANGLE's EGL (OpenGL ES on Direct3D 11), as media_kit ships it, for libmpv's OpenGL renderer.</summary>
internal static unsafe partial class AngleNative
{
    private const string Egl = "libEGL.dll";

    public const int None = 0x3038, RedSize = 0x3024, GreenSize = 0x3023, BlueSize = 0x3022, AlphaSize = 0x3021,
        DepthSize = 0x3025, StencilSize = 0x3026, SurfaceType = 0x3033, PbufferBit = 0x0001, RenderableType = 0x3040,
        OpenGlEs2Bit = 0x0004, OpenGlEs3Bit = 0x0040, ContextClientVersion = 0x3098, Width = 0x3057, Height = 0x3056,
        PlatformDeviceExt = 0x313F, D3D11DeviceAngle = 0x33A1, D3DTextureAngle = 0x33A3, Success = 0x3000;

    [LibraryImport(Egl, EntryPoint = "eglCreateDeviceANGLE")]
    public static partial IntPtr CreateDeviceANGLE(int deviceType, IntPtr nativeDevice, IntPtr* attribs);
    [LibraryImport(Egl, EntryPoint = "eglReleaseDeviceANGLE")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReleaseDeviceANGLE(IntPtr device);
    [LibraryImport(Egl, EntryPoint = "eglGetPlatformDisplay")]
    public static partial IntPtr GetPlatformDisplay(int platform, IntPtr nativeDisplay, IntPtr* attribs);
    [LibraryImport(Egl, EntryPoint = "eglInitialize")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Initialize(IntPtr display, out int major, out int minor);
    [LibraryImport(Egl, EntryPoint = "eglTerminate")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Terminate(IntPtr display);
    [LibraryImport(Egl, EntryPoint = "eglChooseConfig")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ChooseConfig(IntPtr display, int* attribs, IntPtr* configs, int size, out int count);
    [LibraryImport(Egl, EntryPoint = "eglCreateContext")]
    public static partial IntPtr CreateContext(IntPtr display, IntPtr config, IntPtr shareContext, int* attribs);
    [LibraryImport(Egl, EntryPoint = "eglDestroyContext")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyContext(IntPtr display, IntPtr context);
    [LibraryImport(Egl, EntryPoint = "eglCreatePbufferSurface")]
    public static partial IntPtr CreatePbufferSurface(IntPtr display, IntPtr config, int* attribs);
    [LibraryImport(Egl, EntryPoint = "eglCreatePbufferFromClientBuffer")]
    public static partial IntPtr CreatePbufferFromClientBuffer(IntPtr display, int bufferType, IntPtr buffer, IntPtr config, int* attribs);
    [LibraryImport(Egl, EntryPoint = "eglDestroySurface")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroySurface(IntPtr display, IntPtr surface);
    [LibraryImport(Egl, EntryPoint = "eglMakeCurrent")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool MakeCurrent(IntPtr display, IntPtr draw, IntPtr read, IntPtr context);
    [LibraryImport(Egl, EntryPoint = "eglGetError")]
    public static partial int GetError();
    [LibraryImport(Egl, EntryPoint = "eglGetProcAddress", StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr GetProcAddress(string name);

    /// <summary>mpv's get_proc_address callback: (void* ctx, const char* name) → function pointer.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    public static IntPtr MpvGetProcAddress(IntPtr ctx, IntPtr name)
    {
        var text = Marshal.PtrToStringUTF8(name);
        return text is null ? IntPtr.Zero : GetProcAddress(text);
    }
}
#endif
