using Viora.WinUI.Mpv;

internal static class PlaybackControlTest
{
    public static void Run(Action<bool, string> check)
    {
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
