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
        var slow = new TaskCompletionSource<DanmakuTrack?>();
        var automatic = state.Run(() => slow.Task);
        var manual = await state.Run(() => Task.FromResult<DanmakuTrack?>(track));
        slow.SetResult(track with { Source = "auto" });
        check(manual == DanmakuResult.Applied && await automatic == DanmakuResult.Superseded && state.Track == track, "manual danmaku wins even when auto completes later");

        var empty = await state.Run(() => Task.FromResult<DanmakuTrack?>(track with { Comments = [] }));
        check(empty == DanmakuResult.Failed && state.Track == track && state.Status == "弹幕内容为空", "empty result preserves current danmaku");
        var failed = await state.Run(() => Task.FromException<DanmakuTrack?>(new IOException("mock")));
        check(failed == DanmakuResult.Failed && state.Track == track && state.Failure is IOException, "failed selection cannot replace the active track");

        var old = new TaskCompletionSource<DanmakuTrack?>();
        var previous = state.Run(() => old.Task);
        state.Reset();
        var current = new TaskCompletionSource<DanmakuTrack?>();
        var loading = state.Run(() => current.Task);
        old.SetException(new IOException("old episode"));
        check(await previous == DanmakuResult.Superseded && state.Loading && state.Failure is null && state.Track is null, "old failure cannot clear the new episode's loading state");
        current.SetResult(null);
        check(await loading == DanmakuResult.Failed && !state.Loading && state.Status == "未匹配", "no match is distinct from failure or empty comments");
    }
}
