using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Viora.WinUI.Mpv;

var portrait = Portrait();
var blank = new byte[portrait.Length];
using var mask = new PersonMask();
Console.WriteLine("Running Windows ML on an in-memory synthetic portrait");
var detected = await Evaluate(portrait);
Check(detected.Occupied && (detected.Blocked(70, 16, 192) & (1UL << 32)) != 0, "protect face");
Check((detected.Blocked(160, 12, 192) & (1UL << 32)) != 0, "protect torso");
Check((detected.Blocked(20, 16, 192) & 3) == 0, "leave background visible");
Check(!(await Evaluate(blank)).Occupied, "release mask on scene change");
mask.Submit(portrait, 192, 192, Environment.TickCount64, 0);
mask.Clear();
await Wait();
Check(mask.Current == null, "clear discards an in-flight detection after seek");
await Evaluate(portrait);
await Task.Delay(850);
Check(mask.Current == null, "expire stale mask without another frame");
mask.Submit(portrait, 192, 192, Environment.TickCount64, 0);
mask.Dispose();
mask.Dispose();
await Task.Delay(150);
Check(!mask.CanAccept && mask.Current == null, "stop during inference");

const ulong edges = 1UL | (1UL << 63);
Check(PersonMaskGrid.Clip(0, 4, 12, 64) == (0, 12), "clear lane");
Check(PersonMaskGrid.Clip(ulong.MaxValue, 4, 12, 64).Width == 0, "full foreground");
Check(PersonMaskGrid.Clip(edges, -5, 80, 64) == (6, 62), "edge columns and offscreen origin");
Check(PersonMaskGrid.Clip(1UL << 32, 30, 15, 64) == (3, 12), "preserve larger span");
Check(PersonMaskGrid.Clip(1, 0, 64, 64) == (1, 63), "last column has no shift overflow");
var scores = new float[192 * 192];
Array.Fill(scores, 1f, 189, 3);
Array.Fill(scores, 1f, 191 * 192, 3);
var corners = new PersonMaskGrid(scores, 0, 0);
Check(corners.Blocked(0, 1, 64) == 3UL << 62 && corners.Blocked(63, 1, 64) == 3 &&
      corners.Blocked(2, 60, 64) == 0, "motion margin does not wrap opposite edges");

async Task<PersonMaskGrid> Evaluate(byte[] frame)
{
    var watch = Stopwatch.StartNew();
    // Cold session setup can consume an entire sample. Only accept a fresh result.
    mask.Clear();
    while (watch.Elapsed < TimeSpan.FromSeconds(15))
    {
        mask.Submit(frame, 192, 192, Environment.TickCount64, 0);
        await Wait();
        if (mask.Current is { } grid) return grid;
    }
    throw new Exception("No mask produced: " + mask.Status);
}

async Task Wait()
{
    var watch = Stopwatch.StartNew();
    while (!mask.CanAccept)
    {
        if (watch.Elapsed > TimeSpan.FromSeconds(15)) throw new Exception("Mask unavailable: " + mask.Status);
        await Task.Delay(10);
    }
}

static void Check(bool ok, string test)
{
    if (!ok) throw new Exception(test);
    Console.WriteLine("PASS " + test);
}

static byte[] Portrait()
{
    var image = new byte[192 * 192 * 4];
    for (int y = 0; y < 192; y++)
    for (int x = 0; x < 192; x++)
    {
        bool Oval(int cx, int cy, int w, int h) =>
            (x - cx) * (x - cx) * h * h + (y - cy) * (y - cy) * w * w <= w * w * h * h;
        int color = 0xE1E1E1;
        if (Oval(96, 190, 75, 78)) color = 0x36637B;
        if (x is >= 77 and <= 115 && y is >= 94 and <= 116 || Oval(96, 120, 20, 10)) color = 0xC87D6A;
        if (Oval(96, 55, 39, 48)) color = 0x302118;
        if (Oval(96, 66, 36, 45)) color = 0xE29E75;
        if (Oval(96, 39, 35, 6) || Oval(84, 62, 5, 3) || Oval(108, 62, 5, 3)) color = 0x302118;
        if (Oval(96, 88, 10, 3)) color = 0x8F4840;
        int i = (y * 192 + x) * 4;
        image[i] = (byte)color;
        image[i + 1] = (byte)(color >> 8);
        image[i + 2] = (byte)(color >> 16);
        image[i + 3] = 255;
    }
    return image;
}
