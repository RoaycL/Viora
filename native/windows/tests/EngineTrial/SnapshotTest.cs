using System.Net;
using System.Text.Json;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

internal sealed class SnapshotTest
{
    private enum Reply { Full, Unavailable, Empty }
    private volatile Reply _reply;
    private readonly TaskCompletionSource _restoring = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task Respond(HttpListenerContext context)
    {
        var request = context.Request;
        var path = request.Url!.AbsolutePath;
        object data;
        if (path == "/emby/System/Info/Public")
            data = new { ServerName = "Snapshot", Id = "snap", Version = "4.8.0" };
        else if (path == "/emby/Users/AuthenticateByName")
        {
            using var login = await JsonDocument.ParseAsync(request.InputStream);
            var id = login.RootElement.GetProperty("Pw").GetString() == "replacement" ? "new" : "old";
            data = new { AccessToken = "session-" + id, User = new { Id = id } };
        }
        else if (path.EndsWith("/Views"))
        {
            if (_reply == Reply.Unavailable)
            {
                _restoring.TrySetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            data = new { Items = new[] { new { Id = "lib", Name = "Movies", CollectionType = "movies" } }, TotalRecordCount = 1 };
        }
        else
        {
            var id = request.QueryString["Filters"] switch
            {
                "IsFavorite" => "favorite",
                "IsPlayed" => "finished",
                _ when path.EndsWith("/Items/Resume") => "watching",
                _ => throw new InvalidOperationException(path),
            };
            if (_reply == Reply.Unavailable)
            {
                context.Response.StatusCode = 503;
                return;
            }
            object[] rows = _reply == Reply.Empty ? [] : [new
            {
                Id = id, Name = id, Type = "Movie", OfficialRating = "R",
                UserData = new { Played = id == "finished", PlaybackPositionTicks = id == "watching" ? 450_000_000L : 0L },
            }];
            data = new { Items = rows, TotalRecordCount = rows.Length };
        }
        context.Response.ContentType = "application/json";
        await context.Response.OutputStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(data));
    }

    public async Task Run(Action<bool, string> check, string directory, string address)
    {
        var vault = new MemoryVault();
        EngineTrialSession Open() => new(Path.Combine(directory, "snapshots.sqlite"), "0.2.0", "CI", vault);
        using (var seed = Open())
        {
            await seed.SaveServer(seed.Draft(null) with { Name = "Snapshot", Lines = [("", address)], Username = "viewer", Password = "first" });
            check(await seed.ContinueWatching() is [{ Item.Id: "watching" }, { Item.Id: "finished" }] &&
                (await seed.FavoritesEverywhere()).Titles is [{ Copies: [{ Item.Id: "favorite" }] }],
                "home and favorites read independent lists on the same server");
        }
        _reply = Reply.Unavailable;
        using (var reopened = Open())
        {
            var shownHistory = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var shownFavorites = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var history = reopened.HistoryEverywhere((r, p) => shownHistory.TrySetResult(
                r is [{ Item.Id: "watching", Item.UserData.PositionMs: 45_000 }] && p is [{ Item.Id: "finished" }]));
            var favorites = reopened.FavoritesEverywhere(rows => shownFavorites.TrySetResult(rows is [{ Copies: [{ Item.Id: "favorite" }] }]));
            try
            {
                await Task.WhenAll(_restoring.Task, shownHistory.Task, shownFavorites.Task).WaitAsync(TimeSpan.FromSeconds(5));
                check(!history.IsCompleted && !favorites.IsCompleted && shownHistory.Task.Result && shownFavorites.Task.Result,
                    "before restore completes, history reuses the persisted home row and favorites retains its own list");
            }
            finally { _release.TrySetResult(); }
            var h = await history;
            var f = await favorites;
            check(h.Missed is ["Snapshot"] && h.Resume is [{ Item.Id: "watching" }] && h.Played is [{ Item.Id: "finished" }] &&
                f.Missed is ["Snapshot"] && f.Titles is [{ Copies: [{ Item.Id: "favorite" }] }],
                "a 503 on the only server retains both lists and reports the failure");
            _reply = Reply.Empty;
            var cleared = await reopened.HistoryEverywhere();
            var clearedFavorites = await reopened.FavoritesEverywhere();
            check(cleared is ([], [], []) && clearedFavorites is ([], []), "successful empty lists replace both snapshots");
        }
        using var session = Open();
        async Task ExpectEmpty(string why)
        {
            var leaked = false;
            var home = await session.ContinueWatching(rows => leaked |= rows.Count != 0);
            var favorites = await session.FavoritesEverywhere(rows => leaked |= rows.Count != 0);
            check(!leaked && home.Count == 0 && favorites is ([], []), why);
        }
        await ExpectEmpty("restart after an empty refresh cannot resurrect removed titles");
        _reply = Reply.Full;
        await session.HistoryEverywhere();
        await session.FavoritesEverywhere();
        session.Settings.EnableParental(12, "1234", blockUnrated: true);
        try { await ExpectEmpty("enabling kids mode never flashes restricted history or favorites from the visible server"); }
        finally { session.Settings.DisableParental("1234"); }
        check((await session.HistoryEverywhere()).Resume.Count == 1 && (await session.FavoritesEverywhere()).Titles.Count == 1,
            "unrestricted history and favorites load again before changing accounts");
        var id = session.ServerId!;
        var changed = await session.SaveServer(session.Draft(id) with { Password = "replacement" });
        check(changed.Id == id && changed.UserId == "new", "the same server and user name can resolve to a different user ID");
        _reply = Reply.Empty;
        await ExpectEmpty("a replacement account never sees the previous owner's history or favorites, even in the first callback");
    }
}
