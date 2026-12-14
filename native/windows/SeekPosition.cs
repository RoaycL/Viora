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

    [DllImport(Core, EntryPoint = "viora_preferred_seek_ms_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    public static extern long PreferredStepMs(int seconds);

    public static long LocalResumeMs(long storedMs, long durationMs, bool seekable) =>
        ResumeMs(storedMs, durationMs, seekable ? 1 : 0);

    public static void CheckAbi()
    {
        var actual = AbiVersion();
        if (actual != ExpectedAbi || SeekMs(0, 0, -1) != 0 || ResumeMs(0, -1, 1) != 0)
            throw new BadImageFormatException($"Viora Core ABI {actual}; expected a compatible ABI {ExpectedAbi}.");
    }

    public static long TargetMs(long baseMs, long deltaMs, long? durationMs) =>
        SeekMs(baseMs, deltaMs, durationMs ?? -1);
}
