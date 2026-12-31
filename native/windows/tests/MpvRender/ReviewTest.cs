using Viora.WinUI.Mpv;

internal static class ReviewTest
{
    public static async Task Run(MpvPlayer player, string clip)
    {
        var timeout = TimeSpan.FromSeconds(8);
        var speed = new TemporarySpeed();
        if (!player.SetSpeed(1.25) || !speed.Begin(player.GetDouble("speed")!.Value, player.SetSpeed) ||
            player.GetDouble("speed") != 2.5 || !speed.End(player.SetSpeed) || player.GetDouble("speed") != 1.25)
            throw new InvalidOperationException("Held speed was not restored");
        player.SetSpeed(1);

        var at = player.GetDouble("time-pos")!.Value;
        if (!await player.StepFrame(false).WaitAsync(timeout)) throw new InvalidOperationException("Frame step rejected");
        await Until(() => player.Paused && player.GetDouble("time-pos") > at + .04, "frame step");
        if (player.GetDouble("time-pos") > at + .13) throw new InvalidOperationException("More than one frame advanced");
        if (!await player.StepFrame(true).WaitAsync(timeout)) throw new InvalidOperationException("Frame back rejected");
        await Until(() => player.Paused && Math.Abs((player.GetDouble("time-pos") ?? -1) - at) < .04, "frame back");

        var folder = Path.Combine(Path.GetDirectoryName(clip)!, "截图 A");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "用户选择的截图.png");
        await VideoScreenshot.Save(path, player.CaptureVideo, () => true).WaitAsync(timeout);
        if (new FileInfo(path).Length < 64 || Directory.GetFiles(folder).Length != 1)
            throw new InvalidOperationException("Video screenshot was not saved at the selected path");

        if (!player.SeekExact(2.25)) throw new InvalidOperationException("Exact seek rejected");
        await Until(() => Math.Abs((player.GetDouble("time-pos") ?? -1) - 2.25) < .09, "exact seek");
        var defaults = (player.Get("ab-loop-a"), player.Get("ab-loop-b"));
        if (!player.SetLoop(2000, 3000)) throw new InvalidOperationException("A/B loop rejected");
        player.Paused = false;
        await Until(() => player.GetDouble("time-pos") > 2.5, "loop start");
        await Until(() => player.GetDouble("time-pos") is >= 1.9 and < 2.4, "loop restart");
        if (!player.ClearLoop()) throw new InvalidOperationException("Cannot clear A/B loop");
        await Until(() => player.GetDouble("time-pos") > 3.1, "normal playback after loop");
        player.Paused = true;
        if (!player.SetLoop(1000, 2500)) throw new InvalidOperationException("Cannot arm the previous episode's loop");
        var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Loaded() => reloaded.TrySetResult();
        player.FileLoaded += Loaded;
        try
        {
            player.Load(clip, null, 0, paused: true);
            await reloaded.Task.WaitAsync(timeout);
            if ((player.Get("ab-loop-a"), player.Get("ab-loop-b")) != defaults)
                throw new InvalidOperationException("New file inherited old loop boundaries");
        }
        finally { player.FileLoaded -= Loaded; }
        Console.WriteLine("PASS precise seek, frame stepping, held speed, screenshot file and A/B wrap/reset");

        async Task Until(Func<bool> ready, string action)
        {
            var start = Environment.TickCount64;
            while (!ready())
            {
                if (Environment.TickCount64 - start > timeout.TotalMilliseconds)
                    throw new TimeoutException($"{action} at {player.GetDouble("time-pos")}");
                await Task.Delay(20);
            }
        }
    }
}
