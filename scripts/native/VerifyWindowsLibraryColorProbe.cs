#:include WindowsReleaseDesktop.cs
#:property PublishAot=false

using System;
using Bin = WindowsReleaseDesktop.ColorBin;
using Read = WindowsReleaseDesktop.ColorRead;
using Probe = WindowsReleaseDesktop.ColorFailureProbe;
using Votes = WindowsReleaseDesktop.FrameColorVotes;

internal static class VerifyWindowsLibraryColorProbe
{
    public static void Main()
    {
        // Pass/fail uses the exact extracted old predicates, not the diagnostic
        // bins. Exercise every RGB value and one nonfixture chapter selector.
        for (uint r = 0; r < 256; r++)
        for (uint g = 0; g < 256; g++)
        for (uint b = 0; b < 256; b++)
        {
            Need(WindowsReleaseDesktop.MatchesFixturePixel('B', r, g, b) == (r < 45 && g < 50 && b > 175), "Blue acceptance");
            Need(WindowsReleaseDesktop.MatchesFixturePixel('G', r, g, b) == (r < 45 && g > 160 && b < 70), "Green acceptance");
            Need(WindowsReleaseDesktop.MatchesFixturePixel('R', r, g, b) == (r > 175 && g < 80 && b < 60), "Red acceptance");
        }
        Need(!WindowsReleaseDesktop.MatchesFixturePixel('X', 0, 16, 225), "unknown chapter");
        Need(Frame(8, 0, 16, 225) == Bin.Blue && Frame(7, 0, 16, 225) == Bin.Mixed, "eight of nine");
        Need(Frame(8, 0, 208, 33) == Bin.Green && Frame(8, 222, 36, 17) == Bin.Red, "other known chapters");
        Need(Frame(8, 23, 23, 23) == Bin.Black && Frame(8, 24, 23, 23) == Bin.Mixed, "black only belongs to diagnostics");
        var mixed = new Votes();
        for (int i = 0; i < 4; i++) mixed.Add(0, 16, 225);
        for (int i = 0; i < 5; i++) mixed.Add(0, 208, 33);
        Need(mixed.Classify() == Bin.Mixed, "separate votes never combine to a chapter");

        var probe = new Probe();
        Need(probe.Summary().StartsWith("polls=0 firstMs=-1 lastMs=-1 firstFullMs=-1 firstGreenMs=-1 firstRedMs=-1 capped=0 "), "empty snapshot");
        probe.RecordAt(2, Read.NotForeground, Bin.Blue);
        probe.RecordAt(3, Read.ForeignPoint, Bin.Blue);
        probe.RecordAt(161, Read.Full, Bin.Mixed);
        probe.RecordAt(2130, Read.Full, Bin.Green);
        probe.RecordAt(2120, Read.PixelRead, Bin.Blue);
        probe.RecordAt(2890, Read.Full, Bin.Black);
        probe.RecordAt(9700, Read.Full, Bin.Red);
        Need(probe.Summary() ==
            "polls=7 firstMs=2 lastMs=9700 firstFullMs=161 firstGreenMs=2130 firstRedMs=9700 capped=0 " +
            "reads[full,unowned,foreground,client,small,dc,map,point,pixel]=4,0,1,0,0,0,0,1,1 frames[b,g,r,black,mixed]=0,1,1,1,1",
            "partial samples never vote; only fixed bins are emitted");
        var clock = new Probe();
        clock.RecordAt(300, Read.Full, Bin.Mixed);
        clock.RecordAt(250, Read.Full, Bin.Green);
        Need(clock.Summary().Contains("lastMs=300 firstFullMs=300 firstGreenMs=300"), "monotonic observations");
        clock.RecordAt(12001, Read.Full, Bin.Blue);
        Need(clock.Summary().Contains("capped=1 reads[") && clock.Summary().StartsWith("polls=2 "), "time cap");
        var count = new Probe();
        for (int i = 0; i < 129; i++) count.RecordAt(i * 80, Read.Unowned, Bin.Blue);
        Need(count.Summary().StartsWith("polls=128 firstMs=0 lastMs=10160 firstFullMs=-1 firstGreenMs=-1 firstRedMs=-1 capped=1 "), "count cap");
        Console.WriteLine("viora_winui_library_blue_probe_contract=passed");
    }

    private static Bin Frame(int hits, uint r, uint g, uint b)
    {
        var frame = new Votes();
        for (int i = 0; i < 9; i++)
            if (i < hits) frame.Add(r, g, b);
            else frame.Add(99, 100, 101);
        return frame.Classify();
    }

    private static void Need(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
