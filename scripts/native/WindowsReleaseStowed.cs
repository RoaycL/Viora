// Opt-in diagnostic for the GitHub-hosted LocalFile smoke. No dumps, symbols,
// string reads, process enumeration or product/runtime changes.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

public static partial class WindowsReleaseDesktop
{
    public sealed partial class Launch
    {
        public LibraryStowedObserver ObserveLibraryStowed()
        {
            if (NativeExitCode(0).HasValue) throw new InvalidOperationException("Owned app already exited.");
            return new LibraryStowedObserver(Process.Id, nativeProcess);
        }
    }

    // Microsoft documents x64 STOWED_EXCEPTION_INFORMATION V1/V2 in the WER API.
    // The array contains pointers; read only the known 12-byte header and HRESULT.
    // Never follow the error text, stacks, nested exceptions, or unknown signatures.
    internal static string LibraryStowedCodes(long array, long count, Func<long, int, byte[]> read)
    {
        if (!AlignedUserAddress(array) || count < 1 || count > 4) return "headers-unavailable";
        int bytes = (int)count * 8;
        byte[] pointers = read(array, bytes);
        if (pointers == null || pointers.Length != bytes) return "headers-unavailable";
        var codes = new List<string>();
        var seen = new HashSet<long>();
        for (int i = 0; i < bytes; i += 8)
        {
            long address = BitConverter.ToInt64(pointers, i);
            if (!AlignedUserAddress(address) || !seen.Add(address)) continue;
            byte[] header = read(address, 12);
            if (header == null || header.Length != 12) continue;
            uint size = BitConverter.ToUInt32(header, 0), signature = BitConverter.ToUInt32(header, 4);
            if ((size == 40 && signature == 0x53453031) || (size == 56 && signature == 0x53453032))
                codes.Add("0x" + BitConverter.ToUInt32(header, 8).ToString("X8"));
        }
        return codes.Count == 0 ? "headers-unavailable" : string.Join(",", codes);
    }

    private static bool AlignedUserAddress(long address)
    {
        // A cap for the x64 runner's user range, with room for the largest read.
        return address >= 0x10000 && address <= 0x00007FFFFFFFFFDF && (address & 7) == 0;
    }

    public sealed class LibraryStowedObserver : IDisposable
    {
        private readonly int pid;
        private readonly SafeWaitHandle process;
        private readonly Thread worker;
        private readonly ManualResetEventSlim ready = new ManualResetEventSlim();
        private volatile bool stop;
        private volatile bool armed;
        private volatile string status = "starting";
        private volatile string evidence = "none";

        internal LibraryStowedObserver(int ownedPid, SafeWaitHandle ownedProcess)
        {
            this.pid = ownedPid;
            this.process = ownedProcess;
            worker = new Thread(Pump) { IsBackground = true };
            worker.Start();
        }

        public string Status { get { return status; } }
        public string Evidence { get { return evidence; } }
        public bool WaitUntilArmed() { return ready.Wait(2500) && armed; }

        private byte[] Read(long address, int count)
        {
            var bytes = new byte[count];
            UIntPtr copied;
            return ReadProcessMemory(process, (IntPtr)address, bytes, (UIntPtr)(uint)count, out copied) &&
                copied.ToUInt64() == (ulong)count ? bytes : Array.Empty<byte>();
        }

        private void Pump()
        {
            bool attached = false, exited = false;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (IntPtr.Size != 8 || WaitForSingleObject(process, 0) != 258)
                { status = "owned-process-not-live-x64"; return; }
                buffer = Marshal.AllocHGlobal(176); // DEBUG_EVENT x64; union begins at +16.
                if (!DebugActiveProcess(pid)) { status = "attach-error-" + Marshal.GetLastWin32Error(); return; }
                attached = true;
                if (!DebugSetProcessKillOnExit(false)) { status = "kill-policy-error-" + Marshal.GetLastWin32Error(); return; }
                var limit = Stopwatch.StartNew();
                while (!stop && limit.ElapsedMilliseconds < 14000)
                {
                    if (!WaitForDebugEvent(buffer, 80))
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error == 121 || error == 1460) continue;
                        status = "debug-wait-error-" + error;
                        return;
                    }
                    int kind = Marshal.ReadInt32(buffer, 0), eventPid = Marshal.ReadInt32(buffer, 4);
                    int eventTid = Marshal.ReadInt32(buffer, 8);
                    uint disposition = kind == 1 ? 0x80010001u : 0x00010002u; // DBG_EXCEPTION_NOT_HANDLED / DBG_CONTINUE
                    bool initialize = false;
                    try
                    {
                        if (eventPid == pid && kind == 1)
                        {
                            uint code = unchecked((uint)Marshal.ReadInt32(buffer, 16));
                            // The debugger's own attach breakpoint is not an app exception.
                            initialize = !armed && code == 0x80000003u && Marshal.ReadInt32(buffer, 168) != 0;
                            if (initialize) disposition = 0x00010002u;
                            if (code == 0xC000027Bu && Marshal.ReadInt32(buffer, 40) >= 2 &&
                                Marshal.ReadInt32(buffer, 40) <= 15 && (evidence == "none" || evidence == "headers-unavailable"))
                                evidence = LibraryStowedCodes(Marshal.ReadInt64(buffer, 48), Marshal.ReadInt64(buffer, 56), Read);
                        }
                        if (kind == 3 || kind == 6) // CREATE_PROCESS / LOAD_DLL image-file handle, not a string.
                        {
                            IntPtr file = Marshal.ReadIntPtr(buffer, 16);
                            if (file != IntPtr.Zero && file != (IntPtr)(-1)) CloseHandle(file);
                        }
                        exited = eventPid == pid && kind == 5;
                    }
                    finally
                    {
                        // Never swallow app exceptions or leave a delivered event suspended.
                        if (!ContinueDebugEvent(eventPid, eventTid, disposition))
                            status = "debug-continue-error-" + Marshal.GetLastWin32Error();
                    }
                    if (status.StartsWith("debug-continue-error-", StringComparison.Ordinal)) return;
                    if (exited) { status = "process-exited"; return; }
                    if (initialize) { status = "armed"; armed = true; ready.Set(); }
                }
                status = stop ? "observation-ended" : "observation-budget-ended";
            }
            catch (Exception) { status = "observer-error"; }
            finally
            {
                if (attached && !exited && !DebugActiveProcessStop(pid)) status = "detach-error-" + Marshal.GetLastWin32Error();
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                ready.Set();
            }
        }

        public void Dispose()
        {
            stop = true;
            if (worker.Join(500)) ready.Dispose();
            else status = "observer-stopping";
        }
    }

    [DllImport("kernel32", SetLastError = true)] private static extern bool DebugActiveProcess(int pid);
    [DllImport("kernel32", SetLastError = true)] private static extern bool DebugActiveProcessStop(int pid);
    [DllImport("kernel32", SetLastError = true)] private static extern bool DebugSetProcessKillOnExit(bool kill);
    [DllImport("kernel32", SetLastError = true)] private static extern bool WaitForDebugEvent(IntPtr buffer, uint milliseconds);
    [DllImport("kernel32", SetLastError = true)] private static extern bool ContinueDebugEvent(int pid, int tid, uint disposition);
    [DllImport("kernel32", SetLastError = true)] private static extern bool ReadProcessMemory(
        SafeWaitHandle process, IntPtr address, [Out] byte[] bytes, UIntPtr count, out UIntPtr copied);
}
