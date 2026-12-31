using System.Net;
using System.Text.Json;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

internal sealed class SnapshotTest
{
    private enum Reply { Full, Advanced, Unavailable, Empty, Marathon, LoginUnavailable }
    private volatile Reply _reply;
    private volatile Action<string>? _answered;
    private TaskCompletionSource _restoring = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _editing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finishEdit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _logins;

    public async Task Respond(HttpListenerContext context)
    {
        var request = context.Request;
        var path = request.Url!.AbsolutePath;
        object data;
        if (path == "/emby/System/Info/Public")
            data = new { ServerName = "Snapshot", Id = "snap", Version = "4.8.0" };
        else if (path == "/emby/Users/AuthenticateByName")
        {
            Interlocked.Increment(ref _logins);
            using var login = await JsonDocument.ParseAsync(request.InputStream);
            var password = login.RootElement.GetProperty("Pw").GetString();
            if (password == "delayed-edit")
            {
                _editing.TrySetResult();
                await _finishEdit.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            var id = password == "replacement" ? "new" : "old";
            data = new { AccessToken = "session-" + id, User = new { Id = id } };
        }
        else if (path.StartsWith("/emby/Users/old/FavoriteItems/") || path.StartsWith("/emby/Users/old/PlayedItems/")) data = new { };
        else if (path.EndsWith("/Views"))
        {
            if (_reply == Reply.LoginUnavailable)
            {
                context.Response.StatusCode = 503;
                return;
            }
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
            var ticks = _reply == Reply.Advanced ? 750_000_000L : 450_000_000L;
            object[] rows = _reply == Reply.Empty ? [] : [new
            {
                Id = id, Name = id, Type = "Movie", OfficialRating = "R",
                UserData = new { Played = id == "finished", PlaybackPositionTicks = id == "watching" ? ticks : 0L },
            }];
            if (_reply == Reply.Marathon && id == "watching")
                rows = Enumerable.Range(1, 40).Select(i => (object)new
                {
                    Id = $"e{i}", Name = $"Ep {i}", Type = "Episode", SeriesName = "Marathon", SeriesId = "s1",
                    UserData = new { PlaybackPositionTicks = ticks, Played = false },
                }).ToArray();
            data = new { Items = rows, TotalRecordCount = rows.Length };
            _answered?.Invoke(id);
        }
        context.Response.ContentType = "application/json";
        await context.Response.OutputStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(data));
    }

