using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Viora.WinUI;

internal enum NativeHttpsProvider { Emby = 1, Jellyfin = 2 }

// A user-entered route, never a server-supplied URL. The first slice accepts
// ordinary DNS/IPv4 with simple proxy path segments; no encoded path or IPv6.
internal sealed class NativeHttpsRoute
{
    internal NativeHttpsProvider Provider { get; }
    private readonly Uri _origin;
    private readonly byte[] _prefix;
    internal Uri PublicInfo { get; }
    internal Uri Login { get; }
    internal string EffectiveBase { get; }
    internal bool IsFixtureLoopback => _origin.IdnHost == "127.0.0.1";

    internal NativeHttpsRoute(NativeHttpsProvider provider, string input)
    {
        if (provider is not (NativeHttpsProvider.Emby or NativeHttpsProvider.Jellyfin)) throw Invalid();
        string prefix;
        try { (_origin, prefix) = NativeHttpsAddress.Parse(input); }
        catch (InvalidServerAddress) { throw Invalid(); }
        _prefix = Encoding.ASCII.GetBytes(prefix);
        Provider = provider;
        PublicInfo = Build((buffer, cap) => PlanPublic((int)Provider, _prefix, (uint)_prefix.Length, buffer, cap));
        Login = Build((buffer, cap) => PlanLogin((int)Provider, _prefix, (uint)_prefix.Length, buffer, cap));
        const string suffix = "/System/Info/Public";
        if (!PublicInfo.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal)) throw Invalid();
        EffectiveBase = _origin.GetLeftPart(UriPartial.Authority) + PublicInfo.AbsolutePath[..^suffix.Length];
    }

    internal Uri Views(string user)
    {
        byte[] id = Encoding.ASCII.GetBytes(user);
        return Build((buffer, cap) => PlanViews((int)Provider, _prefix, (uint)_prefix.Length,
            id, (uint)id.Length, buffer, cap));
    }

    internal Uri FirstItems(string user, string library)
    {
        byte[] userId = Encoding.ASCII.GetBytes(user), libraryId = Encoding.ASCII.GetBytes(library);
        return Build((buffer, cap) => PlanItems((int)Provider, _prefix, (uint)_prefix.Length, userId,
            (uint)userId.Length, libraryId, (uint)libraryId.Length, 0, buffer, cap));
    }

    private Uri Build(Func<byte[], uint, int> plan)
    {
        byte[] buffer = new byte[8192];
        int length = plan(buffer, (uint)buffer.Length);
        if (length < 1 || length > buffer.Length) throw Invalid();
        string raw = Encoding.ASCII.GetString(buffer, 0, length);
        if (raw[0] != '/' || raw.StartsWith("//", StringComparison.Ordinal) ||
            !Uri.TryCreate(_origin, raw, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.IdnHost != _origin.IdnHost || uri.Port != _origin.Port || uri.UserInfo.Length > 0 ||
            uri.Fragment.Length > 0 || uri.PathAndQuery != raw) throw Invalid();
        return uri;
    }

    private static NativeHttpsSession.Failure Invalid() => new(NativeHttpsSession.Reason.Endpoint);

    [DllImport("viora_core", EntryPoint = "viora_public_info_target_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int PlanPublic(int provider, byte[] prefix, uint prefixLength, [Out] byte[] buffer, uint capacity);
    [DllImport("viora_core", EntryPoint = "viora_login_target_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int PlanLogin(int provider, byte[] prefix, uint prefixLength, [Out] byte[] buffer, uint capacity);
    [DllImport("viora_core", EntryPoint = "viora_views_target_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int PlanViews(int provider, byte[] prefix, uint prefixLength, byte[] user, uint userLength,
        [Out] byte[] buffer, uint capacity);

    [DllImport("viora_core", EntryPoint = "viora_items_target_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int PlanItems(int provider, byte[] prefix, uint prefixLength, byte[] user, uint userLength,
        byte[] library, uint libraryLength, int offset, [Out] byte[] buffer, uint capacity);
}
