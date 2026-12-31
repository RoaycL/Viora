using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

internal static class DanmakuTest
{
    public static async Task Run(Action<bool, string> check)
    {
        check(!DanmakuLayout.CanFollow(1920, 100, 700, 800, 9000) &&
            !DanmakuLayout.CanFollow(1920, 700, 100, 800, 9000) &&
            DanmakuLayout.CanFollow(1920, 100, 100, 800, 9000) &&
            DanmakuLayout.CanFollow(1920, 100, 700, 2700, 9000),
            "scroll lanes protect the gap at both entry and exit without starving short comments");
        var state = new DanmakuLoad();
        DanmakuTrack track = new([new(0, "test", DanmakuMode.Scroll, 0xffffff)], "manual", "server", 12);
        var slow = new TaskCompletionSource<DanmakuReport?>();
        var automatic = state.Run(() => slow.Task);
        var manual = await state.Run(() => Task.FromResult<DanmakuReport?>(new(track, [])));
        slow.SetResult(new(track with { Source = "auto" }, [new("stale", DanmakuOutcome.Failed, 0, 0, "Timeout", true)]));
        check(manual == DanmakuResult.Applied && await automatic == DanmakuResult.Superseded && state.Track == track && state.RetryKeys.Length == 0, "manual danmaku wins even when auto completes later");

        var empty = await state.Run(() => Task.FromResult<DanmakuReport?>(new(track with { Comments = [] }, [])));
        check(empty == DanmakuResult.Failed && state.Track == track && state.Status == "弹幕内容为空", "empty result preserves current danmaku");
        await state.Run(() => Task.FromResult<DanmakuReport?>(new(track with { Comments = [], RawCount = 2, FilteredCount = 2 },
            [new("filtered", DanmakuOutcome.Filtered, 2, 2, null, false)])));
        check(state.Status == "已过滤全部 2 条弹幕" && state.RetryKeys.Length == 0 && state.Track == track,
            "blocked comments keep the current track without offering network retries");
        await state.Run(() => Task.FromResult<DanmakuReport?>(new(track with { Comments = [] },
            [new("empty", DanmakuOutcome.Empty, 0, 0, null, false), new("b", DanmakuOutcome.Failed, 0, 0, "ServerError", true)])));
        check(state.Status == "弹幕内容为空 · 有 1 个弹幕源失败" && state.RetryKeys.SequenceEqual(["b"]) && state.Track == track,
            "partial failure offers only the failed source without replacing a manual track");
        await state.Run(() => Task.FromResult<DanmakuReport?>(new(null, [new("b", DanmakuOutcome.Failed, 0, 0, "AuthRejected", false)])));
        check(state.Status == "弹幕源验证失败，请检查设置" && state.RetryKeys.Length == 0,
            "non-retryable source failures explain which setting to check");
        var failed = await state.Run(() => Task.FromException<DanmakuReport?>(new IOException("mock")));
        check(failed == DanmakuResult.Failed && state.Track == track && state.Failure is IOException, "failed selection cannot replace the active track");

        var old = new TaskCompletionSource<DanmakuReport?>();
        var previous = state.Run(() => old.Task);
        state.Reset();
        var current = new TaskCompletionSource<DanmakuReport?>();
        var loading = state.Run(() => current.Task);
        old.SetException(new IOException("old episode"));
        check(await previous == DanmakuResult.Superseded && state.Loading && state.Failure is null && state.Track is null, "old failure cannot clear the new episode's loading state");
        current.SetResult(null);
        check(await loading == DanmakuResult.Failed && !state.Loading && state.Status == "未匹配", "no match is distinct from failure or empty comments");
    }
}
