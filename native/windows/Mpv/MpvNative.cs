#if VIORA_ENGINE || VIORA_MPV_TEST
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Viora.WinUI.Mpv;

/// <summary>
/// libmpv's C API (client.h, render.h, render_gl.h), the same library the stable
/// app plays with on Windows (media_kit's libmpv-2.dll build).
/// </summary>
internal static unsafe partial class MpvNative
{
    private const string Lib = "libmpv-2.dll";

    public const int FormatNone = 0, FormatString = 1, FormatFlag = 3, FormatInt64 = 4, FormatDouble = 5;

    public const int EventNone = 0, EventShutdown = 1, EventLogMessage = 2, EventCommandReply = 5, EventStartFile = 6, EventEndFile = 7,
        EventFileLoaded = 8, EventVideoReconfig = 17, EventSeek = 20, EventPlaybackRestart = 21, EventPropertyChange = 22;

    public const int EndFileEof = 0, EndFileStop = 2, EndFileQuit = 3, EndFileError = 4, EndFileRedirect = 5;

    public const int RenderParamInvalid = 0, RenderParamApiType = 1, RenderParamOpenGlInitParams = 2,
        RenderParamOpenGlFbo = 3, RenderParamFlipY = 4, RenderParamAdvancedControl = 10;

    public const ulong RenderUpdateFrame = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct Event
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserdata;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EventProperty
    {
        public IntPtr Name;
        public int Format;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EndFileData
    {
        public int Reason;
        public int Error;
        public long PlaylistEntryId;
        public long PlaylistInsertId;
        public int PlaylistInsertNumEntries;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LogMessageData
    {
        public IntPtr Prefix;
        public IntPtr Level;
        public IntPtr Text;
        public int LogLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RenderParam
    {
        public int Type;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct OpenGlInitParams
    {
        public IntPtr GetProcAddress;
        public IntPtr GetProcAddressCtx;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct OpenGlFbo
    {
        public int Fbo;
        public int W;
        public int H;
        public int InternalFormat;
    }

    [LibraryImport(Lib, EntryPoint = "mpv_create")] public static partial IntPtr Create();
    [LibraryImport(Lib, EntryPoint = "mpv_initialize")] public static partial int Initialize(IntPtr ctx);
    [LibraryImport(Lib, EntryPoint = "mpv_terminate_destroy")] public static partial void TerminateDestroy(IntPtr ctx);
    [LibraryImport(Lib, EntryPoint = "mpv_error_string")] public static partial IntPtr ErrorString(int error);
    [LibraryImport(Lib, EntryPoint = "mpv_free")] public static partial void Free(IntPtr data);
    [LibraryImport(Lib, EntryPoint = "mpv_set_option_string", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetOptionString(IntPtr ctx, string name, string data);
    [LibraryImport(Lib, EntryPoint = "mpv_set_property_string", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetPropertyString(IntPtr ctx, string name, string data);
    [LibraryImport(Lib, EntryPoint = "mpv_set_property", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetProperty(IntPtr ctx, string name, int format, void* data);
    [LibraryImport(Lib, EntryPoint = "mpv_get_property", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int GetProperty(IntPtr ctx, string name, int format, void* data);
    [LibraryImport(Lib, EntryPoint = "mpv_get_property_string", StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr GetPropertyString(IntPtr ctx, string name);
    [LibraryImport(Lib, EntryPoint = "mpv_observe_property", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int ObserveProperty(IntPtr ctx, ulong replyUserdata, string name, int format);
    [LibraryImport(Lib, EntryPoint = "mpv_unobserve_property")]
    public static partial int UnobserveProperty(IntPtr ctx, ulong replyUserdata);
    [LibraryImport(Lib, EntryPoint = "mpv_command")] public static partial int Command(IntPtr ctx, IntPtr* args);
    [LibraryImport(Lib, EntryPoint = "mpv_command_async")] public static partial int CommandAsync(IntPtr ctx, ulong replyUserdata, IntPtr* args);
    [LibraryImport(Lib, EntryPoint = "mpv_request_log_messages", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int RequestLogMessages(IntPtr ctx, string minLevel);
    [LibraryImport(Lib, EntryPoint = "mpv_wait_event")] public static partial Event* WaitEvent(IntPtr ctx, double timeout);
    [LibraryImport(Lib, EntryPoint = "mpv_wakeup")] public static partial void Wakeup(IntPtr ctx);

    [LibraryImport(Lib, EntryPoint = "mpv_render_context_create")]
    public static partial int RenderContextCreate(out IntPtr res, IntPtr mpv, RenderParam* parameters);
    [LibraryImport(Lib, EntryPoint = "mpv_render_context_set_update_callback")]
    public static partial void RenderContextSetUpdateCallback(IntPtr ctx, IntPtr callback, IntPtr callbackCtx);
    [LibraryImport(Lib, EntryPoint = "mpv_render_context_update")] public static partial ulong RenderContextUpdate(IntPtr ctx);
    [LibraryImport(Lib, EntryPoint = "mpv_render_context_render")] public static partial int RenderContextRender(IntPtr ctx, RenderParam* parameters);
    [LibraryImport(Lib, EntryPoint = "mpv_render_context_report_swap")] public static partial void RenderContextReportSwap(IntPtr ctx);
    [LibraryImport(Lib, EntryPoint = "mpv_render_context_free")] public static partial void RenderContextFree(IntPtr ctx);

    public static string? Utf8(IntPtr p) => p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);

    public static string Error(int code) => Utf8(ErrorString(code)) ?? code.ToString();

    /// <summary>A NULL-terminated array of UTF-8 strings for mpv_command, freed by the caller via <see cref="FreeArgs"/>.</summary>
    public static IntPtr* Args(string[] args)
    {
        var array = (IntPtr*)NativeMemory.Alloc((nuint)(args.Length + 1), (nuint)sizeof(IntPtr));
        for (int i = 0; i < args.Length; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(args[i]);
            var p = (byte*)NativeMemory.Alloc((nuint)bytes.Length + 1);
            bytes.AsSpan().CopyTo(new Span<byte>(p, bytes.Length));
            p[bytes.Length] = 0;
            array[i] = (IntPtr)p;
        }
        array[args.Length] = IntPtr.Zero;
        return array;
    }

    public static void FreeArgs(IntPtr* array)
    {
        for (int i = 0; array[i] != IntPtr.Zero; i++) NativeMemory.Free((void*)array[i]);
        NativeMemory.Free(array);
    }
}
#endif
