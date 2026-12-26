using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

// 首页: 继续观看 and 最近入库 over every server, and TMDB's rows (lib/features/home/home_page.dart).
internal sealed partial class EngineTrialSession
{
    /// <summary>The stable home shows this many of the titles last watched, before one series becomes one card.</summary>
    private const int ContinueLimit = 40;
    /// <summary>最近入库's length; every server is sure of its share (the engine's balanced list).</summary>
    private const uint LatestLimit = 24;

    /// <summary>
    /// 继续观看: what was begun and what was finished on any server, newest first, one card a series.
    /// <paramref name="partial"/> gets the current server's while the others answer.
    /// </summary>
    public async Task<IReadOnlyList<ServerItem>> ContinueWatching(Action<IReadOnlyList<ServerItem>>? partial = null)
    {
        IReadOnlyList<ServerItem> Sort(ServerFeed feed) => PlayerRules.OncePerTitle(Newest(feed).Take(ContinueLimit));
        return Sort(await Everywhere(ReadHistory, partial is null ? null : f => partial(Sort(f))));
    }

    /// <summary>
    /// 最近入库 from the local indexes, the same title on several servers once. <paramref name="partial"/> gets
    /// what is indexed already; the indexes are then brought up to date.
    /// </summary>
    public async Task<IReadOnlyList<ServerItem>> RecentlyAdded(Action<IReadOnlyList<ServerItem>>? partial = null)
    {
        IReadOnlyList<ServerItem> Read()
        {
            var visible = VisibleServers().Select(r => r.Id).ToHashSet();
            return _store.IndexLatest(LatestLimit).Select(t => t.Copies.FirstOrDefault(c => visible.Contains(c.ServerId))).OfType<ServerItem>().ToList();
        }
        if (!await Ready()) return Read();
        partial?.Invoke(Read());
        await EnsureIndex();
        partial?.Invoke(Read());
        await PrepareOtherServers(all: true);
        return Read();
    }

    /// <summary>Which servers and which TMDB 首页 is drawn from; what it kept is only good for the same.</summary>
    public (string Servers, TmdbConfig Tmdb) HomeScope => (string.Join(",", VisibleServers().Select(r => $"{r.Id}:{r.Aggregate}")), TmdbSettingsForEngine());

    // ---- TMDB ----

    /// <summary>With a key of the user's own or the built-in one.</summary>
    public bool TmdbOn => VioraEngineMethods.TmdbEnabled(TmdbSettingsForEngine());

    private TmdbConfig TmdbSettingsForEngine()
    {
        var tmdb = Settings.Tmdb;
        var kids = Settings.Parental();
        return new TmdbConfig(tmdb.ApiKey, tmdb.BaseUrl, tmdb.UseProxy ? Settings.ProxyBase : "", kids.Enabled ? kids.MaxAge : null,
            (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalMinutes);
    }

    private async Task<T> Tmdb<T>(Func<TmdbClient, Task<T>> read)
    {
        using var tmdb = new TmdbClient(_store, _identity, TmdbSettingsForEngine());
        return await read(tmdb);
    }

    public Task<TmdbCard[]> TmdbTitles(TmdbRow row) => Tmdb(t => t.Row(row));

    public Task<TmdbPerson[]> PopularPeople() => Tmdb(t => t.PopularPeople());

    /// <summary>A person's work on TMDB.</summary>
    public async Task<TmdbCard[]> PersonCredits(long id) => (await Tmdb(t => t.Person(id))).Credits;

    /// <summary>A network's shows on TMDB.</summary>
    public Task<TmdbCard[]> NetworkTitles(long id) => Tmdb(t => t.Network(id));
}
