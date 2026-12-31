using Viora.WinUI.Mpv;

internal static class PlayerDiagnosticsTest
{
    public static void Run(Action<bool, string> check)
    {
        var writes = new Dictionary<string, string>();
        bool Set(string key, string value)
        {
            if (key == "demuxer-max-bytes" && long.Parse(value) > (256L << 20) &&
                writes.GetValueOrDefault("cache-on-disk") != "yes")
                throw new Exception("large allowance before disk mode");
            if (key == "cache-on-disk" && value == "no" &&
                long.Parse(writes.GetValueOrDefault("demuxer-max-bytes", "0")) > (256L << 20))
                throw new Exception("disabled disk before restoring a safe allowance");
            writes[key] = value;
            return true;
        }
        string? Get(string key) => writes.GetValueOrDefault(key);
        var disk = PlayerBuffer.Apply(2048, 256, () => "scratch", Set, Get);
        check(disk.Disk == true && Get("demuxer-max-bytes") == "2147483648", "a large buffer is applied after confirming disk mode");
        var refused = PlayerBuffer.Apply(1024, 256, () => throw new UnauthorizedAccessException(), Set, Get);
        check(refused is { Disk: false, Limit: 256, Failure: "directory" } &&
            Get("demuxer-max-bytes") == "268435456", "a reused disk player cannot inherit 2 GiB in RAM on a directory failure");
        foreach (var rejected in new[] { "demuxer-cache-dir", "directory-readback", "cache-on-disk", "demuxer-max-back-bytes", "demuxer-max-bytes", "readback" })
        {
            writes.Clear();
            bool once = true;
            var result = PlayerBuffer.Apply(2048, 256, () => "scratch", (key, value) =>
            {
                if (!once || key != rejected) return Set(key, value);
                once = false;
                return false;
            }, key => rejected == "directory-readback" && key == "demuxer-cache-dir" ? "old-folder"
                : rejected == "readback" && Get(key) == "yes" ? null : Get(key));
            check(result is { Disk: false, Limit: 256, Failure: not null } && Get("cache-on-disk") == "no"
                && Get("demuxer-max-bytes") == "268435456" && Get("demuxer-max-back-bytes") == "67108864",
                $"unconfirmed {rejected} rolls back both playback buffer budgets");
        }
        try
        {
            PlayerBuffer.Apply(1024, 256, () => "scratch", (_, _) => false, Get);
            throw new Exception("unsafe buffer accepted");
        }
        catch (InvalidOperationException) { check(true, "unknown buffer limits cannot be advertised as a safe fallback"); }

        var times = new FrameTimes();
        times.Reset(24);
        for (int i = 0; i < 99; i++) times.Add(8);
        times.Add(427);
        var spike = times.Finish(25);
        for (int i = 0; i < 30; i++) times.Add(65);
        var slow = times.Finish(30);
        check(spike is { Count: 100, P95: 8, P99: 8, Maximum: 427, Dropped: 1 } &&
            slow is { Count: 30, P95: 65, P99: 65, Maximum: 65, Dropped: 5 },
            "a single long frame is distinguishable from a slow window and drops are deltas");
        times.Add(16);
        check(times.Finish(1).Dropped == 1, "a new file resetting the frame counter cannot cause negative drops");
        times.Add(312);
        times.Reset(4);
        times.Add(11);
        check(times.Finish(4) is { Count: 1, Maximum: 11, Dropped: 0 },
            "a same-resolution file switch discards unfinished timing windows");

        var grid = new PersonMaskGrid(new float[192 * 192], 9, 1000, 2000);
        check(!PersonMaskGrid.CaptureDue(124, 500) && !PersonMaskGrid.CaptureDue(125, 125) &&
            PersonMaskGrid.CaptureDue(125, 250) && PersonMaskGrid.CaptureDue(250, 0),
            "2x sampling advances with the media clock, bounded at eight per second");
        check(PersonMaskGrid.EdgeLanes(12, 1000, 40) == 5 && PersonMaskGrid.EdgeLanes(2, 1000, 40) == 2,
            "stale detections restrict live and incoming lanes to the same outer band");
        check(grid.Fresh(9, 1250, 2250) && !grid.Fresh(9, 1250, 2500) &&
            !grid.Fresh(9, 1510, 2000) && !grid.Fresh(9, 1100, 1000) && !grid.Fresh(10, 1010, 2010),
            "person masks expire on double speed, wall time, backward seek or a new playback generation");
        var a = new byte[192 * 192 * 4];
        var b = new byte[a.Length];
        Array.Fill(b, (byte)4);
        check(!PersonMaskGrid.Cut(a, b), "slight camera noise preserves the last detection");
        Array.Fill(b, (byte)140);
        check(PersonMaskGrid.Cut(a, b), "a scene cut retires the old detection before the new inference returns");

        var log = new List<string>();
        var session = new PlaybackJournal(log.Add);
        session.Record(PlayStep.Switch, PlayResult.Start);
        session.Record(PlayStep.Switch, PlayResult.Failed, 90, -12);
        session.Record(PlayStep.Source, PlayResult.KeptOriginal);
        session.Record(PlayStep.Switch, PlayResult.Start);
        session.Record(PlayStep.Switch, PlayResult.Confirmed, 28);
        var report = session.Summary();
        check(log.All(line => line.Contains(session.Id)) && report.Contains("attempt=1 stage=Switch outcome=Failed elapsedMs=90 code=-12") &&
            report.Contains("attempt=1 stage=Source outcome=KeptOriginal") && report.Contains("attempt=2 stage=Switch outcome=Confirmed elapsedMs=28"),
            "one playback ID distinguishes a failed switch from the next success and records recovery");
        for (int i = 0; i < 60; i++) session.Record(PlayStep.Seek, PlayResult.Confirmed);
        check(session.Summary().Split(Environment.NewLine).Length == 49 && !session.Summary().Contains("stage=Switch") &&
            new PlaybackJournal(log.Add).Id != session.Id, "clipboard report stays bounded and isolated per player");
    }
}