    // The loopback listener processes one request at a time. Pause the first
    // reader in its snapshot callback, leaving the server free for the second
    // reader. Both HTTP replies of the first reader must be decided first.
    private async Task Overlap(EngineTrialSession session, Reply earlier, Reply later, Action<bool, string> check)
    {
        var published = new TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new HashSet<string>();
        _reply = earlier;
        _answered = id =>
        {
            seen.Add(id);
            if (seen.Contains("watching") && seen.Contains("finished")) answered.TrySetResult();
        };
        var home = Task.Run(() => session.ContinueWatching(rows =>
        {
            published.TrySetResult(rows.Single(r => r.Item.Id == "watching").Item.UserData?.PositionMs);
            release.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        }));
        try
        {
            await Task.WhenAll(published.Task, answered.Task).WaitAsync(TimeSpan.FromSeconds(5));
            check(published.Task.Result == (earlier == Reply.Advanced ? 45_000 : 75_000),
                earlier == Reply.Advanced ? "home starts from the previous position while its refresh is pending"
                    : "a later failed history request did not suppress the earlier successful home refresh on disk");
            _reply = later;
            var result = await session.HistoryEverywhere().WaitAsync(TimeSpan.FromSeconds(5));
            check(!home.IsCompleted && (later == Reply.Empty ? result is ([], [], []) : result.Missed is ["Snapshot"]),
                $"the newer history refresh ({later}) completes before the earlier home reader commits");
        }
        finally
        {
            _answered = null;
            release.TrySetResult();
            await home.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    public async Task Run(Action<bool, string> check, string directory, string address)
    {
        var vault = new MemoryVault();
        EngineTrialSession Open() => new(Path.Combine(directory, "snapshots.sqlite"), "0.2.0", "CI", vault);
        using (var seed = Open())
        {
            await seed.SaveServer(seed.Draft(null) with { Name = "Snapshot", Lines = [("", address)], Username = "viewer", Password = "first" });
            seed.SetAggregate(seed.ServerId!, false);
            check(await seed.ContinueWatching() is [{ Item.Id: "watching" }, { Item.Id: "finished" }] &&
                (await seed.FavoritesEverywhere()).Titles is [{ Copies: [{ Item.Id: "favorite" }] }],
                "home and favorites read independent lists on the same server");
            check(await seed.ResumeOf(seed.ServerId!, 16) is [{ Id: "watching" }],
                "the server detail row excludes completed history");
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
            var early = false;
            var resumed = await reopened.ResumeOf(reopened.ServerId!, 16, rows => early = rows is [{ Id: "watching" }]);
            check(early && resumed is [{ Id: "watching", UserData.PositionMs: 45_000 }],
                "server detail after restart retains its own resume snapshot through a 503");
            _reply = Reply.Empty;
            var cleared = await reopened.HistoryEverywhere();
            var clearedFavorites = await reopened.FavoritesEverywhere();
            check(cleared is ([], [], []) && clearedFavorites is ([], []), "successful empty lists replace both snapshots");
        }
        using (var first = Open())
        {
            var stale = false;
            _reply = Reply.Full;
            await first.HistoryEverywhere((r, p) => stale |= r.Count + p.Count > 0);
            check(!stale, "the previous empty history refresh survives a restart");
            await Overlap(first, Reply.Advanced, Reply.Unavailable, check);
        }
        using (var second = Open())
            await Overlap(second, Reply.Full, Reply.Empty, check);
        using var session = Open();
        async Task ExpectEmpty(string why)
        {
            var leaked = false;
            var home = await session.ContinueWatching(rows => leaked |= rows.Count != 0);
            var favorites = await session.FavoritesEverywhere(rows => leaked |= rows.Count != 0);
            check(!leaked && home.Count == 0 && favorites is ([], []), why);
        }
        await ExpectEmpty("a late home response cannot resurrect cleared history, and empty favorites stay empty after restart");
        _reply = Reply.Marathon;
        check(await session.ContinueWatching() is [{ Item.Id: "e1" }, { Item.Id: "finished" }],
            "forty episodes of one series cannot crowd the next title off the home row");
        _reply = Reply.Full;
        await session.HistoryEverywhere();
        var firstFavorite = (await session.FavoritesEverywhere()).Titles.Single().Copies.Single().Item;
        var extra = firstFavorite with { Id = "second", Name = "second", UserData = new UserData(123000, false, false, 500) };
        // Hold a favorite reply on the dispatcher without blocking the loopback listener.
        async Task DelayAdd(Func<Task> during)
        {
            var delayed = new PausedDispatcher();
            var prior = SynchronizationContext.Current;
            Task adding;
            SynchronizationContext.SetSynchronizationContext(delayed);
            try { adding = session.SetFavorite(session.ServerId!, extra, true); }
            finally { SynchronizationContext.SetSynchronizationContext(prior); }
            var confirm = await delayed.Pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try { await during(); }
            finally { confirm(); }
            await adding.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await DelayAdd(async () =>
        {
            _reply = Reply.Unavailable;
            await session.SetPlayed(session.ServerId!, extra, true);
            check((await session.FavoritesEverywhere()).Titles is [{ Copies: [{ Item.Id: "favorite" }] }],
                "a played mark alone cannot add a movie to the favorites snapshot");
        });
        var updated = (await session.FavoritesEverywhere()).Titles;
        check(updated.Count == 2 && updated.SelectMany(row => row.Copies).Single(copy => copy.Item.Id == extra.Id)
                .Item.UserData == new UserData(0, true, true, 500),
            "late favorite success preserves a confirmed played mark in the offline snapshot");
        await session.SetPlayed(session.ServerId!, extra, false);
        var reversed = (await session.FavoritesEverywhere()).Titles.SelectMany(row => row.Copies).Select(copy => copy.Item).ToList();
        check(reversed.Single(row => row.Id == extra.Id).UserData == new UserData(0, false, true, 500) &&
            reversed.Single(row => row.Id == firstFavorite.Id).UserData == firstFavorite.UserData,
            "marking unwatched updates only the existing favorite and keeps its other fields");
        await Task.WhenAll(session.SetFavorite(session.ServerId!, firstFavorite, false), session.SetFavorite(session.ServerId!, extra, false));
        check(await session.FavoritesEverywhere() is ([], ["Snapshot"]),
            "removing the last two favorites in parallel leaves a confirmed empty snapshot on a 503");
        try
        {
            await DelayAdd(async () =>
            {
                session.Settings.EnableParental(12, "1234", blockUnrated: true);
                _reply = Reply.Empty;
                await session.FavoritesEverywhere();
            });
            _reply = Reply.Unavailable;
            check(await session.FavoritesEverywhere() is ([], ["Snapshot"]),
                "a delayed unrestricted favorite cannot populate a new parental snapshot");
        }
        finally { session.Settings.DisableParental("1234"); }
        _reply = Reply.Full;
        await session.FavoritesEverywhere();
        IReadOnlyList<AggregatedTitle>? shown = null;
        var refreshed = await session.FavoritesEverywhere(rows => shown = rows);
        check(shown is [{ Copies: [{ Item.Id: "favorite" }] }] && ReferenceEquals(shown, refreshed.Titles),
            "an unchanged refresh reuses the grouped favorites already on screen");

        // Simulate a busy UI dispatcher. Account and parental changes can be
        // committed while the first snapshot is waiting to reach the page.
        async Task ChangeWhileQueued(Func<Task> change, string why)
        {
            var dispatcher = new PausedDispatcher();
            var previous = SynchronizationContext.Current;
            var leaked = false;
            Task<(IReadOnlyList<AggregatedTitle> Titles, IReadOnlyList<string> Missed)> visit;
            SynchronizationContext.SetSynchronizationContext(dispatcher);
            try { visit = session.FavoritesEverywhere(rows => leaked |= rows.Count != 0); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            var deliver = await dispatcher.Pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try { await change(); }
            finally { deliver(); }
            check((await visit.WaitAsync(TimeSpan.FromSeconds(5))).Titles.Count == 0 && !leaked, why);
        }
        await ChangeWhileQueued(() =>
        {
            session.Settings.EnableParental(12, "1234", blockUnrated: true);
            return Task.CompletedTask;
        }, "a queued unrestricted snapshot cannot appear after kids mode is enabled");
        try { await ExpectEmpty("enabling kids mode never flashes restricted history or favorites from the visible server"); }
        finally { session.Settings.DisableParental("1234"); }
        check((await session.HistoryEverywhere()).Resume.Count == 1 && (await session.FavoritesEverywhere()).Titles.Count == 1,
            "unrestricted history and favorites load again before changing accounts");
        var id = session.ServerId!;
        await ChangeWhileQueued(async () =>
        {
            var changed = await session.SaveServer(session.Draft(id) with { Password = "replacement" });
            check(changed.Id == id && changed.UserId == "new", "the same server and user name can resolve to a different user ID");
        }, "a queued snapshot cannot cross a user ID change");
        _reply = Reply.Empty;
        await ExpectEmpty("a replacement account never sees the previous owner's history or favorites, even in the first callback");

        var staleDraft = session.Draft(id) with { Password = "delayed-edit" };
        session.SignOut();
        var logins = Volatile.Read(ref _logins);
        _reply = Reply.LoginUnavailable;
        check(await session.Avatar(id, 160) is null && Volatile.Read(ref _logins) == logins &&
            vault.Get("session." + id) is not null, "side restore on 503 preserves the session without repeating password sign-in");
        _restoring = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _reply = Reply.Unavailable;
        var pending = session.Resume();
        try
        {
            await _restoring.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.SignOut();
        }
        finally { _release.TrySetResult(); }
        check(await pending is null && session.ServerId is null, "signing out before a cold restore completes keeps the app signed out");
        _reply = Reply.Full;
        check(await session.Resume() is { Length: 1 }, "a transient restore failure recovers on the same saved login");
        var saving = session.SaveServer(staleDraft);
        try
        {
            await _editing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.RemoveServer(id);
        }
        finally { _finishEdit.TrySetResult(); }
        try { await saving; check(false, "late edit restored a deleted server"); }
        catch (FormException) { }
        try { await session.SaveServer(staleDraft); check(false, "obsolete draft created a new server"); }
        catch (FormException) { }
        check(session.Servers().Length == 0 && session.ServerId is null && !vault.Keys().Any(key => key.EndsWith(id)) &&
            AppLog.Text("").Contains("operation=serverEdit stage=commit outcome=discarded reason=removed"),
            "removal wins over both a delayed login and a stale draft without restoring the old account");
    }
}
