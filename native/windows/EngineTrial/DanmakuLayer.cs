// Draws one episode's danmaku over the video, following the player's clock, with
// the same rules as the TV app's DanmakuView: scrolling comments take the first
// free lane in the top half (dropped when every lane is busy), top and bottom ones
// hold still for 4 s, a comment more than 1 s late after a seek is skipped. The
// engine already filtered them.
using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using uniffi.viora_engine;
using Viora.WinUI.Mpv;

namespace Viora.WinUI.EngineTrial;

internal sealed class DanmakuLayer : Canvas
{
    private const long FixedMs = 4_000;
    private const long ShowLateMs = 1_000;

    private sealed record Live(FrameworkElement View, double Width, int Lane, long ShownAt)
    {
        public RectangleGeometry? Clip;
    }

    private readonly List<Live> _scrolling = [];
    private readonly List<Live> _top = [];
    private readonly List<Live> _bottom = [];
    private DanmakuComment[] _comments = [];
    private readonly TextBlock _measure = new() { FontWeight = FontWeights.SemiBold };
    private Live?[] _scrollTail = [], _topTail = [], _bottomTail = [];
    private double _lastSize;
    private long _lastCrossing;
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
    public PersonMask? PersonMask { get; set; }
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
        Array.Clear(_scrollTail);
        Array.Clear(_topTail);
        Array.Clear(_bottomTail);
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
        if (Visibility != Visibility.Visible || raw is null || _comments.Length == 0 || width <= 0 || height <= 0)
        {
            if (Children.Count > 0) Reset(long.MinValue);
            return;
        }
        var now = raw.Value - ShiftMs;
        var size = FontSize * width / DesignWidth;
        if (_last == long.MinValue || size != _lastSize || CrossingMs != _lastCrossing || now < _last - 500 || now > _last + 2_000)
        {
            if (_last != long.MinValue) PersonMask?.Clear();
            Reset(now);
        }
        _last = now;
        _lastCrossing = CrossingMs;
        _lastSize = size;
        var lineHeight = size * 1.35;
        var usable = height * AvailableHeight;
        var scrollLanes = (int)(Math.Min(height * Area, usable) / lineHeight);
        var fixedLanes = Math.Min(scrollLanes, Math.Max(1, (int)(height * 0.25 / lineHeight)));
        if (scrollLanes < 1)
        {
            if (Children.Count > 0) Reset(now);
            return;
        }

        // Use one immutable detection for the whole composition pass. Its
        // coordinates include the bars and use the full video panel height.
        var frame = PersonMask?.Current;
        if (PersonMask is not null && frame is null)
        {
            // Retire comments already in central lanes as well as limiting
            // new ones. Clearing their old clip would expose them over faces.
            scrollLanes = PersonMaskGrid.EdgeLanes(scrollLanes, height, lineHeight);
            fixedLanes = Math.Min(scrollLanes, fixedLanes);
        }
        ulong Blocked(double y) => frame is { Occupied: true } ? frame.Blocked(y, lineHeight, height) : 0;
        if (_scrollTail.Length < scrollLanes) Array.Resize(ref _scrollTail, scrollLanes);
        if (_topTail.Length < fixedLanes)
        {
            Array.Resize(ref _topTail, fixedLanes);
            Array.Resize(ref _bottomTail, fixedLanes);
        }
        RemoveExpired(_scrolling, _scrollTail, scrollLanes, now, CrossingMs);
        RemoveExpired(_top, _topTail, fixedLanes, now, FixedMs);
        RemoveExpired(_bottom, _bottomTail, fixedLanes, now, FixedMs);

        if (_next < _comments.Length && now - _comments[_next].TimeMs > ShowLateMs)
            _next = FirstAtOrAfter(now - ShowLateMs);
        var considered = 0;
        while (_next < _comments.Length && _comments[_next].TimeMs <= now && considered++ < scrollLanes * 2)
        {
            var c = _comments[_next++];
            if (!ShowFixed && c.Mode != DanmakuMode.Scroll) continue;
            var (list, tails) = c.Mode switch
            {
                DanmakuMode.Scroll => (_scrolling, _scrollTail),
                DanmakuMode.Top => (_top, _topTail),
                _ => (_bottom, _bottomTail),
            };
            // A saturated lane rejects the comment before measurement. Build
            // the outlined visual only after admission.
            double w = -1;
            if (FreeLane(tails, c.Text, ref w) is not { } lane) continue;
            var live = new Live(Text(c, size), w, lane, now);
            tails[lane] = live;
            list.Add(live);
            Children.Add(live.View);
        }

        foreach (var l in _scrolling) Place(l, X(l, now, width), l.Lane * lineHeight);
        foreach (var l in _top) Place(l, (width - l.Width) / 2, l.Lane * lineHeight);
        foreach (var l in _bottom) Place(l, (width - l.Width) / 2, usable - (l.Lane + 1) * lineHeight);

        int? FreeLane(Live?[] tails, string text, ref double textWidth)
        {
            bool scroll = tails == _scrollTail;
            int? best = null;
            int fewest = 64;
            int available = scroll ? scrollLanes : fixedLanes;
            for (var lane = 0; lane < available; lane++)
            {
                var tail = tails[lane];
                if (tail is not null && (!scroll ||
                    !DanmakuLayout.CanFollow(width, tail.Width, 0, now - tail.ShownAt, CrossingMs))) continue;
                if (textWidth < 0)
                {
                    _measure.Text = text;
                    _measure.FontSize = size;
                    _measure.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                    textWidth = _measure.DesiredSize.Width;
                }
                if (tail is not null && textWidth > tail.Width &&
                    !DanmakuLayout.CanFollow(width, tail.Width, textWidth, now - tail.ShownAt, CrossingMs)) continue;
                var blocked = Blocked(tails == _bottomTail ? usable - (lane + 1) * lineHeight : lane * lineHeight);
                if (blocked == 0) return lane;
                if (!scroll)
                {
                    if (PersonMaskGrid.Clip(blocked, (width - textWidth) / 2, textWidth, width).Width == textWidth)
                        return lane;
                    continue;
                }
                int count = BitOperations.PopCount(blocked);
                if (count < fewest) (best, fewest) = (lane, count);
            }
            return best;
        }

        void Place(Live live, double x, double y)
        {
            SetLeft(live.View, x);
            SetTop(live.View, y);
            var (left, span) = PersonMaskGrid.Clip(Blocked(y), x, live.Width, width);
            if (span >= live.Width)
            {
                if (live.Clip != null) live.View.Clip = live.Clip = null;
                return;
            }
            var rect = new Windows.Foundation.Rect(left, -4, span, lineHeight + 8);
            if (live.Clip == null) live.View.Clip = live.Clip = new RectangleGeometry { Rect = rect };
            else if (live.Clip.Rect != rect) live.Clip.Rect = rect;
        }
    }

    private void RemoveExpired(List<Live> list, Live?[] tails, int lanes, long now, long lifetime)
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var live = list[i];
            if (live.Lane < lanes && now - live.ShownAt < lifetime) continue;
            if (ReferenceEquals(tails[live.Lane], live)) tails[live.Lane] = null;
            Children.Remove(list[i].View);
            list.RemoveAt(i);
        }
    }

    /// <summary>Right edge at ShownAt, fully gone after CrossingMs.</summary>
    private double X(Live live, long now, double width) =>
        width - (double)(now - live.ShownAt) / CrossingMs * (width + live.Width);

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
