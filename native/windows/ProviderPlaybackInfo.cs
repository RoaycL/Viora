using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Viora.WinUI;

internal static class ProviderPlaybackInfo
{
    internal readonly record struct Playback(string Item, string Version, string? Session, long? DurationMs);
    internal sealed class Rejected(int code) : Exception($"Playback information rejected (core code {code}).")
    {
        internal int Code { get; } = code;
    }

    [DllImport("viora_core", EntryPoint = "viora_emby_select_v1", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    internal static extern int SelectIndex(int status, int providerFailure, int count, int requestedIndex);

    internal static Playback Decode(string item, string? requested, JsonElement body)
    {
        Rejected Invalid() => new(SelectIndex(200, 0, -1, -2));
        if (body.ValueKind != JsonValueKind.Object) throw Invalid();
        if (body.TryGetProperty("ErrorCode", out var error) &&
            error.ValueKind != JsonValueKind.Null &&
            (error.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(error.GetString())))
            throw new Rejected(SelectIndex(200, 1, -1, -2));
        if (!body.TryGetProperty("MediaSources", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw Invalid();
        string? session = null;
        if (body.TryGetProperty("PlaySessionId", out var sid) && sid.ValueKind != JsonValueKind.Null)
        {
            if (sid.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(sid.GetString())) throw Invalid();
            session = sid.GetString();
        }

        var versions = new List<(string Id, long? Ticks)>(rows.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int requestedIndex = requested is null ? -2 : -1;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("Id", out var id) ||
                id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()) ||
                !seen.Add(id.GetString()!)) throw Invalid();
            long? time = null;
            if (row.TryGetProperty("RunTimeTicks", out var duration) && duration.ValueKind != JsonValueKind.Null)
            {
                if (duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt64(out long ticks) || ticks < 0)
                    throw Invalid();
                time = ticks;
            }
            if (StringComparer.Ordinal.Equals(id.GetString(), requested)) requestedIndex = versions.Count;
            versions.Add((id.GetString()!, time));
        }
        int index = SelectIndex(200, 0, versions.Count, requestedIndex);
        if (index < 0) throw new Rejected(index);
        var version = versions[index];
        return new(item, version.Id, session, version.Ticks / 10_000);
    }
}
