using System;
using System.Runtime.InteropServices;

namespace Viora.WinUI;

internal static class SeekPosition
{
    private const string Core = "viora_core";
    private const uint ExpectedAbi = 1;

    [DllImport(Core, EntryPoint = "viora_abi_version", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern uint AbiVersion();

    [DllImport(Core, EntryPoint = "viora_seek_ms_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern long SeekMs(long baseMs, long deltaMs, long durationMs);

    [DllImport(Core, EntryPoint = "viora_local_resume_ms_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern long ResumeMs(long storedMs, long durationMs, int seekable);

    [DllImport(Core, EntryPoint = "viora_bookmark_step_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    internal static extern int BookmarkStep(int phase, int signal, long positionMs);

    [DllImport(Core, EntryPoint = "viora_preferred_seek_ms_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    public static extern long PreferredStepMs(int seconds);

    public static long LocalResumeMs(long storedMs, long durationMs, bool seekable) =>
        ResumeMs(storedMs, durationMs, seekable ? 1 : 0);

#if DEBUG
    [DllImport(Core, EntryPoint = "viora_provider_resume_ms_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern long ClassifyProviderResume(long ticks, long durationMs, int seekable);

    internal static long ProviderResumeMs(long ticks, long durationMs, bool seekable) =>
        ClassifyProviderResume(ticks, durationMs, seekable ? 1 : 0);
#endif

    public static void CheckAbi()
    {
        var actual = AbiVersion();
        if (actual != ExpectedAbi || SeekMs(0, 0, -1) != 0 || ResumeMs(0, -1, 1) != 0 || BookmarkStep(0, 0, 0) != 1)
            throw new BadImageFormatException($"Viora Core ABI {actual}; expected a compatible ABI {ExpectedAbi}.");
    }

    public static long TargetMs(long baseMs, long deltaMs, long? durationMs) =>
        SeekMs(baseMs, deltaMs, durationMs ?? -1);
}
