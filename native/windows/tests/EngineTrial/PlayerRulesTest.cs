using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;

/// <summary>The player's rules and saved settings, without a window or a server.</summary>
internal static class PlayerRulesTest
{
    private static MediaItem Item(string id, ItemKind kind, string name = "", int? season = null, int? episode = null, int? year = null) => new(
        id, name, null, kind, year, [], null, null, null, null, null, null, null, null, null, null, null,
        kind == ItemKind.Episode ? "series" : null, kind == ItemKind.Episode ? "剧" : null, null, season, episode, null);

    public static void Run(Action<bool, string> check)
    {
        foreach (var count in new[] { 12, 150, 1000 })
        foreach (var anchor in new[] { 0, count / 2, count - 1 })
        {
            var (begin, end) = PlayerRules.VisibleCards(Math.Min(anchor * 424, count * 424 - 2240), 2240, 424, count);
            check(begin >= 0 && begin <= anchor && anchor < end && end <= count && end - begin <= 11,
                $"realize the selected episode and bounded overscan at {anchor}/{count}");
        }
        var same = Item("a", ItemKind.Movie, "同名", year: 2020) with { TmdbId = "1024", AddedMs = 50, CommunityRating = 0 };
        var copies = new[] {
            new ServerItem("a", same with { UserData = new UserData(0, true, true, null) }),
            new ServerItem("b", same with { Id = "b", UserData = new UserData(2500, false, true, null) }),
        };
        check(EngineTrialSession.FilterFavorites(copies, null, false) is [{ Copies.Length: 2 } both] &&
            EngineTrialSession.ProgressDiffers(both) &&
            EngineTrialSession.FilterFavorites(copies, "b", true) is [{ Copies: [{ ServerId: "b" }] }] &&
            EngineTrialSession.FilterFavorites(copies, "a", true).Length == 0,
            "a played favorite cannot mask its unfinished copy in another library");
        MediaItem[] tied = [same with { Id = "b" }, same, same with { Id = "0", CommunityRating = null }];
        foreach (var sort in Enum.GetValues<LibrarySort>())
        {
            var sorted = EngineTrialSession.WallOrder(tied, sort);
            check(sorted.SequenceEqual(EngineTrialSession.WallOrder(tied.Reverse().ToArray(), sort)) &&
                (sort != LibrarySort.Rating || sorted is [{ Id: "a" }, { Id: "b" }, { Id: "0" }]),
                $"stable library order when names and dates coincide and ratings are absent ({sort})");
        }
        check(PlayerRules.CommentHeight(0, 100, 1, 0) == 1 && PlayerRules.CommentHeight(.25, 100, 1, 0) == .75,
            "comments regain the full picture when the controls and subtitles are hidden");
        check(PlayerRules.CommentHeight(.1, 85, 1.5, 2) is > .67 and < .68 &&
            PlayerRules.CommentHeight(0, 0, 2, 2) == 0, "raised bilingual captions keep bottom comments out of both lines");
        check(PlayerRules.Title(Item("m", ItemKind.Movie, "片", year: 2020)) == "片 (2020)", "movie title carries its year");
        check(PlayerRules.Title(Item("e", ItemKind.Episode, "开端", 2, 3)) == "剧 第 2 季 第 3 集 - 开端", "episode title");
        check(PlayerRules.Title(Item("e", ItemKind.Episode, "第 3 集", 1, 3)) == "剧 第 3 集", "season 1 and a plain name are left out");
        check(PlayerRules.Switching(Item("e", ItemKind.Episode, "开端", 1, 3), Item("c", ItemKind.Episode, "", 1, 2)) == "即将播放 第 3 集 · 开端",
            "switching names the episode");
        check(PlayerRules.Switching(Item("e", ItemKind.Episode, "第3集", 1, 3), Item("c", ItemKind.Episode, "", 1, 2)) == "即将播放 第 3 集",
            "switching does not repeat a plain name");
        check(PlayerRules.Switching(Item("e", ItemKind.Episode, "重逢", 2, 1), Item("c", ItemKind.Episode, "", 1, 12)) == "即将播放 第 2 季 第 1 集 · 重逢",
            "switching names a new season");
        check(PlayerRules.EpisodeLabel(Item("e", ItemKind.Episode, "第3集", 1, 3)) == "第 3 集", "episode label does not repeat itself");

        MediaItem[] all = [Item("s0", ItemKind.Episode, season: 0, episode: 1), Item("b1", ItemKind.Episode, season: 2, episode: 1),
            Item("a2", ItemKind.Episode, season: 1, episode: 2), Item("a1", ItemKind.Episode, season: 1, episode: 1)];
        check(PlayerRules.EpisodeShort(all[2] with { Name = "开端" }, all[3]) == "第 2 集" &&
            PlayerRules.EpisodeShort(all[1], null) == "第 1 集", "retry names just the episode");
        check(PlayerRules.EpisodeShort(all[1], all[2]) == "第 2 季 第 1 集" &&
            PlayerRules.EpisodeShort(all[0], all[2]) == "特别篇 第 1 集", "retry names a new season");
        check(PlayerRules.EpisodeShort(all[1] with { EpisodeNumber = null }, all[2]) == "下一集", "retry without an episode number");
        check(PlayerRules.Neighbour(all, "a2", 1)?.Id == "b1" && PlayerRules.Neighbour(all, "a2", -1)?.Id == "a1", "next and previous cross seasons in order");
        check(PlayerRules.Neighbour(all, "b1", 1) is null && PlayerRules.Neighbour(all, "s0", 1) is null, "the last episode does not lead to the specials");
        check(PlayerRules.Seasons(all).SequenceEqual([1, 2, 0]), "specials come last");

        var current = new QueueEpisode("a", "owner", all[2] with { TmdbId = "101" });
        var seasonTwo = new QueueEpisode("b", "peer", all[1]);
        var unknown = current with { Item = current.Item with { SeasonNumber = null } };
        var extra = new QueueEpisode("b", "peer", all[2] with { Id = "extra", EpisodeNumber = null });
        check(new EpisodeQueue(current, [current, seasonTwo], null).Next == seasonTwo &&
            new EpisodeQueue(unknown, [unknown, seasonTwo], null).Next is null &&
            new EpisodeQueue(current, [current, extra, seasonTwo], null).Next is null,
            "cross-season autoplay needs an established season and no hidden unnumbered entries");
        var conflict = new QueueEpisode("b", "peer", current.Item with { TmdbId = "201" });
        var third = new QueueEpisode("b", "peer", all[2] with { Id = "a3", EpisodeNumber = 3 });
        check(new EpisodeQueue(current, [current, conflict, third], "b").Next is null,
            "conflicting current provider IDs stop autoplay even with one undisputed next episode");

        var sparse = current with { Item = current.Item with { TmdbId = null } };
        var bridge = sparse with { ServerId = "c", Owner = "third" };
        var changed = current with { Item = current.Item with { TmdbId = "201" } };
        foreach (var input in new[] { new[] { current, bridge, conflict, third }, new[] { third, conflict, bridge, current } })
        {
            var refreshed = new EpisodeQueue(sparse, input, "b");
            check(refreshed.Next is null && refreshed.Items.Length == 2 && !refreshed.Items.Contains(conflict)
                && refreshed.Items.Count(e => e.Is("a", sparse.Item.Id)) == 1,
                "a sparse playing snapshot cannot hide the listing's provider ID behind another unknown copy");
        }
        check(new EpisodeQueue(current, [changed, third], null).Next is null &&
            new EpisodeQueue(sparse, [current, third], null).Next == third,
            "a changed ID for the playing file blocks autoplay, while filling in a missing ID is safe");

        (long, string?, string?, bool)[] tracks = [(8, "English [en-GB]", "en_GB", false), (21, null, "zh", false), (30, null, "zh-Hans", true)];
        check(SubtitlePick.Pick(tracks[..1], SubtitleDefault.ZhHans) == (false, null) &&
            SubtitlePick.Pick(tracks[..2], SubtitleDefault.ZhHans) == (true, 21) &&
            SubtitlePick.Pick(tracks, SubtitleDefault.ZhHans) == (true, 30) &&
            SubtitlePick.Pick(tracks, SubtitleDefault.En) == (true, 8),
            "GB is a language region and explicit simplified script beats generic Chinese");

        check(PlayerRules.Volume(0.98, 1.03, held: false) == 1 && PlayerRules.Volume(1, 1.05, held: false) == 1.05, "volume stops at 100% before the boost");
        check(PlayerRules.Volume(1, 1.05, held: true) == 1 && PlayerRules.Volume(1.98, 2.5, held: false) == 2, "a held key stays at 100%, the top is 200%");
        check(PlayerRules.StepRate(1, 1) == 1.25 && PlayerRules.StepRate(3, 1) == 3 && PlayerRules.StepRate(0.5, -1) == 0.5, "speed steps stay in range");
        check(PlayerRules.Clock(3723) == "1:02:03" && PlayerRules.Clock(63) == "01:03", "clock");
        check(PlayerRules.FitsIn(709_000, 2_054_000) && PlayerRules.FitsIn(709_000, null) && PlayerRules.FitsIn(0, 20_000),
            "a hand-picked version of another length keeps the current time");
        check(!PlayerRules.FitsIn(2_030_000, 2_054_000) && !PlayerRules.FitsIn(2_900_000, 2_054_000) && !PlayerRules.FitsIn(-1, null),
            "a time at or near the version's end starts it from the beginning");
        check(PlayerRules.Clock(long.MaxValue / 1000d) == "00:00" && PlayerRules.Clock(double.PositiveInfinity) == "00:00",
            "malformed remote durations do not overflow the player or the downloads page");
        check(PlayerRules.DownloadStatus(0, 72) == "已缓冲 1 分 12 秒" && PlayerRules.DownloadStatus(0, 1) == "0 KB/s", "a full buffer is not a lost connection");

        check(PlayerRules.Duration(65 * 60_000) == "1 小时 05 分" && PlayerRules.Duration(48 * 60_000) == "48 分钟", "duration");
        check(PlayerRules.PosterLine(Item("m", ItemKind.Movie, "片", year: 2020) with { CommunityRating = 7.84 }) == "2020 · ★ 7.8", "a poster's line");
        const long mb = 1 << 20;
        check(EngineTrialSession.WarmSpots(10 * mb, 1000 * mb, 100_000, 50_000).SequenceEqual([(0, 4 * mb), (998 * mb, 2 * mb), (500 * mb, 4 * mb)]), "warms the beginning, the end and the place to go on at");
        check(EngineTrialSession.WarmSpots(10 * mb, 1000 * mb, 100_000, 0).SequenceEqual([(0, 8 * mb), (998 * mb, 2 * mb)]), "from the start, the beginning gets both parts");
        check(EngineTrialSession.WarmSpots(10 * mb, null, null, 50_000).SequenceEqual([(0, 8 * mb)]), "an unknown size warms only the beginning");
        check(PlayerRules.OncePerTitle([all[1], all[2], Item("m", ItemKind.Movie, "片")]).Select(i => i.Id).SequenceEqual(["b1", "m"]), "one card a series in 继续观看");
        var unnamed = all[1] with { SeriesName = "", SeriesId = null };
        var idOnly = unnamed with { SeriesId = "1" };
        ServerItem[] rows = [new("a", unnamed), new("a", unnamed with { Id = "b2" }),
            new("a", idOnly), new("b", idOnly), new("b", idOnly with { Id = "b2" })];
        check(PlayerRules.OncePerTitle(rows).SequenceEqual(rows.Take(4)),
            "episodes without a series stay separate and local series IDs only collapse within one server");

        MediaItem Seen(MediaItem e, bool played, long at = 0, long? when = null) => e with { UserData = new UserData(at, played, false, when) };
        check(PlayerRules.StartEpisode(all) is null, "an unwatched series has no place to go on");
        check(PlayerRules.StartEpisode([Seen(all[3], true), all[2], all[1]])?.Id == "a2", "a series goes on after the last finished episode");
        check(PlayerRules.StartEpisode([Seen(all[3], true), Seen(all[2], false, 5000), all[1]])?.Id == "a2", "a series goes on in the episode begun");
        check(PlayerRules.StartEpisode([Seen(all[3], false, 5000, when: 900), Seen(all[2], true, when: 100), all[1]])?.Id == "a1", "the episode watched last wins over a later one");
        var first = Seen(all[3], true);
        var mirror = first with { Id = "other-copy", UserData = null };
        check(PlayerRules.StartEpisode([first, mirror, all[2]]) == all[2] &&
            PlayerRules.StartEpisode([all[2] with { Id = first.Id }, first])?.EpisodeNumber == 2,
            "a completed episode advances across mirrored copies and colliding local item IDs");
        var longSeason = Seen(all[2] with { EpisodeNumber = 10_002 }, false, 5000);
        var laterSeason = Seen(all[1], false, 2000);
        check(PlayerRules.StartEpisode([longSeason, laterSeason]) == laterSeason,
            "a long season never outranks a later season with the same timestamp");
        var noSeason = first with { SeasonNumber = null };
        check(PlayerRules.StartEpisode([noSeason, all[2]]) == all[2] &&
            PlayerRules.SeasonEpisodes([], [noSeason], 1) is [{ Number: 1 }] &&
            PlayerRules.SeasonList([], [noSeason]) is [{ Number: 1 }],
            "the picker, progress and available versions agree on season one for missing season metadata");
        var now = new DateTimeOffset(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);
        string Ago(TimeSpan before) => PlayerRules.Ago((now - before).ToUnixTimeMilliseconds(), now);
        check(Ago(TimeSpan.FromSeconds(20)) == "刚刚" && Ago(TimeSpan.FromHours(5)) == "5 小时前" && Ago(TimeSpan.FromDays(29)) == "29 天前" &&
              Ago(TimeSpan.FromDays(45)) == "1 月 24 日" && Ago(TimeSpan.FromDays(400)) == "2025 年 2 月" && PlayerRules.Ago(null, now) == "", "time ago");
        var listed = PlayerRules.SeasonEpisodes([new TmdbEpisode(1, 1, "一", "", null, null, 40)], all, 1);
        check(listed.Count == 2 && listed[0].Name == "一" && listed[1].Number == 2, "the server's extra episodes join TMDB's");
        check(PlayerRules.SeasonList([new TmdbSeason(0, "特别篇", 1, null, null), new TmdbSeason(1, "第 1 季", 2, null, null)], all).Select(s => s.Number).SequenceEqual([1, 2, 0]), "seasons from both, specials last");
        check(PlayerRules.Size(3L << 30) == "3.00 GB" && PlayerRules.Bitrate(24_500_000) == "24.5 Mbps" && PlayerRules.Channels(8) == "7.1", "sizes");

        check(PlayerRules.NextPreload(680, 800, null, false, true) == (true, 150_000), "warm at 85 percent with enough life for handoff");
        check(PlayerRules.NextPreload(3060, 3600, null, false, true) == (false, 0), "a long episode cannot prefetch so early that the prepared stream expires");
        check(PlayerRules.NextPreload(3360, 3600, null, false, true, 2) == (true, 150_000), "the handoff deadline uses wall time at double speed");
        check(PlayerRules.NextPreload(640, 1000, 700, false, true) == (true, 150_000), "warm one minute before long credits");
        check(PlayerRules.NextPreload(700, 1000, 700, true, true) == (false, 30_000), "preserve a usable head across an immediate credits skip");
        check(PlayerRules.NextPreload(716, 1000, 700, true, true) == (false, 120_000), "refresh in credits without reading bytes again");
        check(PlayerRules.NextPreload(910, 1000, null, true, true) == (false, 120_000), "refresh with 90 seconds left");
        check(PlayerRules.NextPreload(960, 1000, null, true, false) == (false, 0), "wait for the next check");

        var mark = new ManualMark(null, 90_000, 60_000);
        SkipSegment[] found = [new(SegmentType.Intro, 5_000, 80_000, "server", 1), new(SegmentType.Recap, 0, 5_000, "server", 1)];
        var merged = mark.Over(found, 1_000_000);
        check(merged.Count == 3 && merged.Single(s => s.Kind == SegmentType.Intro) is { Provider: "manual", EndMs: 90_000 }, "a mark replaces the found one of its kind only");
        check(merged.Single(s => s.Kind == SegmentType.Credits) is { StartMs: 940_000, EndMs: 1_000_000 }, "credits are counted from the end");
        check(new ManualMark(null, 90_000, null).For(60_000).Count == 0, "a mark longer than the file is ignored");
        check(new ManualMark(long.MinValue, 90_000, null).For(120_000).Single().StartMs == 0,
            "a corrupt manual intro cannot seek before the start of the file");

        var modes = new SkipModes(SkipMode.Auto, SkipMode.Button, SkipMode.Auto, true);
        SkipAction? At(long ms, MediaItem item, bool next = true, SkipSegment[]? segments = null)
        {
            using var session = modes.Session(item);
            session.SetSegments(segments ?? merged.ToArray());
            return session.Poll(ms, 1_000_000, true, 0, next).Action;
        }
        check(At(6_000, all[2]) is { Automatic: true } && At(6_000, all[3]) is { Automatic: false }, "the first episode's intro is only offered");
        check(At(950_000, all[2]) is { NextEpisode: true } && At(950_000, all[2], next: false) is { NextEpisode: false }, "credits lead on when there is a next episode");
        using (var session = modes.Session(all[2]))
        {
            session.SetSegments(merged.ToArray());
            var credits = session.Poll(950_000, 1_000_000, true, 0, true).Action!;
            session.Activate(credits, 0);
            session.Start(953_000, null);
            check(session.Poll(953_000, 1_000_000, true, 4_000, true).Action is null,
                "reopening the same credits after a failed switch does not start another countdown");
        }
        check(At(500_000, all[2]) is null, "nothing to skip in the middle");
        SkipSegment[] early = [new(SegmentType.Credits, 900_000, 950_000, "server", 1)];
        check(At(910_000, all[2], segments: early) is { NextEpisode: false }, "a scene after the credits is not lost");
    }

