using System;
using System.Globalization;
using System.IO;

namespace Viora.WinUI.Mpv;

// mpv keeps its demuxer settings across loadfile. Never turn disk off while
// a previous file's large read-ahead limit could still be in effect.
internal sealed record PlayerBuffer(int Requested, int Limit, bool? Disk, string? Failure)
{
    internal string Summary => (Failure is null ? "" : $"设置 {Requested} MiB · ") +
        (Disk switch { true => "磁盘", false => "内存", _ => "模式未确认" }) +
        $" · 上限 {Limit} MiB" + (Failure is null ? "" : " · 已降级");

    internal static PlayerBuffer Apply(int requested, int memoryLimit, Func<string> directory,
        Func<string, string, bool> set, Func<string, string?> get)
    {
        bool Bytes(string key, int mb) => set(key, ((long)mb << 20).ToString(CultureInfo.InvariantCulture));
        bool Back(int mb) => Bytes("demuxer-max-back-bytes", Math.Clamp(mb / 4, 16, 128));
        bool Ahead(int mb) => Bytes("demuxer-max-bytes", mb);
        var safe = Math.Min(requested, memoryLimit);
        string? reason = null;
        if (requested > memoryLimit)
        {
            try
            {
                var folder = directory();
                if (!set("demuxer-cache-dir", folder) || get("demuxer-cache-dir") != folder) reason = "demuxer-cache-dir";
                else if (!set("cache-on-disk", "yes") || get("cache-on-disk") != "yes") reason = "cache-on-disk";
                else if (!Back(requested)) reason = "back-budget";
                else if (!Ahead(requested)) reason = "read-budget";
                else return new(requested, requested, true, null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                reason = "directory";
            }
        }

        // Even if the second property fails, attempt both limits. An unknown
        // high budget on a reused player must not be reported as safe.
        if (!(Ahead(safe) & Back(safe)))
            throw new InvalidOperationException("无法确认播放缓冲上限，请关闭播放器后重试");
        if (!set("cache-on-disk", "no") || get("cache-on-disk") != "no")
            return new(requested, safe, null, reason ?? "disk-reset");
        return new(requested, safe, false, reason);
    }

    internal static string WritableDirectory(string path)
    {
        var dir = Directory.CreateDirectory(path);
        using var probe = new FileStream(Path.Combine(dir.FullName, Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        probe.WriteByte(0);
        return dir.FullName;
    }
}
