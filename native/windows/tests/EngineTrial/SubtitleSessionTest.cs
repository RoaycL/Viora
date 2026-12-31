using Viora.WinUI.Mpv;

internal static class SubtitleSessionTest
{
    public static void Run(Action<bool, string> check)
    {
        var actual = new SubtitlePair(1, 2);
        var commands = new List<string>();
        bool Set(string key, string value)
        {
            commands.Add($"{key}={value}");
            long? id = long.TryParse(value, out var number) ? number : null;
            if (id == 9) return true; // The command was accepted but the selected track never changed.
            if (id == 10) return false;
            actual = key == "sid" ? actual with { Main = id } : actual with { Second = id };
            return true;
        }

        check(default(SubtitlePair).Apply(() => actual, Set) && actual == default &&
            commands.SequenceEqual(["sid=no", "secondary-sid=no"]), "关闭全部 clears both subtitle slots");
        actual = new(1, 2);
        check(!new SubtitlePair(1, 1).Apply(() => actual, Set) && actual == new SubtitlePair(1, 2),
            "the same subtitle cannot occupy both slots");
        foreach (var id in new long[] { 9, 10 })
            check(!new SubtitlePair(2, id).Apply(() => actual, Set) && actual == new SubtitlePair(1, 2),
                "an unconfirmed or rejected track selection restores both slots");
        commands.Clear();
        check(new SubtitlePair(2, 1).Apply(() => actual, Set) &&
            commands.SequenceEqual(["secondary-sid=no", "sid=2", "secondary-sid=1"]), "free a subtitle before moving it between slots");

        static MpvTrack Sub(long id, string language, bool external = false, string? title = null, string codec = "subrip") =>
            new(id, "sub", title, language, codec, false, external, null);
        var session = new SubtitleSession();
        var account = new object();
        var series = ("one", account, "show");
        session.BeginFile(series);
        session.RememberAudio(Sub(1, "jpn") with { Type = "audio" });
        session.BeginFile(series);
        MpvTrack[] audio = [Sub(1, "eng") with { Type = "audio" }, Sub(3, "ja"), Sub(8, "ja") with { Type = "audio" }];
        check(session.AudioFor(audio) == 8, "same-series audio selection follows the language, not the old track ID");
        session.BeginFile(("one", account, "other"));
        check(session.AudioFor(audio) == null, "audio selection cannot cross series");
        session.BeginFile(series);
        session.Remember(Sub(1, "chi"), Sub(2, "eng", true));
        session.BeginFile(series);
        MpvTrack[] tracks = [Sub(1, "ja"), Sub(2, "en", codec: "hdmv_pgs_subtitle"), Sub(6, "zh-cn")];
        check(session.Restore(tracks, new(1, null), 1) == new SubtitlePair(6, null),
            "new episode reorders IDs and has only a bitmap English subtitle");
        tracks = [.. tracks, Sub(7, "en"), Sub(8, "en-us", true)];
        check(session.Restore(tracks, new(6, null), 1) == new SubtitlePair(6, 8),
            "late external tracks restore the secondary language without displacing the primary");
        session.Remember(null, null);
        check(session.Restore(tracks, default, 6) == default, "late tracks respect explicit subtitle off");
        session.BeginFile(series);
        check(session.Restore(tracks, new(6, null), 6) == default, "explicit off follows the same series");
        session.BeginFile(("one", new object(), "show"));
        check(session.Restore(tracks, default, 6) == new SubtitlePair(6, null), "another account starts with its own defaults");
        session.Remember(null, null);
        session.BeginFile(("two", new object(), "peer"), verifiedNext: true);
        check(session.Restore(tracks, new(6, 8), 6) == default, "explicit subtitle off survives a verified cross-library continuation");
        session.BeginFile(("two", new object(), "peer"), verifiedNext: true);
        check(session.Restore(tracks, default, 6).Main == 6, "a new login on one server cannot inherit another account's off choice");
        session.Remember(Sub(1, "chi"), Sub(2, "eng"));
        session.BeginFile(("three", account, "other"), verifiedNext: true);
        check(session.Restore(tracks, default, 1) == new SubtitlePair(1, null), "temporary subtitle track choices stay inside one account");
        var original = new MpvTrack(1, "audio", "Main", "eng", "aac", true, false, 6, "5.1");
        var commentary = original with { Id = 11, Title = "Director's commentary", Channels = 2, Layout = "stereo" };
        var nextAudio = original with { Id = 12, Title = "原声", Language = "en" };
        var wrongLayout = nextAudio with { Id = 13, Layout = "5.1(side)" };
        var description = nextAudio with { Id = 14, Title = "English", Descriptive = true };
        session.RememberAudio(original);
        check(session.AudioFor([commentary, description, wrongLayout, nextAudio]) == 12 &&
            session.AudioFor([nextAudio, wrongLayout, description, commentary]) == 12 &&
            session.AudioFor([commentary, description]) is null, "audio role and layout survive renumbered and reordered tracks");
        session.RememberAudio(commentary);
        check(session.AudioFor([nextAudio, commentary with { Title = "导演评论", Id = 18 }]) == 18,
            "an explicit commentary preference follows the role when the title is translated");
    }
}