    public static void Preferences(EngineTrialSession session, Action<bool, string> check)
    {
        var p = session.Player;
        check(p.Volume == 1 && p.HardwareDecoding && p.SubtitleLook.Label == "默认" && p.Skips.Intro == SkipMode.Auto, "player defaults");
        p.Volume = 1.2;
        p.AudioDelayMs = -250;
        p.SubtitleLook = new SubtitleLook(0xFFFFE15A, "shadow", 1.6);
        p.DanmakuFont = 40;
        var again = session.Player;
        check(again.Volume == 1.2 && again.AudioDelayMs == -250 && again.DanmakuFont == 40, "player settings are saved");
        check(again.SubtitleLook.Label == "黄 · 阴影 · 粗", "subtitle look is saved");

        p.HdrSubtitleBrightness = .85;
        p.HdrGraphicBrightness = .7;
        p.HdrTranslationBrightness = .55;
        SubtitleExposure Output(bool requested, bool active, bool presented, bool rejected) =>
            SubtitleExposure.ForOutput(requested, active, presented, rejected, again.HdrSubtitleBrightness,
                again.HdrGraphicBrightness, again.HdrTranslationBrightness);
        var pq = Output(true, true, true, false);
        var sdr = new SubtitleExposure(false, 1, 1, 1);
        check(pq == new SubtitleExposure(true, .85, .7, .55) &&
            SubtitleExposure.Tint(0xFFFFE15A, pq.Text) == 0xFFD9BF4C &&
            SubtitleExposure.Tint(0xFFFFFFFF, pq.Translation) == 0xFF8C8C8C,
            "text, graphics and translated overlays have distinct HDR brightness");
        check(Output(false, true, true, false) == sdr && Output(true, false, true, false) == sdr &&
            Output(true, true, false, false) == sdr && Output(true, true, true, true) == sdr &&
            Output(true, true, true, false) == pq, "pending, rejected and moved outputs never inherit stale PQ subtitle values");
        var options = new Dictionary<string, string>();
        using var shader = new SubtitleShader();
        check(!shader.SetGraphic((name, value) =>
        {
            if (value == "video") return false;
            options[name] = value;
            return true;
        }, .55, "pq") && options["glsl-shaders"] == "" && options["blend-subtitles"] == "no",
            "failed graphic blend must also remove its shader");
        again.ResetSubtitleBrightness();
        check(Output(true, true, true, false) == new SubtitleExposure(true, 1, 1, 1) && again.SubtitleLook == p.SubtitleLook,
            "resetting HDR leaves the subtitle style intact");
        var episode = Item("e1", ItemKind.Episode, season: 1, episode: 1);
        session.SaveMark("A", episode, new ManualMark(null, 90_000, null));
        check(session.Mark("A", Item("e2", ItemKind.Episode, season: 1, episode: 2)).IntroEndMs == 90_000, "a mark serves the whole season");
        check(session.Mark("A", Item("e3", ItemKind.Episode, season: 2, episode: 1)).IsEmpty, "another season has its own");
        var copy = episode with { Id = "other", SeriesId = "show-b" };
        check(session.Mark("B", copy).IsEmpty, "a same-name series without verified parent IDs has its own mark");
        session.SaveMark("B", copy, new ManualMark(null, 30_000, null));
        check(session.Mark("A", episode).IntroEndMs == 90_000 && session.MarkCount == 2, "a second cold library cannot overwrite the first mark");
        session.SaveMark("A", episode, new ManualMark());
        check(session.Mark("B", copy).IntroEndMs == 30_000 && session.MarkCount == 1, "clearing the first season leaves the second library alone");
        session.SaveMark("B", copy, new ManualMark());
    }
}
