#if VIORA_ENGINE || VIORA_MPV_TEST
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Viora.WinUI.Mpv;

/// <summary>Follows one player window. Only the last player using a display restores its HDR switch.</summary>
internal sealed class WindowsHdr : IDisposable
{
    // The adapter and target ID can be reused when a monitor is unplugged.
    internal readonly record struct Target(uint AdapterLow, int AdapterHigh, uint Id, string DevicePath);

    // See DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2 in wingdi.h. Active color mode
    // and the user's saved HDR setting are distinct when OS policy intervenes.
    internal readonly record struct Color(uint Flags, uint? Mode)
    {
        private const uint Supported = 1, Active = 2, WideColor = 4, Limited = 8,
            HdrSupported = 16, HdrEnabled = 32;
        public bool IsHdr => Mode is null
            ? (Flags & (Supported | Active | WideColor)) == (Supported | Active)
            : Mode == 2 && (Flags & Active) != 0;
        public bool Selected => Mode is null ? IsHdr : (Flags & HdrEnabled) != 0;
        public bool CanEnable => Mode is null
            ? (Flags & (Supported | Active | WideColor | Limited)) == Supported
            : Mode == 0 && (Flags & (HdrSupported | HdrEnabled | Active | Limited)) == HdrSupported;
    }

    internal interface IDisplay
    {
        Target? Find(nint window);
        Color Read(Target target);
        void Set(Target target, bool modern, bool enabled);
    }

    private sealed class Lease(IDisplay display, bool modern, bool changed)
    {
        internal readonly IDisplay Display = display;
        internal readonly bool Modern = modern;
        internal bool Changed = changed;
        internal bool Confirmed;
        internal int Players;
    }

    // Serialize read/change/verify/restore across overlapping player lifetimes.
    // The UI thread never takes this lock, even on the way out of the app.
    private static readonly Dictionary<Target, Lease> Leases = new();
    private static bool _exiting;
    private readonly IDisplay _display;
    private readonly object _requests = new();
    private Task<bool> _pending = Task.FromResult(false);
    private int _version;
    private nint _window;
    private bool _requested, _disposed;
    private Target? _held, _attempted;
    private volatile string _status = "未启用";
    public string Status => _status;

