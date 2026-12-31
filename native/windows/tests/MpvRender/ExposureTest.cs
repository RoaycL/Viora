using Viora.WinUI.Mpv;

internal static class ExposureTest
{
    // A VobSub picture of a single opaque 64x16 white rectangle, visible from 1s to 5s.
    private static void WriteGraphic(string path)
    {
        using var f = File.Create(path);
        void Write(string hex) => f.Write(Convert.FromHexString(hex));
        // Matroska header and one S_VOBSUB track with a black and white palette.
        Write("1A45DFA3A34286810142F7810142F2810442F381084282886D6174726F736B614287810442858102");
        Write("1853806701FFFFFFFFFFFFFF1549A9668F2AD7B1830F42404D80817657418176");
        Write("1654AE6B40B0AE40ADD7810173C581018381118688535F564F4253554263A24095");
        f.Write(System.Text.Encoding.ASCII.GetBytes("size: 128x72\npalette: " +
            string.Join(", ", Enumerable.Range(0, 16).Select(i => i == 7 ? "ffffff" : "000000")) + "\n"));
        Write("1F43B67501FFFFFFFFFFFFFFE78203E8A0CCA1C68100000000420024");
        for (int i = 0; i < 16; i++) Write("0001");
        Write("0000003C0300700400F00502005F028037060004001401FF015F003C02FF9B820FA0");
    }

    public static async Task Run(string clip)
    {
        var timeout = TimeSpan.FromSeconds(10);
        using var p = new MpvPlayer("Viora-SubtitleTest");
        foreach (var (name, value) in new[] { ("demuxer","rawvideo"), ("demuxer-rawvideo-format","I420"),
            ("demuxer-rawvideo-w","128"), ("demuxer-rawvideo-h","72"), ("demuxer-rawvideo-fps","12"),
            ("hwdec","no"), ("vf","format=gamma=pq:primaries=bt.2020") })
            if (!p.Set(name, value)) throw new Exception(name);
        using var r = new MpvRenderer(p, 320, 180, enhanced: true);
        await r.Ready.WaitAsync(timeout);
        p.Log += line => Console.WriteLine("subtitle test: " + line);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        p.PlaybackRestarted += () => ready.TrySetResult();
        p.Load(clip, null, 0, paused: true);
        await ready.Task.WaitAsync(timeout);
        var sup = clip + ".mks";
        WriteGraphic(sup);
        if (!await p.AddSubtitle(sup, "graphic", "zh").WaitAsync(timeout) || p.ExternalSubtitle(sup) is not { } id ||
            !new SubtitlePair(id, null).Apply(() => p.Subtitles, p.Set))
            throw new InvalidOperationException("Missing VobSub fixture");
        var transfer = p.Get("video-out-params/gamma");
        Console.WriteLine($"subtitle fixture gamma={transfer}, type={p.Tracks().First(t => t.Type == "sub" && t.Id == id).Codec}");
        if (!MpvPlayer.IsHdrTransfer(transfer)) throw new Exception("Expected PQ test fixture");
        if (!p.SeekExact(2.5)) throw new Exception("Cannot position VobSub fixture");
        await Task.Delay(350);
        r.SetOutput(true, false, 0, 0);
        await Task.Delay(350);
        uint[] column = [];
        r.TestColumn = value => Volatile.Write(ref column, value);
        async Task<(int Cue, int Outside)> Read(bool hdr)
        {
            await Task.Delay(250);
            await r.Probe().WaitAsync(timeout);
            var data = Volatile.Read(ref column);
            if (r.HdrActive != hdr || r.HdrRejected || data.Length != 180) throw new Exception("Unexpected test target");
            int Green(uint v) => hdr ? (int)(v >> 10 & 1023) : (int)(v >> 8 & 255);
            var cue = data.Skip(98).Take(46).Max(Green);
            int outside = Green(data[24]);
            Console.WriteLine($"subtitle pixels hdr={hdr} peak={cue} outside={outside} blend={p.Get("blend-subtitles")}");
            return (cue, outside);
        }
        var original = await Read(true);
        string grab = clip + "-hdr.png";
        await VideoScreenshot.Save(grab, p.CaptureVideo, () => true).WaitAsync(timeout);
        var clean = await File.ReadAllBytesAsync(grab);
        if (!p.Set("sub-visibility", "no")) throw new Exception("Cannot hide subtitles");
        await VideoScreenshot.Save(grab, p.CaptureVideo, () => true).WaitAsync(timeout);
        var hidden = await File.ReadAllBytesAsync(grab);
        if (!clean.SequenceEqual(hidden)) throw new Exception("HDR screenshot unexpectedly included subtitles");
        if (!p.Set("sub-visibility", "yes")) throw new Exception("Cannot restore subtitles");
        if (!p.SubtitleShader.SetGraphic(p.Set, .7, transfer)) throw new Exception("Cannot set VobSub brightness");
        var adjusted = await Read(true);
        if (!p.SubtitleShader.SetGraphic(p.Set, 1, transfer)) throw new Exception("Cannot reset VobSub brightness");
        var reset = await Read(true);
        if (adjusted.Cue < 100 || adjusted.Cue >= original.Cue - 12 || Math.Abs(original.Outside - adjusted.Outside) > 6 ||
            Math.Abs(original.Cue - reset.Cue) > 6) throw new Exception("Subtitle exposure changed the picture, did not dim or failed to reset");
        r.SetOutput(false, false, 0, 0);
        var sdr = await Read(false);
        if (sdr.Cue < 210 || p.Get("blend-subtitles") != "no") throw new Exception("Unexpected VobSub dimming on SDR output");
        Console.WriteLine("PASS graphic subtitle HDR adjustment, unaffected video and SDR reset");
        var text = clip + ".srt";
        await File.WriteAllTextAsync(text, "1\n00:00:01,000 --> 00:00:05,000\n███████\n\n");
        if (!await p.AddSubtitle(text, "text", "en").WaitAsync(timeout) || p.ExternalSubtitle(text) is not { } sid ||
            !p.Set("sub-pos", "75") || !p.Set("secondary-sub-pos", "75") || !p.Set("sub-font-size", "80"))
            throw new Exception("Cannot select text fixture");
        r.SetOutput(true, false, 0, 0);
        foreach (var track in new SubtitlePair[] { new(sid, null), new(null, sid) })
        {
            if (!track.Apply(() => p.Subtitles, p.Set) || !p.SeekExact(2.5)) throw new Exception("Cannot change text slot");
            await Task.Delay(250);
            if (!p.Set("sub-color", "#FFFFFFFF")) throw new Exception("Text style rejected");
            var full = await Read(true);
            if (!p.Set("sub-color", $"#{SubtitleExposure.Tint(0xFFFFFFFF, .7):X8}")) throw new Exception("Text gain rejected");
            var dimmed = await Read(true);
            if (dimmed.Cue < 100 || dimmed.Cue >= full.Cue - 12 || Math.Abs(full.Outside - dimmed.Outside) > 6)
                throw new Exception($"Text exposure failed on {track}");
        }
        Console.WriteLine("PASS primary and secondary HDR text exposure after output change");
        r.TestColumn = null;
    }
}
