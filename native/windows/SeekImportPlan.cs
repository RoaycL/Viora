using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Viora.WinUI;

// Reads the bounded, explicit dry-run output only; never a Flutter configuration.
internal readonly record struct SeekImportPlan(int Seconds)
{
    internal const int MaxBytes = 4 * 1024;

    internal static SeekImportPlan Read(string selectedPath)
    {
        using var stream = File.Open(selectedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > MaxBytes) throw Invalid();
        var bytes = new byte[MaxBytes + 1];
        int length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        return Parse(bytes.AsMemory(0, length));
    }

    internal static SeekImportPlan Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaxBytes) throw Invalid();
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 3 });
            var root = Fields(doc.RootElement, "dryRun", "windows", "android-tv", "skipped");
            if (!root.TryGetValue("dryRun", out var dryRun) || dryRun.ValueKind != JsonValueKind.True ||
                !root.TryGetValue("windows", out var win) || !root.TryGetValue("android-tv", out var tv) ||
                !root.TryGetValue("skipped", out var skipped)) throw Invalid();
            var w = Fields(win, "seek-step-v1", "subtitle-v1");
            var t = Fields(tv, "native_seek_step_v1", "native_subtitle_v1", "native_buffer_mib_v1");
            var counts = Fields(skipped, "otherConfigFields", "otherPlaybackFields");
            if (!counts.TryGetValue("otherConfigFields", out var configCount) ||
                !counts.TryGetValue("otherPlaybackFields", out var playbackCount)) throw Invalid();
            _ = Integer(configCount);
            _ = Integer(playbackCount);
            bool winSubtitle = w.TryGetValue("subtitle-v1", out var ws);
            bool tvSubtitle = t.TryGetValue("native_subtitle_v1", out var ts);
            if (winSubtitle != tvSubtitle ||
                (winSubtitle && (Integer(ws) is > 4 || Integer(ws) != Integer(ts))) ||
                (t.TryGetValue("native_buffer_mib_v1", out var b) && Integer(b) is not (64 or 256 or 512 or 1024 or 2048)))
                throw Invalid();
            if (!w.TryGetValue("seek-step-v1", out var windows) ||
                !t.TryGetValue("native_seek_step_v1", out var android)) throw Invalid();
            int seconds = Integer(windows);
            if (seconds is not (5 or 10 or 15 or 30) || Integer(android) != seconds) throw Invalid();
            return new(seconds);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            throw Invalid();
        }
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement element, params string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Invalid();
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var member in element.EnumerateObject())
            if (Array.IndexOf(allowed, member.Name) < 0 || !result.TryAdd(member.Name, member.Value))
                throw Invalid();
        return result;
    }

    private static int Integer(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result) ||
            result < 0 || value.GetRawText()[0] == '-') throw Invalid();
        return result;
    }

    private static InvalidDataException Invalid() => new("Invalid seek import plan.");
}
