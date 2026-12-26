// 跟随系统代理 and the player's disk cache: what 设置 offers for this PC alone. No WinUI here.
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

/// <summary>Windows' own proxy setting (设置 → 网络和 Internet → 代理), for every request of the app and the video.</summary>
internal static class SystemProxy
{
    public const string Key = "system_proxy";
    private static string[] _bypass = [];

    /// <summary>host:port in use now; null when off or when Windows has none.</summary>
    public static string? Current { get; private set; }

    public static void Apply(bool on)
    {
        var read = on ? Read() : null;
        (Current, _bypass) = (read?.Address, read?.Bypass ?? []);
        try { VioraEngineMethods.SetSystemProxy(Current, _bypass); }
        catch (EngineException)
        {
            // Not an address the engine can use: direct, as with none.
            (Current, _bypass) = (null, []);
            VioraEngineMethods.SetSystemProxy(null, []);
        }
        AppLog.Write($"system proxy: {(Current is null ? "none" : "in use")}");
    }

    private static (string Address, string[] Bypass)? Read()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            return Parse(key?.GetValue("ProxyEnable") is 1, key?.GetValue("ProxyServer") as string, key?.GetValue("ProxyOverride") as string);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    /// <summary>「host:port」 or 「http=host:port;https=host:port」, as Windows keeps it.</summary>
    public static (string Address, string[] Bypass)? Parse(bool enabled, string? server, string? bypass)
    {
        if (!enabled || string.IsNullOrWhiteSpace(server)) return null;
        string? For(string scheme) => server.Split(';').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith(scheme + "=", StringComparison.OrdinalIgnoreCase))?[(scheme.Length + 1)..];
        var address = server.Contains('=') ? For("https") ?? For("http") : server.Trim();
        if (string.IsNullOrEmpty(address)) return null;
        return (Regex.Replace(address, @"^\w+://", "").TrimEnd('/'),
            (bypass ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(b => b.ToLowerInvariant()).ToArray());
    }

    /// <summary>mpv's http-proxy for <paramref name="url"/>; empty = direct (this network, and what Windows leaves out).</summary>
    public static string ForPlayer(Uri url)
    {
        if (Current is not { } proxy || url.IsFile || url.IsLoopback || VioraEngineMethods.IsLanHost(url.Host)) return "";
        return _bypass.Any(b => Direct(b, url.Host.ToLowerInvariant())) ? "" : "http://" + proxy;
    }

    public static bool Direct(string pattern, string host) => pattern == "<local>" ? !host.Contains('.')
        : Regex.IsMatch(host, "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$", RegexOptions.CultureInvariant);
}

/// <summary>Where mpv buffers when 播放缓冲上限 is more than stays in memory.</summary>
internal static class PlaybackCache
{
    public static string Dir { get; } = Path.Combine(Path.GetTempPath(), "viora_play_cache");

    public static long Size()
    {
        try { return Directory.Exists(Dir) ? new DirectoryInfo(Dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>Files the player still uses stay; they go the next time.</summary>
    public static void Clear()
    {
        if (!Directory.Exists(Dir)) return;
        foreach (var file in Directory.GetFiles(Dir, "*", SearchOption.AllDirectories))
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
