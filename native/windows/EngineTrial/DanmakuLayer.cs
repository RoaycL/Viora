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

    private sealed record Live(DanmakuComment Comment, FrameworkElement View, double Width, int Lane, long ShownAt);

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
    public double AvailableHeight { get; set; } = 1;
    /// <summary>How long one comment takes to cross the picture.</summary>
    public long CrossingMs { get; set; } = 9_000;

    /// <summary>The ones that hold still at the top and the bottom.</summary>
    public bool ShowFixed { get; set; } = true;

    public DanmakuLayer()
    {
        IsHitTestVisible = false;
        Opacity = 0.85;
        Loaded += (_, _) => UpdateRendering();
        Unloaded += (_, _) => CompositionTarget.Rendering -= OnFrame;
    }

    private void UpdateRendering()
    {
        CompositionTarget.Rendering -= OnFrame;
        if (IsLoaded && _comments.Length > 0) CompositionTarget.Rendering += OnFrame;
    }

    public DanmakuComment[] Comments
    {
        get => _comments;
        set
        {
            _comments = value;
            Reset(long.MinValue);
            UpdateRendering();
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
        var usable = height * AvailableHeight;
        var scrollLanes = (int)(Math.Min(height * Area, usable) / lineHeight);
        var fixedLanes = Math.Min(scrollLanes, Math.Max(1, (int)(height * 0.25 / lineHeight)));
        if (scrollLanes < 1)
        {
            if (Children.Count > 0) Reset(now);
            return;
        }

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

        RemoveExpired(_scrolling, l => l.Lane >= scrollLanes || X(l, now, width) + l.Width < 0);
        RemoveExpired(_top, l => l.Lane >= fixedLanes || now - l.ShownAt > FixedMs);
        RemoveExpired(_bottom, l => l.Lane >= fixedLanes || now - l.ShownAt > FixedMs);
        foreach (var l in _scrolling) Place(l.View, X(l, now, width), l.Lane * lineHeight);
        foreach (var l in _top) Place(l.View, (width - l.Width) / 2, l.Lane * lineHeight);
        foreach (var l in _bottom) Place(l.View, (width - l.Width) / 2, usable - (l.Lane + 1) * lineHeight);
    }

    private void RemoveExpired(List<Live> list, Predicate<Live> gone)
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

    /// <summary>The words over a thin dark edge (a light one for dark words), so that they read on any picture.</summary>
    private static Grid Text(DanmakuComment c, double size)
    {
        double r = (byte)(c.Color >> 16), g = (byte)(c.Color >> 8), b = (byte)c.Color;
        var edge = new SolidColorBrush(Linear(r) * 0.2126 + Linear(g) * 0.7152 + Linear(b) * 0.0722 < 0.12 ? ColorHelper.FromArgb(0xBF, 255, 255, 255) : ColorHelper.FromArgb(0xBF, 0, 0, 0));
        // XAML has no outlined text: four copies, half the stable app's stroke away from the words.
        var off = Math.Clamp(size / 11, 2, 5) / 2;
        var view = new Grid { IsHitTestVisible = false };
        foreach (var (x, y) in new[] { (-off, -off), (off, -off), (-off, off), (off, off) }) view.Children.Add(Words(edge, x, y));
        view.Children.Add(Words(new SolidColorBrush(ColorHelper.FromArgb(255, (byte)r, (byte)g, (byte)b)), 0, 0));
        return view;

        TextBlock Words(Brush ink, double x, double y) => new()
        {
            Text = c.Text, FontSize = size, FontWeight = FontWeights.SemiBold, Foreground = ink,
            RenderTransform = new TranslateTransform { X = x, Y = y },
        };

        static double Linear(double channel) => channel / 255 is var v && v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }
}
