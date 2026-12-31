using Viora.WinUI.Mpv;

internal static class PlaybackControlTest
{
    public static async Task Screenshots(Action<bool, string> check)
    {
        var directory = Directory.CreateTempSubdirectory("viora-截图-");
        var chosen = Path.Combine(directory.FullName, "画面 01.png");
        try
        {
            await File.WriteAllTextAsync(chosen, "existing");
            async Task<bool> BadFrame(string path)
            {
                await File.WriteAllTextAsync(path, "bad data");
                return true;
            }
            var invalid = false;
            try { await VideoScreenshot.Save(chosen, BadFrame, () => true); }
            catch (InvalidDataException) { invalid = true; }
            check(invalid && await File.ReadAllTextAsync(chosen) == "existing" && directory.GetFiles().Length == 1,
                "encoder success without a PNG cannot overwrite the chosen file or leave temporary data");
            await VideoScreenshot.Save(chosen, BadFrame, () => false);
            check(await File.ReadAllTextAsync(chosen) == "existing" && directory.GetFiles().Length == 1,
                "changing episode while capturing discards the old frame without altering the selected path");
        }
        finally { directory.Delete(true); }
    }

    public static void Run(Action<bool, string> check)
    {
        check(PlaybackReview.Timestamp("１：０２：０３．１２５", 3724) == 3723.125 &&
            PlaybackReview.Timestamp("62:03.125", 3724) == 3723.125 &&
            PlaybackReview.Timestamp("3723.125", 3724) == 3723.125 &&
            new[] { "3724", "1:60", "1:02:60", "01::03", "1.5:01", "00:00.1234", "-1", "NaN", "∞", "1e2" }
                .All(text => PlaybackReview.Timestamp(text, 3724) is null),
            "exact seek rejects invalid clock fields, unsupported precision and the end boundary");
        var review = new PlaybackReview();
        check(review.Mark(1001, 2000) && !review.Mark(1250, 2000) && !review.Mark(980, 2000) &&
            review.Wrap(null, true) is null && review.Mark(1999, 2000) && review.Wrap(1998, false) is null &&
            review.Wrap(1999, false) == 1001 && review.Wrap(null, true) == 1001 && !review.Outside(1001 / 1000d) &&
            review.Outside(1.999), "A alone cannot wrap; B and EOF return to A without losing a millisecond to rounding");
        review.Clear();
        check(!review.Active && review.A is null && review.Wrap(null, true) is null && !review.Outside(2.1),
            "clearing a loop or changing episode restores completion and unrestricted seeking");
        var boost = new TemporarySpeed();
        var speeds = new List<double>();
        bool SetSpeed(double speed) { speeds.Add(speed); return true; }
        check(boost.Begin(1.25, SetSpeed) && !boost.Begin(2.5, SetSpeed) && boost.End(SetSpeed) &&
            boost.End(SetSpeed) && speeds.SequenceEqual([2.5, 1.25]) && !boost.Active &&
            !boost.Begin(1, _ => false) && !boost.Active,
            "auto-repeat, focus loss and a late key-up restore the original speed just once");
        check("JKLMNISACFPDB0123456789".All(key => TemporarySpeed.Conflict(key.ToString()) != null) &&
            TemporarySpeed.Conflict("H") is null && TemporarySpeed.Conflict("") is null &&
            TemporarySpeed.Conflict(PlaybackReview.Input("ｋ")) is not null && PlaybackReview.Input("ｈ") == "H" &&
            TemporarySpeed.Conflict("HH") != null,
            "a custom boost key cannot steal playback shortcuts, percentages or A/B controls");
        var click = new PauseClick();
        foreach (var gap in new[] {120, 280, 450})
        {
            click.Schedule(0, 500);
            check(!click.Take(gap), $"a {gap}ms second tap can still be a Windows double click");
            click.Cancel();
            check(!click.Take(501), "the second press suppresses a queued pause");
        }
        click.Schedule(1000, 450);
        check(!click.Take(1100) && click.Take(1450) && !click.Take(1450), "one click pauses exactly once after the system interval");
        var before = new PlayerBounds(-1920, 40, 1600, 900);
        var tiny = before.Fit(new(-640, 34, 600, 920), 192);
        check(tiny == new PlayerBounds(-640, 569, 600, 337), "mini window fits a portrait monitor with top and side taskbars");
        check(before.Fit(new(0, 70, 1366, 698), 96, 192) == new PlayerBounds(0, 70, 800, 450),
            "unplugging the 200% monitor restores the window inside the remaining work area at 100%");
        check(before.Fit(new(-1920, 0, 1920, 1040), 144, 144) == before, "unchanged display restores placement exactly");
        var seek = new PlaybackSeek();
        var sent = new List<double>();
        ulong current = 0;
        bool Send(double target, ulong ticket)
        {
            sent.Add(target);
            current = ticket;
            return true;
        }
        seek.Schedule(610, 0);
        seek.Submit(1800, 500, Send);
        if (seek.TakePreview(800) is double late) seek.Submit(late, 800, Send);
        check(sent.SequenceEqual([1800d]), "a pointer or chapter jump supersedes the 610s key preview");
        var stale = seek.Ticket;
        seek.Schedule(1810, 600);
        seek.Schedule(1820, 1200);
        check(seek.TakePreview(1400) is null && seek.TakePreview(2000) == 1820 && seek.TakePreview(2001) is null,
            "a late timer cannot commit newer keystrokes early or twice");
        seek.Submit(1820, 2000, Send);
        check(!seek.Finish(stale) && seek.Waiting && seek.Finish(current) && !seek.Waiting,
            "an older restart dispatched after the next jump cannot swallow its rejection");
        check(!seek.Submit(900, 2100, (_, _) => false) && !seek.Waiting,
            "an immediately rejected seek never disables the confirmed position");
        seek.Submit(250, 3000, Send);
        check(!seek.NeedsClockCheck(4000) && seek.NeedsClockCheck(6000),
            "an ignored seek has a bounded wait before checking the real clock");
        seek.Reset();
        check(!seek.Finish(current) && !seek.Waiting, "an old rejection after a file change is ignored");

        MpvTrack original = new(11, "audio", "原声", "en", "aac", true, false, 2);
        var dub = original with { Id = 12, Title = "配音", Language = "zh", Selected = false };
        var pick = new AudioSelection(12, 500, true, true);
        check(pick.Confirmed([original, dub, dub with { Type = "sub", Selected = true }]) is null &&
            !pick.Expired(2499) && pick.Expired(2500),
            "queued track 12 cannot be remembered while audio 11 is selected, even with subtitle 12");
        check(pick.Confirmed([original with { Selected = false }, dub with { Selected = true }])?.Id == 12,
            "a delayed track change is confirmed from the new player state");
        check(!AudioSelection.ApplyDelay(0.05, _ => false, () => 0.05) &&
            !AudioSelection.ApplyDelay(0.05, _ => true, () => 0) &&
            !AudioSelection.ApplyDelay(0.05, _ => true, () => null) &&
            AudioSelection.ApplyDelay(0.05, _ => true, () => 0.05000001),
            "save a 50ms change only when accepted and confirmed at millisecond precision");
    }
}
