using Viora.WinUI.Mpv;

internal static class SubtitleTrackTest
{
    // Reuse the paused raw-video fixture and the exact libmpv DLL distributed with the app.
    public static async Task Run(MpvPlayer player, string clip)
    {
        var timeout = TimeSpan.FromSeconds(8);
        var first = await Add("zh", "甲");
        var second = await Add("en", "Second");
        if (first == second || !new SubtitlePair(first, second).Apply(() => player.Subtitles, player.Set))
            throw new InvalidOperationException("Primary and secondary subtitles were not independently selected");
        if (!player.Set("sub-delay", "0.25") || !player.Set("secondary-sub-delay", "-0.25") ||
            player.GetDouble("sub-delay") != 0.25 || player.GetDouble("secondary-sub-delay") != -0.25)
            throw new InvalidOperationException("Separate subtitle delays were not applied");

        var primaryCue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PrimaryTextChanged += text => { if (text.Contains("甲")) primaryCue.TrySetResult(); };
        player.SecondTextChanged += text => { if (text.Contains("Second")) secondCue.TrySetResult(); };
        if (!player.WatchPrimaryText(true) || !player.WatchSecondText(true) || !player.Seek(2.75))
            throw new InvalidOperationException("Cannot watch timed subtitles");
        await Task.WhenAll(primaryCue.Task, secondCue.Task).WaitAsync(timeout);
        if (!player.WatchPrimaryText(false) || !player.WatchSecondText(false))
            throw new InvalidOperationException("Cannot restore subtitle rendering");
        if (await player.AddSubtitle(clip + ".missing.srt", "Missing", "en").WaitAsync(timeout) ||
            player.Subtitles != new SubtitlePair(first, second))
            throw new InvalidOperationException("Missing subtitle loaded or replaced the current selection");
        if (!default(SubtitlePair).Apply(() => player.Subtitles, player.Set) || player.Subtitles != default)
            throw new InvalidOperationException("One of the subtitle tracks remained selected");
        Console.WriteLine("PASS dual subtitle selection, timed text, command failure and close all");

        async Task<long> Add(string language, string caption)
        {
            var file = clip + "." + language + ".srt";
            await File.WriteAllTextAsync(file, $"1\n00:00:01,000 --> 00:00:04,000\n{caption}\n\n");
            if (!await player.AddSubtitle(file, caption, language).WaitAsync(timeout) || player.ExternalSubtitle(file) is not { } id)
                throw new InvalidOperationException("Cannot identify the newly added " + language + " subtitle");
            return id;
        }
    }
}
