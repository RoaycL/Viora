namespace Viora.WinUI.EngineTrial;

internal static class DanmakuLayout
{
    // All comments take the same time to cross the viewport. The gap changes
    // linearly. At entry it depends on the leading width, at exit on the
    // following width. The wider of the two gives the smaller gap.
    public static bool CanFollow(double viewport, double leading, double following, long elapsed, long crossing)
    {
        if (elapsed >= crossing) return true;
        var width = System.Math.Max(leading, following);
        return elapsed * (viewport + width) >= crossing * (width + viewport * 0.03);
    }
}
