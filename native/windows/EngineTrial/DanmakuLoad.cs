using System;
using System.Linq;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal enum DanmakuResult { Superseded, Failed, Applied }

// Owned by one player on its UI thread. A second pick supersedes the first
// even within the same episode. Only a committed result may change season preferences.
internal sealed class DanmakuLoad
{
    private long _revision;
    public DanmakuTrack? Track { get; private set; }
    public Exception? Failure { get; private set; }
    public string[] RetryKeys { get; private set; } = [];
    public bool Loading { get; private set; }
    public string? Status { get; private set; }

    public void Reset()
    {
        _revision++;
        Track = null;
        RetryKeys = [];
        Loading = false;
        Status = null;
        Failure = null;
    }

    public async Task<DanmakuResult> Run(Func<Task<DanmakuReport?>> fetch, bool download = false)
    {
        var revision = ++_revision;
        Loading = true;
        RetryKeys = [];
        Status = download ? "正在下载弹幕…" : "正在匹配弹幕…";
        Failure = null;
        try
        {
            var report = await fetch();
            if (revision != _revision) return DanmakuResult.Superseded;
            var sources = report?.Sources ?? [];
            RetryKeys = sources.Where(s => s.Retryable).Select(s => s.Key).ToArray();
            var failed = sources.Count(s => s.Outcome == DanmakuOutcome.Failed);
            var track = report?.Track;
            Status = failed == 0 ? null : $"有 {failed} 个弹幕源失败";
            if (track is null || track.Comments.Length == 0)
            {
                if (failed > 0 && failed == sources.Length)
                    Status = sources.Any(s => s.ErrorCode == "AuthRejected")
                        ? "弹幕源验证失败，请检查设置" : "弹幕源全部加载失败";
                else
                {
                    var why = track is null ? "未匹配" : track.RawCount == 0 ? "弹幕内容为空"
                        : $"已过滤全部 {track.FilteredCount} 条弹幕";
                    Status = failed == 0 ? why : $"{why} · {Status}";
                }
                return DanmakuResult.Failed;
            }
            Track = track;
            return DanmakuResult.Applied;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (revision != _revision) return DanmakuResult.Superseded;
            Failure = e;
            Status = download ? "弹幕下载失败" : "弹幕加载失败";
            return DanmakuResult.Failed;
        }
        finally
        {
            if (revision == _revision) Loading = false;
        }
    }
}
