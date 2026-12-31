using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

internal static class CalendarTest
{
    public static void Run(Action<bool, string> check, MediaItem sample)
    {
        var monday = new DateOnly(2026, 1, 5);
        var sunday = monday.AddDays(-1);
        var utc = new DateTimeOffset(2026, 1, 5, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var west = TimeZoneInfo.CreateCustomTimeZone("west", TimeSpan.FromHours(-8), "west", "west");
        var item = sample with { PremiereMs = utc, AddedMs = utc + 1800000, TmdbId = "82" };
        var parent = item with { Id = item.SeriesId!, Kind = ItemKind.Series, Name = "同名", TmdbId = "44" };
        var a = new TrackedSeries("A", "Library A", "one", parent.Id, parent.Name, parent, [item, item], true);
        var other = item with { Id = "other", AddedMs = utc + 43200000, UserData = new UserData(0, true, false) };
        var b = a with { Server = "B", Label = "Library B", Episodes = [other] };
        var both = CalendarEpisode.Build([a, b], _ => [], west);
        var row = both.Single();
        check(row.Air == monday && row.Copies.Length == 2 && row.Copies[0].Added == sunday &&
            row.Copies[1].Added == monday && row.State(monday) == "进度不同",
            "calendar keeps the civil air day while two servers straddle local midnight and a week boundary");
        check(CalendarEpisode.Monday(sunday) == monday.AddDays(-7) &&
            CalendarEpisode.Select(both, CalendarFilter.Added, monday.AddDays(-7)).Length == 1 &&
            CalendarEpisode.Select(both, CalendarFilter.Air, monday.AddDays(-7)).Length == 0 &&
            CalendarEpisode.MarkPlan(both, monday).Length == 0 && CalendarEpisode.MarkPlan(both).Single().Show.Server == "A",
            "this week's batch never marks a copy added last week or a watched copy");
        TmdbEpisode Date(int number, string? day) => new(1, number, "Episode", "", null, day, null);
        TmdbEpisode[] Changes(long tv) => tv == 44 ? [Date(1, "2026-01-19"), Date(2, null),
            Date(3, "2026-01-02"), Date(4, "2026-01-18")] : [];
        var revised = CalendarEpisode.Build([a], Changes, west);
        check(CalendarEpisode.Select(revised, CalendarFilter.Air, monday).Length == 0 &&
            revised.Single(e => e.Number == 1).Air == monday.AddDays(14) &&
            revised.Single(e => e.Number == 2).State(monday) == "播出日期待定" &&
            revised.Single(e => e.Number == 3).State(monday) == "已播未入库" &&
            revised.Single(e => e.Number == 4).State(monday) == "待播",
            "a delayed airing moves to its new week, undated and missing episodes remain distinct");
        var partial = CalendarEpisode.Build([a, b with { Listed = false }], Changes, west);
        check(partial.Single(e => e.Number == 3).State(monday) == "入库待确认",
            "an unreachable second library prevents a false missing-episode claim");
        var identities = CalendarEpisode.Build([a, b with { Parent = parent with { TmdbId = "55" } }], _ => [], west);
        var conflict = CalendarEpisode.Build([a, b with { Episodes = [other with { TmdbId = "83" }] }], _ => [], west);
        check(identities.Length == 2 && conflict.Single().Disputed && CalendarEpisode.MarkPlan(conflict).Length == 0,
            "title and episode names do not join remakes or authorize writes to conflicting copies");
        var orphan = a with { Parent = parent with { TmdbId = null, Year = null, ImdbId = null, TvdbId = null } };
        check(CalendarEpisode.MarkPlan(CalendarEpisode.Build([orphan], _ => [], west)).Length == 1,
            "a single locally identified show remains usable without provider IDs or year");
        var unknown = CalendarEpisode.Build([a with { Episodes = [item with { AddedMs = long.MinValue }] }],
            _ => [Date(1, null)], west);
        check(unknown.Single().Air is null && unknown.Single().Copies.Single().Added is null &&
            CalendarEpisode.Select(unknown, CalendarFilter.Unknown, monday).Length == 1,
            "a withdrawn premiere and corrupt acquisition timestamp never fall back to the old day or year");
    }
}
