using System;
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
    public bool Loading { get; private set; }
    public string? Status { get; private set; }

    public void Reset()
    {
        _revision++;
        Track = null;
        Loading = false;
        Status = null;
        Failure = null;
    }

    public async Task<DanmakuResult> Run(Func<Task<DanmakuTrack?>> fetch, bool download = false)
    {
        var revision = ++_revision;
        Loading = true;
        Status = download ? "正在下载弹幕…" : "正在匹配弹幕…";
        Failure = null;
        try
        {
            var result = await fetch();
            if (revision != _revision) return DanmakuResult.Superseded;
            if (result is null || result.Comments.Length == 0)
            {
                Status = result is null ? "未匹配" : "弹幕内容为空";
                return DanmakuResult.Failed;
            }
            Track = result;
            Status = null;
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