    static WindowsHdr()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            lock (Leases)
            {
                _exiting = true;
                foreach (var (target, lease) in Leases) Restore(target, lease);
                Leases.Clear();
            }
        };
    }

    public WindowsHdr() : this(new DisplayConfig()) { }
    internal WindowsHdr(IDisplay display) => _display = display;

    public static double RefreshRate(nint window)
    {
        try { return DisplayConfig.Hertz(window); }
        catch (Exception error) when (error is not OutOfMemoryException) { return 0; }
    }

    internal static double Hertz(uint numerator, uint denominator)
    {
        var hz = numerator / (double)denominator;
        return hz is >= 20 and <= 1000 ? hz : 0;
    }

    /// <summary>Pass true only for HDR content with HDR output enabled. Repeat on monitor changes.</summary>
    public Task<bool> UpdateAsync(nint window, bool requested)
    {
        lock (_requests)
        {
            if (_disposed) return Task.FromResult(false);
            if (_requested == requested && (!requested || (_window == window && !_pending.IsCompleted))) return _pending;
            _requested = requested;
            _window = window;
            int version = Interlocked.Increment(ref _version);
            return _pending = Task.Run(() => Update(window, requested, version));
        }
    }

    public void Dispose()
    {
        lock (_requests)
        {
            _ = UpdateAsync(0, false);
            _disposed = true;
        }
    }

    private bool Update(nint window, bool requested, int version)
    {
        lock (Leases)
        {
            bool Stale() => _exiting || version != Volatile.Read(ref _version);
            if (Stale()) return false;
            try
            {
                var current = requested ? _display.Find(window) : null;
                if (_attempted != current) _attempted = null;
                if (_held != current && !Release()) return false;
                if (current is not { } target)
                {
                    _status = requested ? "无法确定唯一显示器" : "未启用";
                    return false;
                }

                Color color = _display.Read(target);
                if (Stale()) return false;
                if (Leases.TryGetValue(target, out var lease))
                {
                    // A manual change in Windows takes precedence. Do not fight it on every tick.
                    if (!color.Selected) lease.Changed = false;
                    if (!color.IsHdr)
                    {
                        _attempted = target;
                        _status = "系统 HDR 已关闭";
                        Release();
                        return false;
                    }
                }
                else
                {
                    if (!color.IsHdr)
                    {
                        if (!color.CanEnable) { _status = "当前显示模式不支持 HDR"; return false; }
                        if (_attempted == target) return false;
                        if (_display.Find(window) != target || Stale()) return false;
                        _attempted = target;
                        _status = "正在开启 HDR";
                        _display.Set(target, color.Mode.HasValue, true);
                        Log("enable", "requested");
                    }
                    lease = new Lease(_display, color.Mode.HasValue, !color.IsHdr);
                    Leases.Add(target, lease);
                }
                if (_held is null)
                {
                    _held = target;
                    lease.Players++;
                }
                if (!color.IsHdr)
                {
                    // Some drivers return before the mode change reaches the compositor.
                    for (int retry = 0; retry < 10 && !Stale(); retry++)
                    {
                        if (retry > 0) Thread.Sleep(100);
                        if (Stale()) break;
                        if (_display.Read(target) is { Selected: true, IsHdr: true })
                        {
                            lease.Confirmed = true;
                            if (_display.Find(window) != target) break;
                            _status = "已自动开启 HDR";
                            Log("enable", "active");
                            return !Stale();
                        }
                    }
                    _status = "HDR 切换未生效";
                    Log("enable", "unconfirmed");
                    Release();
                    return false;
                }
                _status = lease.Changed ? "已自动开启 HDR" : "系统 HDR 已开启";
                return true;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (_status != "无法切换系统 HDR") Log("update", "failed", error);
                _status = "无法切换系统 HDR";
                Release();
                return false;
            }
        }
    }

    private bool Release()
    {
        if (_held is not { } target) return true;
        _held = null;
        var lease = Leases[target];
        if (--lease.Players > 0) return true;
        Leases.Remove(target);
        if (Restore(target, lease)) return true;
        _status = "HDR 恢复失败，请检查系统显示设置";
        return false;
    }

    private static bool Restore(Target target, Lease lease)
    {
        if (!lease.Changed) return true;
        bool submitted = false;
        for (int retry = 0; retry < 10; retry++)
        {
            if (retry > 0) Thread.Sleep(100);
            try
            {
                // On shutdown an accepted enable request may still be pending.
                // Countermand it even when the first read still shows SDR.
                if (!lease.Display.Read(target).Selected && (lease.Confirmed || submitted))
                {
                    Log("restore", "done");
                    return true;
                }
                if (submitted) continue;
                lease.Display.Set(target, lease.Modern, false);
                submitted = true;
            }
            // A mode change may transiently invalidate the path. Recheck its
            // physical identity on every attempt. Never repeat a successful set.
            catch (Win32Exception e) when (retry < 2 && e.NativeErrorCode is 31 or 122 or 170 or 1167) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Log("restore", "failed", error);
                return false;
            }
        }
        Log("restore", "unconfirmed");
        return false;
    }

    private static void Log(string stage, string outcome, Exception? error = null)
    {
        string message = $"operation=windowsHdr stage={stage} outcome={outcome}";
        if (error is not null) message += $" error={error.GetType().Name} code={((error as Win32Exception)?.NativeErrorCode ?? error.HResult)}";
#if VIORA_ENGINE
        EngineTrial.AppLog.Write(message);
#endif
        MpvTrace.Write(message);
    }

    // Native layouts from wingdi.h. LUID is a pair of 32-bit fields aligned to 4 bytes.
    private sealed unsafe class DisplayConfig : IDisplay
    {
        private const uint ActivePaths = 2, SourceName = 1, TargetName = 2, AdvancedInfo = 9,
            AdvancedState = 10, AdvancedInfo2 = 15, HdrState = 16;
        [StructLayout(LayoutKind.Sequential)]
        private struct Endpoint { public uint Low; public int High; public uint Id; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Header { public uint Type, Size; public Endpoint Device; }
        [StructLayout(LayoutKind.Explicit, Size = 72)]
        private struct PathInfo
        {
            [FieldOffset(0)] public Endpoint Source;
            [FieldOffset(20)] public Endpoint Target;
            [FieldOffset(48)] public uint Numerator;
            [FieldOffset(52)] public uint Denominator;
            [FieldOffset(60)] public int Available;
        }
        [StructLayout(LayoutKind.Sequential, Size = 64)] private struct ModeInfo { }
        [StructLayout(LayoutKind.Explicit, Size = 104)]
        private struct MonitorInfo
        {
            [FieldOffset(0)] public uint Size;
            [FieldOffset(40)] public fixed char Name[32];
        }
        [StructLayout(LayoutKind.Explicit, Size = 84)]
        private struct Source
        {
            [FieldOffset(0)] public Header Header;
            [FieldOffset(20)] public fixed char Name[32];
        }
        [StructLayout(LayoutKind.Explicit, Size = 420)]
        private struct Physical
        {
            [FieldOffset(0)] public Header Header;
            [FieldOffset(164)] public fixed char Name[128];
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Info { public Header Header; public uint Flags, Encoding, Bits, Mode; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Change { public Header Header; public uint Enable; }

        [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
        [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetMonitorInfoW(nint monitor, MonitorInfo* info);
        [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint paths, PathInfo* path,
            ref uint modes, ModeInfo* mode, nint topology);
        [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(void* request);
        [DllImport("user32.dll")] private static extern int DisplayConfigSetDeviceInfo(void* request);

        public Target? Find(nint window)
        {
            if (ActivePath(window) is not { } entry) return null;
            var id = entry.Target;
            string path = DevicePath(id);
            return path.Length == 0 ? null : new Target(id.Low, id.High, id.Id, path);
        }

        internal static double Hertz(nint window) => ActivePath(window) is { } path
            ? WindowsHdr.Hertz(path.Numerator, path.Denominator) : 0;

        private static PathInfo? ActivePath(nint window)
        {
            if (window == 0) return null;
            var monitor = MonitorFromWindow(window, 0);
            var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
            if (monitor == 0 || GetMonitorInfoW(monitor, &info) == 0) return null;
            var name = new string(info.Name, 0, 32).TrimEnd('\0');
            if (name.Length == 0) return null;
            // On Windows 11 read the desktop's virtual refresh rate under DRR.
            const uint VirtualModeAware = 0x10, VirtualRefreshRateAware = 0x40;
            uint flags = ActivePaths;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) flags |= VirtualModeAware | VirtualRefreshRateAware;
            for (int attempt = 0; ; attempt++)
            {
                Check(GetDisplayConfigBufferSizes(flags, out uint paths, out uint modes));
                if (paths == 0 || modes == 0) return null;
                var entries = new PathInfo[paths];
                int result;
                fixed (PathInfo* p = entries)
                fixed (ModeInfo* m = new ModeInfo[modes])
                    result = QueryDisplayConfig(flags, ref paths, p, ref modes, m, 0);
                if (result == 122 && attempt < 2) continue; // ERROR_INSUFFICIENT_BUFFER during hotplug
                Check(result);
                PathInfo? found = null;
                for (int i = 0; i < paths; i++)
                {
                    var entry = entries[i];
                    var source = new Source { Header = new() { Type = SourceName, Size = (uint)sizeof(Source), Device = entry.Source } };
                    Check(DisplayConfigGetDeviceInfo(&source));
                    if (!name.Equals(new string(source.Name, 0, 32).TrimEnd('\0'), StringComparison.OrdinalIgnoreCase)) continue;
                    if (entry.Available == 0 || found is not null) return null; // cloned or disconnected
                    found = entry;
                }
                return found;
            }
        }

        private static string DevicePath(Endpoint id)
        {
            var info = new Physical { Header = new() { Type = TargetName, Size = (uint)sizeof(Physical), Device = id } };
            Check(DisplayConfigGetDeviceInfo(&info));
            return new string(info.Name, 0, 128).TrimEnd('\0');
        }

        private static Header For(Target target, uint kind, int size)
        {
            var id = new Endpoint { Low = target.AdapterLow, High = target.AdapterHigh, Id = target.Id };
            if (!target.DevicePath.Equals(DevicePath(id), StringComparison.OrdinalIgnoreCase))
                throw new Win32Exception(1167); // ERROR_DEVICE_NOT_CONNECTED
            return new Header { Type = kind, Size = (uint)size, Device = id };
        }

        public Color Read(Target target)
        {
            var info = new Info { Header = For(target, AdvancedInfo2, sizeof(Info)) };
            int result = DisplayConfigGetDeviceInfo(&info);
            if (result == 0) return new Color(info.Flags, info.Mode);
            // SDR auto color management exists since 22H2. Do not treat an
            // ambiguous advanced-color bit as HDR on an ACM-capable system.
            if (result is not (87 or 50) || OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) Check(result);
            info.Header.Type = AdvancedInfo;
            info.Header.Size -= sizeof(uint);
            Check(DisplayConfigGetDeviceInfo(&info));
            return new Color(info.Flags, null);
        }

        public void Set(Target target, bool modern, bool enabled)
        {
            var request = new Change { Header = For(target, modern ? HdrState : AdvancedState, sizeof(Change)), Enable = enabled ? 1u : 0u };
            Check(DisplayConfigSetDeviceInfo(&request));
        }

        private static void Check(int code)
        {
            if (code != 0) throw new Win32Exception(code);
        }
    }
}
#endif
