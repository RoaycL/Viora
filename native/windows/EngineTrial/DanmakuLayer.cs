// Draws one episode's danmaku over the video, following the player's clock, with
// the same rules as the TV app's DanmakuView: scrolling comments take the first
// free lane in the top half (dropped when every lane is busy), top and bottom ones
// hold still for 4 s, a comment more than 1 s late after a seek is skipped. The
// engine already filtered them.
using System;
using System.Collections.Generic;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using uniffi.viora_engine;

namespace Viora.WinUI.EngineTrial;

internal sealed class DanmakuLayer : Canvas
{
    private const long FixedMs = 4_000;
    private const long ShowLateMs = 1_000;

    private sealed record Live(DanmakuComment Comment, TextBlock View, double Width, int Lane, long ShownAt);

    private readonly List<Live> _scrolling = [];
    private readonly List<Live> _top = [];
    private readonly List<Live> _bottom = [];
    private DanmakuComment[] _comments = [];
    private int _next;
    private long _last = long.MinValue;

    /// <summary>Player position in ms; null while nothing plays.</summary>
    public Func<long?>? Clock { get; set; }

    /// <summary>Later by this much (negative = earlier), from the viewer's per-season choice.</summary>
    public long ShiftMs { get; set; }

    /// <summary>Lettering for a picture <see cref="DesignWidth"/> wide; it grows and shrinks with the picture.</summary>
    public double FontSize { get; set; } = 34;
    public double DesignWidth { get; set; } = 1920;
    /// <summary>How much of the height scrolling comments may use, from the top.</summary>
    public double Area { get; set; } = 0.5;
    /// <summary>How long one comment takes to cross the picture.</summary>
    public long CrossingMs { get; set; } = 9_000;

    /// <summary>The ones that hold still at the top and the bottom.</summary>
    public bool ShowFixed { get; set; } = true;

    public DanmakuLayer()
    {
        IsHitTestVisible = false;
        Opacity = 0.85;
        CompositionTarget.Rendering += OnFrame;
        Unloaded += (_, _) => CompositionTarget.Rendering -= OnFrame;
    }

    public DanmakuComment[] Comments
    {
        get => _comments;
        set
        {
            _comments = value;
            Reset(long.MinValue);
        }
    }

    private void Reset(long at)
    {
        _scrolling.Clear();
        _top.Clear();
        _bottom.Clear();
        Children.Clear();
        _last = at;
        _next = at == long.MinValue ? 0 : FirstAtOrAfter(at - ShowLateMs);
    }

    private int FirstAtOrAfter(long ms)
    {
        int lo = 0, hi = _comments.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (_comments[mid].TimeMs < ms) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private void OnFrame(object? sender, object e)
    {
        var raw = Clock?.Invoke();
        var width = ActualWidth;
        var height = ActualHeight;
        if (raw is null || _comments.Length == 0 || width <= 0)
        {
            if (Children.Count > 0) Reset(long.MinValue);
            return;
        }
        var now = raw.Value - ShiftMs;
        if (_last == long.MinValue || now < _last - 500 || now > _last + 2_000) Reset(now);
        _last = now;

        var size = FontSize * width / DesignWidth;
        var lineHeight = size * 1.35;
        var scrollLanes = Math.Max(1, (int)(height * Area / lineHeight));
        var fixedLanes = Math.Max(1, (int)(height * 0.25 / lineHeight));

        var admitted = 0;
        while (_next < _comments.Length && _comments[_next].TimeMs <= now && admitted < scrollLanes * 2)
        {
            var c = _comments[_next++];
            if (now - c.TimeMs > ShowLateMs || !ShowFixed && c.Mode != DanmakuMode.Scroll) continue;
            admitted++;
            var view = Text(c, size);
            view.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            var w = view.DesiredSize.Width;
            Live? live = c.Mode switch
            {
                DanmakuMode.Scroll => FreeScrollLane(scrollLanes, now, width) is { } lane ? new Live(c, view, w, lane, now) : null,
                DanmakuMode.Top => FreeFixedLane(_top, fixedLanes, now) is { } lane ? new Live(c, view, w, lane, now) : null,
                _ => FreeFixedLane(_bottom, fixedLanes, now) is { } lane ? new Live(c, view, w, lane, now) : null,
            };
            if (live is null) continue;
            (c.Mode switch { DanmakuMode.Scroll => _scrolling, DanmakuMode.Top => _top, _ => _bottom }).Add(live);
            Children.Add(view);
        }

        Drop(_scrolling, l => X(l, now, width) + l.Width < 0);
        Drop(_top, l => now - l.ShownAt > FixedMs);
        Drop(_bottom, l => now - l.ShownAt > FixedMs);
        foreach (var l in _scrolling) Place(l.View, X(l, now, width), l.Lane * lineHeight);
        foreach (var l in _top) Place(l.View, (width - l.Width) / 2, l.Lane * lineHeight);
        foreach (var l in _bottom) Place(l.View, (width - l.Width) / 2, height - (l.Lane + 1) * lineHeight);
    }

    private void Drop(List<Live> list, Predicate<Live> gone)
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (!gone(list[i])) continue;
            Children.Remove(list[i].View);
            list.RemoveAt(i);
        }
    }

    private static void Place(UIElement view, double x, double y)
    {
        SetLeft(view, x);
        SetTop(view, y);
    }

    /// <summary>Right edge at ShownAt, fully gone after CrossingMs.</summary>
    private double X(Live live, long now, double width) =>
        width - (double)(now - live.ShownAt) / CrossingMs * (width + live.Width);

    private int? FreeScrollLane(int lanes, long now, double width)
    {
        var gap = width * 0.03;
        for (var lane = 0; lane < lanes; lane++)
        {
            Live? tail = null;
            foreach (var l in _scrolling) if (l.Lane == lane) tail = l;
            if (tail is null || X(tail, now, width) + tail.Width < width - gap) return lane;
        }
        return null;
    }

    private static int? FreeFixedLane(List<Live> list, int lanes, long now)
    {
        for (var lane = 0; lane < lanes; lane++)
            if (!list.Exists(l => l.Lane == lane && now - l.ShownAt <= FixedMs)) return lane;
        return null;
    }

    private static TextBlock Text(DanmakuComment c, double size) => new()
    {
        Text = c.Text,
        FontSize = size,
        FontWeight = FontWeights.Bold,
        Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, (byte)(c.Color >> 16), (byte)(c.Color >> 8), (byte)c.Color)),
        IsHitTestVisible = false,
    };
}
