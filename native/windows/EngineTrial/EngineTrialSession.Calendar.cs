using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

// Only the parent identifies a series. An episode's TMDB ID must never
// connect it to a show in another library.
internal sealed record TrackedSeries(string Server, string Label, string Owner, string Id, string Name,
    MediaItem? Parent, MediaItem[] Episodes, bool Listed)
{
    public long Tmdb => long.TryParse(Parent?.TmdbId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : 0;
    public string Key => Tmdb > 0 ? $"tmdb/{Tmdb}" : Parent?.ImdbId is { Length: > 0 } imdb ? "imdb/" + imdb
        : Parent?.TvdbId is { Length: > 0 } tvdb ? "tvdb/" + tvdb : $"local/{Server}/{Id}";
}

internal sealed record CalendarCopy(TrackedSeries Show, MediaItem Item, DateOnly? Added);
internal enum CalendarFilter { Added, Air, Pending, Unknown }
internal sealed record CalendarEpisode(TrackedSeries Show, int Season, int Number, string Name, DateOnly? Air,
    CalendarCopy[] Copies, bool Listed, bool Disputed)
{
    public string Code => $"S{Season:00}E{Number:00}";
    public string Title => $"{Show.Name} · {Code}";
    public bool Pending => Copies.Any(c => c.Item.UserData?.Played != true);
    public string State(DateOnly today)
    {
        if (Disputed) return "分集信息冲突";
        if (Copies.Length > 0)
            return !Pending ? "已看" : Copies.Any(c => c.Item.UserData?.Played == true) ? "进度不同" : "待看";
        return Air is null ? "播出日期待定" : Air > today ? "待播" : Listed ? "已播未入库" : "入库待确认";
    }

    public static DateOnly Monday(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    public static CalendarEpisode[] Select(CalendarEpisode[] rows, CalendarFilter view, DateOnly monday)
    {
        bool InWeek(DateOnly? day) => day.HasValue && day.Value.DayNumber - monday.DayNumber is >= 0 and < 7;
        return view switch
        {
            CalendarFilter.Air => rows.Where(e => InWeek(e.Air)).ToArray(),
            CalendarFilter.Pending => rows.Where(e => e.Pending).ToArray(),
            CalendarFilter.Unknown => rows.Where(e => e.Air is null || e.Copies.Any(c => c.Added is null)).ToArray(),
            _ => rows.Where(e => e.Copies.Any(c => InWeek(c.Added)))
                .OrderBy(e => e.Copies.Where(c => InWeek(c.Added)).Min(c => c.Added)).ToArray(),
        };
    }

    private static DateOnly? Day(long? ms, TimeZoneInfo zone)
    {
        if (ms is not long value || value < DateTimeOffset.MinValue.ToUnixTimeMilliseconds() ||
            value > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return null;
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(value), zone).DateTime);
    }

    public static CalendarEpisode[] Build(IEnumerable<TrackedSeries> shows, Func<long, TmdbEpisode[]> schedule, TimeZoneInfo zone)
    {
        var entries = new List<CalendarEpisode>();
        foreach (var group in shows.GroupBy(s => s.Key))
        {
            var show = group.First();
            var listed = group.All(s => s.Listed);
            var conflictingParents = group.Any(s => !ReferenceEquals(s, show) && s.Parent is not null && show.Parent is not null &&
                !VioraEngineMethods.SamePlaybackItem(s.Parent, show.Parent, false));
            var owned = group.SelectMany(s => s.Episodes
                .Where(i => i.Kind == ItemKind.Episode && i.SeriesId == s.Id && i.SeasonNumber is >= 0 && i.EpisodeNumber is > 0)
                .Select(i => new CalendarCopy(s, i, Day(i.AddedMs, zone))))
                .DistinctBy(c => (c.Show.Server, c.Item.Id))
                .ToLookup(c => (Season: c.Item.SeasonNumber!.Value, Number: c.Item.EpisodeNumber!.Value));
            var dates = (show.Tmdb > 0 ? schedule(show.Tmdb) : []).Where(e => e.Season >= 0 && e.Number > 0)
                .ToLookup(e => (e.Season, e.Number));
            foreach (var key in owned.Select(g => g.Key).Union(dates.Select(g => g.Key)))
            {
                var copies = owned[key].OrderBy(c => c.Item.UserData?.Played == true).ToArray();
                var episodes = dates[key];
                // PremiereMs encodes a calendar day at UTC midnight. Only the
                // actual library event above is an instant in the viewer's zone.
                var days = episodes.Any() ? episodes.Select(e => DateOnly.TryParseExact(e.AirDate, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateOnly?)null)
                    : copies.Select(c => Day(c.Item.PremiereMs, TimeZoneInfo.Utc)).Where(d => d.HasValue);
                var distinct = days.Distinct().Take(2).ToArray();
                bool Conflict(Func<MediaItem, string?> id) => copies.Select(c => id(c.Item)?.Trim())
                    .Where(s => !string.IsNullOrEmpty(s)).Distinct().Skip(1).Any();
                var disputed = conflictingParents || Conflict(i => i.TmdbId) || Conflict(i => i.ImdbId) || Conflict(i => i.TvdbId);
                entries.Add(new(show, key.Season, key.Number, episodes.FirstOrDefault()?.Name ?? copies[0].Item.Name,
                    distinct.Length == 1 ? distinct[0] : null, copies, listed, disputed));
            }
        }
        return entries.OrderBy(e => e.Air ?? DateOnly.MaxValue).ThenBy(e => e.Show.Name)
            .ThenBy(e => e.Season).ThenBy(e => e.Number).ToArray();
    }

    public static CalendarCopy[] MarkPlan(IEnumerable<CalendarEpisode> shown, DateOnly? addedWeek = null) =>
        shown.Where(e => !e.Disputed).SelectMany(e => e.Copies).Where(c => c.Item.UserData?.Played != true)
            .Where(c => addedWeek is null || c.Added?.DayNumber - addedWeek.Value.DayNumber is >= 0 and < 7)
            .DistinctBy(c => (c.Show.Server, c.Item.Id)).ToArray();
}

internal sealed record CalendarResult(CalendarEpisode[] Rows, int Series, int Missed);

internal sealed partial class EngineTrialSession
{
    private static string? ParentId(MediaItem i) => i.Kind switch
    {
        ItemKind.Series => i.Id, ItemKind.Episode => i.SeriesId, _ => null,
    };

    private static bool CalendarParentMatches(TrackedSeries show, MediaItem parent, ParentalConfig config) =>
        parent.Kind == ItemKind.Series && parent.Id == show.Id &&
        (!config.Enabled || VioraEngineMethods.ParentalAllowsItem(config, parent, null)) &&
        (show.Parent is { } previous ? VioraEngineMethods.SameTitle(previous, parent) : show.Name == parent.Name);

    // Local first. The collection pages own the favorites/history snapshots.
    // An explicit refresh replaces complete episode lists, preserving failed peers.
    public Task<CalendarResult> TrackingCalendar(bool refresh, CancellationToken token = default) => Task.Run(async () =>
    {
        var began = Environment.TickCount64;
        var audience = _feedAudience;
        var parental = Settings.ParentalScope;
        var login = _loginScope;
        void Current()
        {
            token.ThrowIfCancellationRequested();
            if (parental != Settings.ParentalScope || login != _loginScope || audience != _feedAudience)
                throw new FormException("账号或家长模式已变化，请重新打开追更日历");
        }
        int missed = 0;
        if (refresh)
        {
            async Task Update(FeedKind kind, Func<ServerAccount, Task<MediaItem[]>> read)
            {
                var feed = await Everywhere(kind, read, rows => rows.Length, missedIds: true);
                Interlocked.Add(ref missed, feed.Missed.Count);
            }
            await Task.WhenAll(Update(FeedKind.History, ReadHistory), Update(FeedKind.Favorites, a => a.Favorites()));
        }
        Current();
        var indexes = BoundVisibleIndexes();
        var all = new List<TrackedSeries>();
        var config = Settings.Parental();
        using var tmdb = config.Enabled ? null : Tmdb();
        var records = VisibleServers();
        var sources = new Dictionary<string, (string Owner, string Scope, List<MediaItem> Items)>();
        foreach (var record in records)
        {
            Current();
            if (FeedIdentity(record) is not { } identity) continue;
            MediaItem[] Read(FeedKind kind) => ReadFeed(FeedPath(record.Id, kind), identity.Owner)?.Items ?? [];
            var items = Read(FeedKind.Favorites).Concat(Read(FeedKind.History))
                .Where(i => !string.IsNullOrWhiteSpace(ParentId(i))).ToList();
            if (indexes.ContainsKey(record.Id))
            {
                var parents = items.Where(i => i.Kind == ItemKind.Series).Select(i => i.Id).ToHashSet();
                foreach (var key in items.Select(i => ParentId(i)!).Distinct().ToArray())
                    if (!parents.Contains(key) && _store.IndexItem(record.Id, key) is { Kind: ItemKind.Series } series)
                        items.Add(series);
            }
            sources.Add(record.Id, (identity.Owner, identity.Scope, items));
        }
        // Favoriting a series on A is enough to include its known copies on B.
        // Require an exact parent ID and a visible, account-bound aggregate index.
        var eligible = records.Where(r => r.Aggregate && indexes.ContainsKey(r.Id)).Select(r => r.Id).ToHashSet();
        var parentsById = sources.Values.SelectMany(s => s.Items)
            .Where(i => i.Kind == ItemKind.Series && !string.IsNullOrWhiteSpace(i.TmdbId))
            .DistinctBy(i => i.TmdbId).ToArray();
        foreach (var parent in parentsById)
        {
            Current();
            foreach (var copy in _store.IndexByTmdb(ItemKind.Series, parent.TmdbId!, parent.ImdbId))
                if (eligible.Contains(copy.ServerId) && sources.TryGetValue(copy.ServerId, out var source) &&
                    copy.Item.TmdbId == parent.TmdbId && VioraEngineMethods.SamePlaybackItem(copy.Item, parent, false))
                    source.Items.Add(copy.Item);
        }
        foreach (var record in records)
        {
            Current();
            var id = record.Id;
            if (!sources.TryGetValue(id, out var identity) || identity.Owner != FeedOwner(id)) continue;
            var seeds = identity.Items.GroupBy(i => ParentId(i)!).ToArray();
            if (seeds.Length == 0) continue;
            var saved = (ReadFeed(FeedPath(id, FeedKind.Calendar), identity.Owner)?.Items ?? []).ToLookup(ParentId);
            var downloads = _store.DownloadedForSeries(id, identity.Scope, seeds.Select(g => g.Key).ToArray())
                .ToLookup(e => e.SeriesId);
            var shows = seeds.Select(seed =>
            {
                var key = seed.Key;
                var parent = seed.FirstOrDefault(i => i.Kind == ItemKind.Series)
                    ?? saved[key].FirstOrDefault(i => i.Kind == ItemKind.Series);
                var episodes = seed.Where(i => i.Kind == ItemKind.Episode)
                    .Concat(saved[key].Where(i => i.Kind == ItemKind.Episode))
                    .Concat(downloads[key])
                    .GroupBy(i => i.Id).Select(g => g.MaxBy(i => i.UserData?.LastPlayedMs ?? 0)!).ToArray();
                return new TrackedSeries(id, NameOf(record), identity.Owner, key, parent?.Name ?? seed.First().SeriesName ?? "未知剧集",
                    parent, episodes, !Offline(id) && saved[key].Any(i => i.Kind == ItemKind.Series));
            }).ToArray();
            if (refresh && !Offline(id))
            {
                var request = BeginFeed(id, FeedKind.Calendar, Interlocked.Increment(ref _feedTurn));
                await Parallel.ForEachAsync(Enumerable.Range(0, shows.Length),
                    new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token }, async (i, stop) =>
                {
                    var s = shows[i];
                    try
                    {
                        var account = AccountOf(id) ?? throw new FormException("服务器未登录");
                        var parent = await account.Item(s.Id).WaitAsync(SideTimeout, stop);
                        if (!CalendarParentMatches(s, parent, config)) throw new FormException("剧集信息已变化");
                        var items = await account.Episodes(s.Id, null).WaitAsync(SideTimeout, stop);
                        if (!ReferenceEquals(account, AccountOf(id))) throw new FormException("剧集账号已变化");
                        if (items.Any(item => item.Kind != ItemKind.Episode || (!string.IsNullOrEmpty(item.SeriesId) && item.SeriesId != s.Id)))
                            throw new FormException("分集与剧集不匹配");
                        shows[i] = s with { Parent = parent, Name = parent.Name, Listed = true, Episodes = items
                            .Select(item => item with { SeriesId = s.Id, Overview = null, Genres = [] }).ToArray() };
                    }
                    catch (Exception e) when (e is EngineException or TimeoutException or FormException or InvalidOperationException)
                    {
                        Interlocked.Increment(ref missed);
                        shows[i] = s with { Listed = false };
                        AppLog.Write($"operation=calendar stage=episodes outcome=failed errorCode={e.GetType().Name}");
                    }
                });
                Current();
                if (identity.Owner != FeedOwner(id)) continue;
                var confirmed = shows.SelectMany(s => s.Listed && s.Parent is not null
                    ? s.Episodes.Prepend(s.Parent) : saved[s.Id]).ToArray();
                if (confirmed.Length <= 10000) await CommitFeed(request, () => new(identity.Owner, confirmed));
                else
                {
                    missed++;
                    AppLog.Write($"operation=calendar stage=save outcome=tooLarge rows={confirmed.Length}");
                }
            }
            if (identity.Owner == FeedOwner(id)) all.AddRange(shows);
        }
        if (refresh && tmdb is not null)
        {
            var seasons = all.Where(s => s.Tmdb > 0 && s.Listed)
                .Select(s => (s.Tmdb, Season: s.Episodes.Max(e => e.SeasonNumber))).Distinct();
            await Parallel.ForEachAsync(seasons, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token },
                async (key, stop) =>
                {
                    Current();
                    if (key.Season is not > 0) return;
                    try { await tmdb.RefreshCalendarSeason(key.Tmdb, key.Season.Value).WaitAsync(SideTimeout, stop); }
                    catch (Exception e) when (e is EngineException or TimeoutException)
                    {
                        Interlocked.Increment(ref missed);
                        AppLog.Write($"operation=calendar stage=schedule outcome=failed errorCode={e.GetType().Name}");
                    }
                });
        }
        Current();
        var rows = CalendarEpisode.Build(all, tv => tmdb?.KnownEpisodes(tv) ?? [], TimeZoneInfo.Local);
        Current();
        var seriesCount = all.Select(s => s.Key).Distinct().Count();
        AppLog.Write($"operation=calendar refresh={refresh} series={seriesCount} episodes={rows.Length} missed={missed} elapsedMs={Environment.TickCount64 - began}");
        return new CalendarResult(rows, seriesCount, missed);
    }, token);

    // The caller confirms exactly this list. Never rediscover copies after confirmation.
    public Task<int> MarkCalendar(CalendarCopy[] confirmed, CancellationToken stop) => Task.Run(async () =>
    {
        var done = new List<(CalendarCopy Copy, long At)>();
        var parents = new Dictionary<(ServerAccount Account, string Series), MediaItem>();
        foreach (var c in confirmed)
        {
            if (stop.IsCancellationRequested) break;
            var server = c.Show.Server;
            try
            {
                if (FeedIdentity(Record(server)) is not { } identity || identity.Owner != c.Show.Owner ||
                    await CardAccount(server) is not { } account || FeedOwner(server) != c.Show.Owner) continue;
                var config = Settings.Parental();
                var key = (account, c.Show.Id);
                if (!parents.TryGetValue(key, out var parent))
                    parents[key] = parent = await account.Item(c.Show.Id).WaitAsync(SideTimeout, stop);
                if (!CalendarParentMatches(c.Show, parent, config)) continue;
                var current = await account.Item(c.Item.Id).WaitAsync(SideTimeout, stop);
                if (!ReferenceEquals(account, AccountOf(server)) || FeedOwner(server) != c.Show.Owner ||
                    config.Enabled && !VioraEngineMethods.ParentalAllowsItem(config, current, parent.OfficialRating) ||
                    current.Id != c.Item.Id || current.SeriesId != c.Show.Id || current.SeasonNumber != c.Item.SeasonNumber ||
                    current.EpisodeNumber != c.Item.EpisodeNumber || !VioraEngineMethods.SamePlaybackItem(current, c.Item, true)) continue;
                stop.ThrowIfCancellationRequested();
                var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (current.UserData?.Played != true) await account.SetPlayed(current.Id, true);
                if (FeedOwner(server) != c.Show.Owner) continue;
                _store.ConfirmEpisodePlayed(server, identity.Scope, current, at);
                done.Add((c, at));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) when (e is EngineException or TimeoutException or FormException or InvalidOperationException)
            {
                AppLog.Write($"operation=calendar stage=mark outcome=failed errorCode={e.GetType().Name}");
            }
        }
        // One read/modify/write per snapshot, including partial success on cancellation.
        foreach (var group in done.GroupBy(c => (c.Copy.Show.Server, c.Copy.Show.Owner)))
        {
            var (server, owner) = group.Key;
            var keys = group.ToLookup(c => (c.Copy.Show.Id, c.Copy.Item.Id, c.Copy.Item.SeasonNumber, c.Copy.Item.EpisodeNumber));
            foreach (var kind in new[] { FeedKind.Calendar, FeedKind.History, FeedKind.Favorites })
            {
                var request = BeginFeed(server, kind, Interlocked.Increment(ref _feedTurn));
                await CommitFeed(request, () =>
                {
                    if (FeedOwner(server) != owner || ReadFeed(request.File.Path, owner) is not { } before) return null;
                    bool changed = false;
                    for (var i = 0; i < before.Items.Length; i++)
                    {
                        var item = before.Items[i];
                        if (item.Kind != ItemKind.Episode || item.SeriesId is null) continue;
                        var at = keys[(item.SeriesId, item.Id, item.SeasonNumber, item.EpisodeNumber)]
                            .LastOrDefault(c => VioraEngineMethods.MatchesDownloadItem(item, c.Copy.Item)).At;
                        if (at == 0 || item.UserData?.LastPlayedMs > at) continue;
                        var data = item.UserData ?? new UserData(0, false, false);
                        before.Items[i] = item with { UserData = data with { Played = true, PositionMs = 0, LastPlayedMs = at } };
                        changed = true;
                    }
                    return changed ? before : null;
                });
            }
        }
        AppLog.Write($"operation=calendar stage=mark requested={confirmed.Length} done={done.Count} cancelled={stop.IsCancellationRequested}");
        return done.Count;
    }, stop);
}
