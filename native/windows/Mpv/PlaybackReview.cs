using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace Viora.WinUI.Mpv;

// File-local review state. A single marker never instructs mpv to loop.
internal sealed class PlaybackReview
{
    public long? A { get; private set; }
    public long? B { get; private set; }
    public bool Active => B.HasValue;
    public void Clear() => A = B = null;

    public bool Mark(long at, long length)
    {
        if (at < 0 || at >= length || Active) return false;
        if (A is null) A = at;
        else if (at - A.Value >= 250) B = at;
        else return false;
        return true;
    }

    // Compare in seconds: 1.001 * 1000 can land just below the 1001 ms marker.
    public bool Outside(double seconds) => Active && (seconds < A / 1000d || seconds >= B / 1000d);

    // A seek beyond B disables mpv's native wrap. Guard the credits path even
    // when EOF and a playback restart reach the UI in the opposite order.
    public long? Wrap(long? at, bool eof) => Active && (eof || at >= B) ? A : null;

    // Chinese IMEs can enter the full-width forms of letters, digits and punctuation.
    public static string Input(string text) => string.Create(text.Length, text, static (output, original) =>
    {
        for (int i = 0; i < original.Length; i++)
            output[i] = original[i] is >= '！' and <= '～' ? (char)(original[i] - 0xfee0) : original[i];
    }).Trim().ToUpperInvariant();

    public static double? Timestamp(string text, double length)
    {
        var parts = Input(text).Split(':');
        if (parts.Length > 3 || !double.IsFinite(length) || length <= 0) return null;
        double value = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            var field = parts[i];
            var last = i == parts.Length - 1;
            var style = last ? NumberStyles.AllowDecimalPoint : NumberStyles.None;
            if (!double.TryParse(field, style, CultureInfo.InvariantCulture, out var n) ||
                !double.IsFinite(n) || i > 0 && n >= 60 || n < 0 || field.EndsWith('.') ||
                field.StartsWith('.') || field.Contains('.') && field.Length - field.IndexOf('.') > 4) return null;
            value = value * 60 + n;
        }
        return value < length ? value : null;
    }
}

internal sealed class TemporarySpeed
{
    private double? _saved;
    public bool Active => _saved.HasValue;

    public static string? Conflict(string key)
    {
        var action = key switch
        {
            "J" or "L" => "快退或快进", "K" => "播放或暂停", "M" => "静音", "N" => "切集",
            "I" => "媒体信息", "S" => "跳过片段", "A" => "切换音轨", "C" => "切换字幕",
            "F" => "全屏", "P" => "小窗", "D" => "弹幕", "B" => "区间循环",
            [>= '0' and <= '9'] => "按百分比跳转", _ => null,
        };
        if (action is not null) return $"与「{action}」快捷键冲突";
        return key is [>= 'A' and <= 'Z'] or "" ? null : "仅支持一个英文字母";
    }

    public bool Begin(double speed, Func<double, bool> apply)
    {
        if (Active || !double.IsFinite(speed) || speed <= 0) return false;
        if (!apply(Math.Min(6, Math.Max(2, speed * 2)))) return false;
        _saved = speed;
        return true;
    }

    public bool End(Func<double, bool> apply)
    {
        if (_saved is not double speed) return true;
        _saved = null;
        return apply(speed);
    }
}

internal static class VideoScreenshot
{
    // Keep the file chosen by the user intact on encoder errors, a media
    // change or a disk failure. The rename stays on the same volume.
    public static async Task Save(string path, Func<string, Task<bool>> capture, Func<bool> current)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择 PNG 文件", nameof(path));
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".viora-{Guid.NewGuid():N}.png");
        try
        {
            if (!await capture(temporary)) throw new IOException("视频帧编码失败");
            if (!current()) return;
            await Task.Run(() =>
            {
                using var file = File.OpenRead(temporary);
                Span<byte> header = stackalloc byte[8], end = stackalloc byte[12];
                file.ReadExactly(header);
                if (file.Length < 45 || !header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                    throw new InvalidDataException("视频帧不是完整 PNG 图像");
                file.Seek(-end.Length, SeekOrigin.End);
                file.ReadExactly(end);
                if (!end.SequenceEqual(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 }))
                    throw new InvalidDataException("PNG 图像未写完整");
            });
            if (current()) await Task.Run(() => File.Move(temporary, path, overwrite: true));
        }
        finally { await Task.Run(() => { if (File.Exists(temporary)) File.Delete(temporary); }); }
    }
}
