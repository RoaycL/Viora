#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Viora.WinUI.Mpv;
using Windows.Foundation;
using PlaybackRequest = uniffi.viora_engine.PlaybackRequest;
using VirtualKey = Windows.System.VirtualKey;

namespace Viora.WinUI;

/// <summary>What the top of 首页 says about one title.</summary>
internal sealed record HomeFeature(string Key, string Title, string Badge, string Kind, Action Open)
{
    public string? LatinTitle { get; init; }
    public int? Year { get; init; }
    public IReadOnlyList<string> Genres { get; init; } = [];
    public double? Rating { get; init; }
    public string Overview { get; init; } = "";
    /// <summary>播放; none for a TMDB title, where a click on the picture opens the detail.</summary>
    public Action? Play { get; init; }
    public (string? Backdrop, string? Primary) Artwork { get; init; }
    public Func<Task<MediaArt?>>? Backdrop { get; init; }
    public Func<Task<DecodedArt?>>? Logo { get; init; }
    public (string Server, string Item)? TrailerMovie { get; init; }
}

/// <summary>
/// 首页 as the stable app draws it on Windows (lib/features/home/home_page.dart, home_hero.dart,
/// lib/ui/rows/cards.dart): the picture behind everything, up to eight titles taking turns at the
/// top with dots in the corner, and rows of cards below. A card in focus or under the pointer
/// puts its title and picture at the top. Every row has its place from the start and fills by
/// itself. All sizes are on the 2240-wide design canvas.
/// </summary>
internal sealed class EngineHomeSurface : EngineRowsPage
{
    private const double ButtonsBottom = 56;
    private static readonly TimeSpan RotateEvery = TimeSpan.FromSeconds(8);

    private const string Top = "top";

    private readonly string[] _order;
    private readonly Dictionary<string, Grid> _places = [];
    private readonly Dictionary<string, string> _filled = [];
    private readonly Dictionary<string, Action> _deferred = [];
    internal (string Row, double Offset)? PendingAnchor { get; set; }
    private double? _initialOffset;
    internal IReadOnlyDictionary<string, string> Quality { private get; set; } = new Dictionary<string, string>();
    private Border? _heroQuality;
    private readonly string _wide;
    private IReadOnlyList<HomeFeature> _features = [];
    private Line? _placeholder;
    private bool _reserved, _featured;
    private double _width, _height;
    private readonly Grid _hero = new();
    private readonly Border _video = new() { IsHitTestVisible = false };
    private HomeTrailerPlayer? _trailer;
    internal Func<string, string, Task<PlaybackRequest?>>? TrailerRequest { private get; set; }
    private readonly Button _heroHit;
    private readonly StackPanel _info = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false };
    private DecodedArt? _logoArt;
    private readonly Image _logo = new()
    {
        Stretch = Stretch.Uniform, MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Bottom,
    };
    private readonly Button _play;
    private readonly StackPanel _dots = new()
    {
        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(0, 0, Right, ButtonsBottom + 30),
    };
    private readonly DispatcherQueueTimer _rotate, _settle, _rest, _restore;
    private CardPicture? _previewPicture;
    private HomeFeature? _pointerFeature;
    private Action? _resting;
    private HomeFeature? _shown, _wanted;
    private int _index, _generation;
    private bool _preview, _hovered, _compact, _covered;

    /// <param name="order">The rows from top to bottom, by id.</param>
    /// <param name="wide">The row (继续观看) that shows whole under the first screen when it is there.</param>
    public EngineHomeSurface(IReadOnlyList<string> order, string wide) : base(ShellLayout.ContentLeft, 0.45)
    {
        _order = [Top, .. order];
        Column.SizeChanged += (_, _) => LoadNear();
        Scroll.SizeChanged += (_, _) => LoadNear();
        _wide = wide;
        foreach (var id in _order)
        {
            var place = new Grid { Visibility = id == Top ? Visibility.Visible : Visibility.Collapsed };
            _places[id] = place;
            Column.Children.Add(place);
        }
        Column.Children.Add(End());
        Under(Glow(.75, .30, .72, 0xFF3A4766));
        Under(Glow(.18, .85, .75, 0xFF1A2233));
        OverBackdrop(_video);
        _heroHit = Bare("");
        _heroHit.HorizontalAlignment = HorizontalAlignment.Stretch;
        _heroHit.VerticalAlignment = VerticalAlignment.Stretch;
        _heroHit.Click += (_, _) => _shown?.Open();
        _play = Pill("播放", PlayerIcons.PlayArrow, () => _shown?.Play?.Invoke(), large: true);
        _play.HorizontalAlignment = HorizontalAlignment.Left;
        _play.VerticalAlignment = VerticalAlignment.Bottom;
        _play.Margin = new Thickness(Leading, 0, 0, ButtonsBottom);
        _play.Visibility = Visibility.Collapsed;
        _hero.Children.Add(_heroHit);
        _hero.Children.Add(_info);
        _hero.Children.Add(_play);
        _hero.Children.Add(_dots);
        _hero.PointerEntered += (_, e) =>
        {
            _hovered = true;
            Arm();
            if (!e.IsGenerated && !_preview && _shown is { } feature) _ = CueTrailer(feature);
        };
        _hero.PointerExited += (_, _) => { _hovered = false; StopTrailer(); Arm(); };
        foreach (var target in new[] { _heroHit, _play })
        {
            target.GotFocus += (_, _) =>
            {
                if (_preview && target.FocusState == FocusState.Keyboard) BackToFeatures();
                Arm();
                if (target.FocusState == FocusState.Keyboard && _wanted is { } feature) _ = CueTrailer(feature);
            };
            target.LostFocus += (_, _) => { StopTrailer(); Arm(); };
        }

        var queue = DispatcherQueue;
        _rotate = queue.CreateTimer();
        _rotate.Interval = RotateEvery;
        _rotate.IsRepeating = false;
        _settle = queue.CreateTimer();
        _settle.Interval = TimeSpan.FromMilliseconds(220);
        _settle.IsRepeating = false;
        _rest = queue.CreateTimer();
        _rest.Interval = TimeSpan.FromMilliseconds(800);
        _rest.IsRepeating = false;
        _restore = queue.CreateTimer();
        _restore.Interval = TimeSpan.FromSeconds(3);
        _restore.IsRepeating = false;
        void Restore(DispatcherQueueTimer sender, object args)
        {
            if (_preview && _pointerFeature is null && IsLoaded && Visibility == Visibility.Visible) BackToFeatures();
        }
        void Rotate(DispatcherQueueTimer sender, object args) { if (CanRotate) SwitchTo(_index + 1); }
        void Rest(DispatcherQueueTimer sender, object args) { if (IsLoaded && Visibility == Visibility.Visible) _resting?.Invoke(); }
        void Settle(DispatcherQueueTimer sender, object args) { if (IsLoaded && _wanted is { } feature) _ = Present(feature); }
        long visibilityToken = 0;
        Loaded += (_, _) =>
        {
            visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => VisibilityChanged());
            _rotate.Tick += Rotate;
            _rest.Tick += Rest;
            _settle.Tick += Settle;
            _restore.Tick += Restore;
            if (PendingAnchor is { } anchor)
            {
                RestoreAnchor(anchor);
                PendingAnchor = null;
            }
            VisibilityChanged();
        };
        Unloaded += (_, _) =>
        {
            UnregisterPropertyChangedCallback(VisibilityProperty, visibilityToken);
            PauseFeature();
            _rotate.Tick -= Rotate;
            _rest.Tick -= Rest;
            _settle.Tick -= Settle;
            _restore.Tick -= Restore;
        };
    }

    private void PauseFeature()
    {
        StopTrailer();
        _rotate.Stop();
        _settle.Stop();
        _rest.Stop();
        _restore.Stop();
        _pointerFeature = null;
        _previewPicture = null;
        _resting = null;
        _wanted = null;
        _generation++;
        MediaArt.SetHomeLogo(_logo, ref _logoArt, null);
    }

    private void VisibilityChanged()
    {
        if (!IsLoaded || Visibility != Visibility.Visible) { PauseFeature(); return; }
        LoadNear();
        if (_preview && _wanted is null) { BackToFeatures(); return; }
        if (_wanted is null && _shown is { } feature)
        {
            // A collapsed page released its logo. Show the title while it reloads.
            Say(feature, null);
            _ = Present(feature);
        }
        Arm();
    }

    /// <summary>A soft light behind the page while it has no picture (the stable app's resting background).</summary>
    private static Border Glow(double x, double y, double size, uint color) => new()
    {
        IsHitTestVisible = false,
        Background = new RadialGradientBrush
        {
            Center = new Point(x, y), GradientOrigin = new Point(x, y), RadiusX = size, RadiusY = size,
            GradientStops =
            {
                new GradientStop { Offset = 0, Color = PlayerUi.Brush(color).Color },
                new GradientStop { Offset = 1, Color = PlayerUi.Brush(color & 0x00FFFFFF).Color },
            },
        },
    };

    // ---- what the page shows ----

    /// <summary>The titles taking turns at the top. The one on show stays when it is still among them.</summary>
    public void Features(IReadOnlyList<HomeFeature> features)
    {
        if (features.Count == 0) return;
        var at = _features.Count > 0 ? _features[_index].Key : null;
        _features = features;
        _placeholder = null;
        _index = Math.Max(0, features.ToList().FindIndex(f => f.Key == at));
        if (_preview) return;
        var now = features[_index];
        ShowDots();
        // Present sets the initial 播放 visibility before Put chooses a focus target.
        if (_shown?.Key != now.Key || _shown.Artwork != now.Artwork || at is null) _ = Present(now);
        Feature();
    }

    /// <summary>Puts the picture's words and 播放 at the top, in place of a note.</summary>
    private void Feature()
    {
        if (_featured) return;
        _featured = true;
        var line = new Line(Top, _hero) { ToTop = true };
        line.Stops.AddRange([("play", _play), ("open", _heroHit)]);
        Put(line, _places[Top]);
        Order(_order);
    }

    /// <summary>At the top instead of a title: a heading, a line about it, and what can be done.</summary>
    public void TopNote(string title, string note, string action, Action run)
    {
        if (_features.Count > 0) return;
        var words = new StackPanel { Spacing = 20, Margin = new Thickness(Leading, 12, Right, 0), Children = { Heading(title), Note(note) } };
        var again = Pill(action, PlayerIcons.Refresh, run);
        (again.HorizontalAlignment, again.VerticalAlignment) = (HorizontalAlignment.Left, VerticalAlignment.Bottom);
        again.Margin = new Thickness(Leading, 0, 0, ButtonsBottom);
        Replace(Placed(Top, new Grid { Children = { words, again } }, [("again", again)], toTop: true));
    }

    /// <summary>The top while its titles are on their way: their places, breathing.</summary>
    public void TopWaiting()
    {
        if (_features.Count > 0) return;
        var anchor = Bare("正在加载推荐");
        anchor.Content = Block(220, 68, 34);
        var parts = new StackPanel
        {
            Width = 900, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(Leading, 0, 0, ButtonsBottom),
            Children =
            {
                Block(160, 32, below: 24), Block(560, 84, below: 24), Block(360, 26, below: 20), Block(780, 24, below: 14), Block(620, 24, below: 32),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 40, Children = { anchor, Block(170, 60, 30) } },
            },
        };
        Breathe(parts);
        Replace(Placed(Top, parts, [("wait", anchor)], toTop: true));
    }

    /// <summary>Nothing is set up yet: what Viora needs, with a button for each.</summary>
    public void Welcome(Action? addServer, Action? setTmdb)
    {
        if (_features.Count > 0) return;
        var tag = PlayerUi.Text(20);
        tag.Text = "开始使用";
        tag.CharacterSpacing = 50;
        var title = PlayerUi.Text(112, bold: true);
        title.Text = "欢迎使用 Viora";
        title.CharacterSpacing = 54;
        title.LineHeight = 112;
        title.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        title.Margin = new Thickness(0, 22, 0, 22);
        var body = PlayerUi.Text(24, color: PlayerUi.TextSecondary);
        body.Text = string.Join("\n", new[]
        {
            addServer is null ? null : "添加 Emby / Jellyfin 服务器后，这里会显示继续观看和最近入库。",
            setTmdb is null ? null : "配置 TMDB 后会显示今日趋势、正在热映等推荐，并标注你的媒体库里有没有资源。",
        }.OfType<string>());
        body.TextWrapping = TextWrapping.Wrap;
        body.LineHeight = 24 * 1.7;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 32, Margin = new Thickness(0, 40, 0, 0) };
        var stops = new List<(string, Control)>();
        void Offer(string key, string label, string icon, Action? run, bool large)
        {
            if (run is null) return;
            var pill = Pill(label, icon, run, large);
            pill.VerticalAlignment = VerticalAlignment.Center;
            buttons.Children.Add(pill);
            stops.Add((key, pill));
        }
        Offer("server", "添加服务器", PlayerIcons.Add, addServer, large: true);
        Offer("tmdb", "设置 TMDB", PlayerIcons.MovieFilterOutlined, setTmdb, large: addServer is null);
        var view = new StackPanel
        {
            Width = 980, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(Leading, 0, 0, ButtonsBottom),
            Children =
            {
                new Border { Background = PlayerUi.Brush(0x24FFFFFF), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Left, Child = tag },
                title, body, buttons,
            },
        };
        Replace(Placed(Top, view, stops, toTop: true));
    }

    private void Replace(Line top)
    {
        _placeholder = top;
        if (_preview) return;
        Put(top, _places[Top]);
        Order(_order);
    }

    /// <summary>A row of cards; without any the row goes away.</summary>
    public void Row(string id, MediaRow row, Action? retry = null)
    {
        if (row.Cards.Count == 0) { Without(id); return; }
        // The same cards again (a refresh that changed nothing) stay as they are; only the heading may differ.
        var drawn = string.Join("\n", row.Cards.Select(c => $"{c.Key} {c.Title} {c.Suffix} {c.Subtitle} {c.Caption} {c.Progress} {c.Feature?.Artwork}"));
        if (_filled.GetValueOrDefault(id) != drawn)
        {
            var line = Cards(id, row);
            if (TrailerRequest is not null && line.Scroll is { } rowScroll)
                rowScroll.ViewChanged += (_, _) => StopTrailer();
            for (var i = 0; i < line.Stops.Count; i++)
            {
                var (key, target) = line.Stops[i];
                if (Quality.TryGetValue(key, out var label)) CardQuality(target, label);
                if (TrailerRequest is null || row.Cards[i].Feature is not { TrailerMovie: not null } feature) continue;
                target.GotFocus += (_, _) =>
                {
                    if (target.FocusState is FocusState.Keyboard or FocusState.Pointer) _ = CueTrailer(feature);
                };
                target.LostFocus += (_, _) => StopTrailer();
                // The play shortcut floats over the poster; both belong to one hover target.
                if (target.Parent is FrameworkElement frame)
                {
                    // Returning to a poster that still owns pointer focus does not raise GotFocus.
                    frame.PointerEntered += (_, e) =>
                    {
                        if (!e.IsGenerated && target.FocusState == FocusState.Pointer) _ = CueTrailer(feature);
                    };
                    frame.PointerExited += (_, _) => { if (target.FocusState == FocusState.Pointer) StopTrailer(); };
                }
            }
            _headings[id] = (TextBlock)((StackPanel)line.View).Children[0];
            Fill(id, line, drawn);
        }
        _headings[id].Text = row.Title;
        _counts[id] = $"{row.Title} {row.Cards.Count}";
        const string retryKey = "home:retry";
        var place = _places[id];
        if (place.Children.Count <= 1 && retry is null) return;
        if (CardRows.FirstOrDefault(r => r.Id == id) is not { } active) return;
        if (place.Children.Count > 1)
        {
            var old = (Button)place.Children[1];
            active.HeaderAction = null;
            active.Stops.RemoveAll(stop => ReferenceEquals(stop.Target, old));
            if (active.Remembered == retryKey) active.Remembered = null;
            if (old.FocusState != FocusState.Unfocused) active.Entry()?.Focus(FocusState.Programmatic);
            place.Children.RemoveAt(1);
        }
        if (retry is not null)
        {
            var button = Chip("重试未更新的库", false, retry);
            button.Margin = new Thickness(0, 0, Right, 0);
            button.HorizontalAlignment = HorizontalAlignment.Right;
            button.VerticalAlignment = VerticalAlignment.Top;
            active.Stops.Add((retryKey, button));
            active.HeaderAction = button;
            Follow(active, retryKey, button);
            place.Children.Add(button);
        }
    }

    // Preserve the real row height so a jump past several rows never fetches
    // their metadata and doesn't move the destination as responses arrive.
    public void WhenNear(string id, Action load)
    {
        _deferred[id] = load;
        DispatcherQueue.TryEnqueue(LoadNear);
    }

    public (string Row, double Offset)? ReadAnchor()
    {
        if (PendingAnchor is not null) return PendingAnchor;
        if (Scroll.VerticalOffset < 1 || Column.XamlRoot is not { } root) return null;
        foreach (var id in _order)
        {
            var place = _places[id];
            if (place.Visibility != Visibility.Visible || !ReferenceEquals(place.XamlRoot, root)) continue;
            var offset = Scroll.VerticalOffset - place.TransformToVisual(Column).TransformPoint(new Point()).Y;
            if (offset < place.ActualHeight) return (id, offset);
        }
        return null;
    }

    private void RestoreAnchor((string Row, double Offset) anchor)
    {
        var place = _places[anchor.Row];
        if (place.Visibility != Visibility.Visible || Column.XamlRoot is not { } root || !ReferenceEquals(place.XamlRoot, root)) return;
        Scroll.UpdateLayout();
        var y = place.TransformToVisual(Column).TransformPoint(new Point()).Y + anchor.Offset;
        _initialOffset = Math.Clamp(y, 0, Scroll.ScrollableHeight);
        if (!Scroll.ChangeView(null, _initialOffset, null, true)) _initialOffset = null;
    }

    private void LoadNear()
    {
        if (PendingAnchor is not null || _deferred.Count == 0 || !IsLoaded || _covered || Visibility != Visibility.Visible ||
            _height <= 0 || Column.XamlRoot is not { } root) return;
        foreach (var id in _deferred.Keys.ToArray())
        {
            var place = _places[id];
            if (place.ActualHeight <= 0 || !ReferenceEquals(place.XamlRoot, root)) continue;
            var y = place.TransformToVisual(Column).TransformPoint(new Point()).Y - (_initialOffset ?? Scroll.VerticalOffset);
            if (y <= _height + 480 && y + place.ActualHeight >= -480 && _deferred.Remove(id, out var run)) run();
        }
    }

    // Patch just the chip. Rebuilding a row here would discard the current
    // pointer/focus target, reset its images and start another preload.
    internal void QualityChanged(string key)
    {
        var label = Quality.GetValueOrDefault(key);
        foreach (var row in CardRows)
            foreach (var (id, target) in row.Stops)
                if (id == key) CardQuality(target, label);
        if (_shown?.Key == key && _heroQuality is { } badge) SetQuality(badge, label);
    }

    private static void CardQuality(Control target, string? label)
    {
        if (target is not Button { Content: Grid picture }) return;
        var badge = picture.Children.OfType<Border>().FirstOrDefault(b => b.Tag is "HomeQuality");
        if (badge is null)
        {
            if (label is null) return;
            badge = QualityBadge();
            badge.HorizontalAlignment = HorizontalAlignment.Left;
            badge.VerticalAlignment = VerticalAlignment.Top;
            badge.Margin = new Thickness(12, 12, 0, 0);
            picture.Children.Add(badge);
        }
        SetQuality(badge, label);
    }

    private static Border QualityBadge() => new()
    {
        Tag = "HomeQuality", IsHitTestVisible = false, Child = PlayerUi.Text(16, bold: true),
        Background = PlayerUi.Brush(0xCC101216), CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 4, 10, 4), VerticalAlignment = VerticalAlignment.Center,
    };

    private static void SetQuality(Border badge, string? label)
    {
        ((TextBlock)badge.Child).Text = label ?? "";
        badge.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>A row on its way: the places of its cards, breathing.</summary>
    public void Waiting(string id, string title, MediaCardShape shape)
    {
        if (_filled.GetValueOrDefault(id) == "waiting") return;
        var (width, height, radius, gap, _) = Size(shape);
        var round = shape == MediaCardShape.Person;
        var items = new StackPanel { Orientation = Orientation.Horizontal, Spacing = gap };
        var anchor = Bare($"{title}，正在加载");
        for (var x = 0.0; x < 2240 - Leading + width; x += width + gap)
        {
            var picture = Block(width, height, radius);
            var column = new StackPanel { Spacing = 14 };
            if (x == 0) { anchor.Content = picture; column.Children.Add(anchor); }
            else column.Children.Add(picture);
            var words = Block(width * (round ? .7 : .75), 20, 6);
            if (round) words.HorizontalAlignment = HorizontalAlignment.Center;
            column.Children.Add(words);
            items.Children.Add(column);
        }
        Breathe(items);
        var status = PlayerUi.Text(20, color: PlayerUi.TextTertiary);
        status.Text = "加载中…";
        status.VerticalAlignment = VerticalAlignment.Bottom;
        var view = new StackPanel
        {
            Height = HeightOf(shape), Spacing = 20, Padding = new Thickness(Leading, 0, 0, 0),
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { Heading(title), status } },
                // Cards past the right edge are cut, not squeezed.
                new ScrollViewer
                {
                    Content = items, IsTabStop = false, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                    VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, BringIntoViewOnFocusChange = false,
                },
            },
        };
        Fill(id, Placed(id, view, [("wait", anchor)]), "waiting");
    }

    /// <summary>A row with nothing to show: why, and what can be done.</summary>
    public void Missing(string id, string title, MediaCardShape shape, string note, string action, Action run)
    {
        var again = Pill(action, PlayerIcons.Refresh, run);
        again.HorizontalAlignment = HorizontalAlignment.Left;
        again.Margin = new Thickness(0, 6, 0, 0);
        var view = new StackPanel
        {
            Height = HeightOf(shape), Spacing = 20, Padding = new Thickness(Leading, 12, Right, 0),
            Children = { Heading(title), Note(note), again },
        };
        Fill(id, Placed(id, view, [("again", again)]), "missing " + note);
    }

    public void Without(string id)
    {
        if (!_filled.Remove(id)) return;
        _counts.Remove(id);
        RemoveRow(id, _places[id]);
        _places[id].Visibility = Visibility.Collapsed;
        Reserve();
    }

    /// <summary>The row shows cards (not places or a note).</summary>
    public bool Has(string id) => _counts.ContainsKey(id);

    private void Fill(string id, Line line, string drawn)
    {
        var place = _places[id];
        place.Margin = new Thickness(0, 0, 0, 24);
        place.Visibility = Visibility.Visible;
        _filled[id] = drawn;
        _counts.Remove(id);
        Put(line, place);
        Order(_order);
        Reserve();
    }

    private void Reserve()
    {
        var reserved = _filled.ContainsKey(_wide);
        if (reserved == _reserved) return;
        _reserved = reserved;
        if (_height > 0) Fit(_width, _height);
    }

    private static TextBlock Heading(string title)
    {
        var words = PlayerUi.Text(28, bold: true, color: 0xEBFFFFFF);
        words.Text = title;
        AutomationProperties.SetHeadingLevel(words, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        return words;
    }

    private static TextBlock Note(string text)
    {
        var words = PlayerUi.Text(22, color: PlayerUi.TextSecondary);
        words.Text = text;
        words.TextWrapping = TextWrapping.Wrap;
        return words;
    }

    private static Border Block(double width, double height, double radius = 10, double below = 0) => new()
    {
        Width = width, Height = height, CornerRadius = new CornerRadius(radius), Background = PlayerUi.Brush(0x1FFFFFFF),
        HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, below),
    };

    private void Breathe(FrameworkElement view)
    {
        if (!Motion) { view.Opacity = .6; return; }
        var fade = new DoubleAnimation
        {
            From = .45, To = 1, Duration = TimeSpan.FromMilliseconds(1100), AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(fade, view);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var board = new Storyboard { Children = { fade } };
        view.Loaded += (_, _) => board.Begin();
        view.Unloaded += (_, _) => board.Stop();
    }

    private Button HeroTarget => _play.Visibility == Visibility.Visible ? _play : _heroHit;
    private readonly Dictionary<string, string> _counts = [];
    private readonly Dictionary<string, TextBlock> _headings = [];

    /// <summary>For the CI pictures: which title is up and how many take turns.</summary>
    public string Describe => $"{_features.Count} at the top, showing {_index + 1}{(_preview ? " (a card's)" : "")}, play {_play.Visibility == Visibility.Visible}, logo {_info.Children.OfType<Image>().Any()}; rows {string.Join(", ", _order.Where(_counts.ContainsKey).Select(id => _counts[id]))}";

    protected override void Scrolled()
    {
        _initialOffset = null;
        LoadNear();
        StopTrailer();
        Arm();
    }

    protected override void Used(MediaCard card, CardPicture? picture, bool pointer)
    {
        StopTrailer();
        _rest.Stop();
        _resting = card.Rest;
        if (_resting is not null) _rest.Start();
        if (card.Feature is not { } feature) return;
        _restore.Stop();
        _pointerFeature = pointer ? feature : null;
        _previewPicture = picture;
        _preview = true;
        ShowDots();
        Want(feature);
        Feature();
    }

    protected override void PointerLeftCard(MediaCard card)
    {
        if (_pointerFeature is null || !ReferenceEquals(_pointerFeature, card.Feature)) return;
        _pointerFeature = null;
        _rest.Stop();
        _resting = null;
        StopTrailer();
        _restore.Start();
    }

    // Only focus or direct hover arms a preview. Neither rotation nor a late image may arm one.
    private async Task CueTrailer(HomeFeature feature)
    {
        if (_trailer is not null || TrailerRequest is not { } resolve || feature.TrailerMovie is not { } movie ||
            _covered || !IsLoaded || Visibility != Visibility.Visible || Scroll.VerticalOffset >= _places[Top].Height) return;
        var trailer = _trailer = new HomeTrailerPlayer(_video);
        await trailer.Play(() => ReferenceEquals(_shown, feature) && ReferenceEquals(_wanted, feature) &&
            XamlRoot is { IsHostVisible: true } ? resolve(movie.Server, movie.Item) : Task.FromResult<PlaybackRequest?>(null));
        if (ReferenceEquals(trailer, _trailer)) _trailer = null;
    }

    internal void StopTrailer()
    {
        var trailer = _trailer;
        _trailer = null;
        trailer?.Dispose();
    }

    protected override void Fit(double width, double height)
    {
        (_width, _height) = (width, height);
        var preferred = Math.Clamp(height * 0.68, 600, 1100);
        var top = _reserved ? Math.Min(preferred, Math.Max(600, height - HeightOf(MediaCardShape.Landscape) - 24)) : preferred;
        _places[Top].Height = top;
        var compact = top < 740;
        _info.Width = Math.Clamp(width - Leading - Right, 0, 900);
        if (compact == _compact) return;
        _compact = compact;
        if (_shown is { } shown) Say(shown, _logoArt);
    }

    // ---- the top ----

    // A hidden window and an overlaid player both leave the home page loaded.
    internal void SetCovered(bool covered)
    {
        if (_covered == covered) return;
        _covered = covered;
        if (!covered) LoadNear();
        if (covered) StopTrailer();
        Arm();
    }

    private bool CanRotate => !_covered && IsLoaded && Visibility == Visibility.Visible && Motion && _features.Count > 1 && !_preview && !_hovered &&
        HeroTarget.FocusState != FocusState.Keyboard && Scroll.VerticalOffset < _places[Top].Height && !_settle.IsRunning;

    private void Arm()
    {
        _rotate.Stop();
        if (CanRotate) _rotate.Start();
    }

    private void SwitchTo(int index)
    {
        if (_features.Count < 2) return;
        _index = (index % _features.Count + _features.Count) % _features.Count;
        _preview = false;
        Want(_features[_index]);
        ShowDots();
    }

    private void BackToFeatures()
    {
        _restore.Stop();
        _rest.Stop();
        _resting = null;
        _pointerFeature = null;
        _previewPicture = null;
        _preview = false;
        ShowDots();
        if (_features.Count > 0)
        {
            // The pointer has already been away for three seconds. Don't debounce it again.
            _ = Present(_features[_index]);
            return;
        }
        // Recommendations may still be loading or unavailable.
        PauseFeature();
        _featured = false;
        _shown = null;
        Paint(null);
        if (_placeholder is { } top) Replace(top);
    }

    private void Want(HomeFeature feature)
    {
        if (ReferenceEquals(feature, _wanted)) return;
        StopTrailer();
        if (_shown is null)
        {
            _ = Present(feature);
            return;
        }
        _wanted = feature;
        _generation++;
        _settle.Stop();
        _settle.Start();
    }

    /// <summary>Switch title and backdrop together. A slow image can fill its own place later.</summary>
    private async Task Present(HomeFeature feature)
    {
        if (!ReferenceEquals(feature, _wanted)) StopTrailer();
        _settle.Stop();
        if (!IsLoaded || Visibility != Visibility.Visible)
        {
            PauseFeature();
            Say(feature, null);
            return;
        }
        _wanted = feature;
        var generation = ++_generation;
        if (_shown is null) Say(feature, null);
        var picture = Try(feature.Backdrop);
        var title = Try(feature.Logo);
        if (!picture.IsCompleted) await Task.WhenAny(picture, Task.Delay(_settle.Interval));
        if (generation != _generation)
        {
            (await title)?.Dispose();
            return;
        }
        var art = picture.IsCompletedSuccessfully ? picture.Result : null;
        var logo = title.IsCompletedSuccessfully ? title.Result : null;
        if (!ReferenceEquals(feature, _shown) || logo is not null) Say(feature, logo);
        var fallback = _previewPicture?.Current;
        Paint(art, fallback);
        Arm();
        await Task.WhenAll(Fill(picture, art, image => Paint(image, fallback)), Fill(title, logo, image => Say(feature, image)));

        async Task Fill<T>(Task<T?> pending, T? shown, Action<T> apply) where T : class
        {
            if (shown is not null || await pending is not { } late) return;
            if (generation == _generation) apply(late);
            else if (late is DecodedArt image) image.Dispose();
        }

        static async Task<T?> Try<T>(Func<Task<T?>>? read) where T : class
        {
            if (read is null) return null;
            try { return await read(); }
            catch (Exception e) when (e is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine($"home picture: {e.GetType().Name}"); return null; }
        }
    }

    private void Say(HomeFeature f, DecodedArt? logo)
    {
        _shown = f;
        AutomationProperties.SetName(_heroHit, f.Title);
        _heroHit.IsTabStop = f.Play is null; // the keys go to 播放 when there is one
        var gap = _compact ? 16.0 : 22.0;
        MediaArt.SetHomeLogo(_logo, ref _logoArt, logo);
        _info.Children.Clear();
        _play.Visibility = f.Play is null ? Visibility.Collapsed : Visibility.Visible;
        _info.Margin = new Thickness(Leading, 0, 0, f.Play is null ? ButtonsBottom + 20 : ButtonsBottom + 76 + 24);

        var badge = PlayerUi.Text(20);
        badge.Text = f.Badge;
        badge.CharacterSpacing = 50;
        var kind = PlayerUi.Text(20, color: 0xB8FFFFFF);
        kind.Text = f.Kind;
        kind.CharacterSpacing = 100;
        var quality = _heroQuality = QualityBadge();
        SetQuality(quality, Quality.GetValueOrDefault(f.Key));
        _info.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 12,
            Children =
            {
                new Border { Background = PlayerUi.Brush(0x24FFFFFF), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 4, 12, 4), Child = badge },
                quality, kind,
            },
        });

        if (logo is not null)
        {
            _logo.MaxHeight = _compact ? 112 : 150;
            _logo.Margin = new Thickness(0, gap, 0, 0);
            _info.Children.Add(_logo);
        }
        else
        {
            double size = _compact ? f.Title.Length > 8 ? 56 : 76 : f.Title.Length > 8 ? 72 : 100;
            var title = PlayerUi.Text(size, bold: true);
            title.Text = f.Title;
            title.TextWrapping = TextWrapping.Wrap;
            title.MaxLines = 2;
            title.LineHeight = size * 1.1;
            title.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            title.CharacterSpacing = (int)(2000 / size);
            title.VerticalAlignment = VerticalAlignment.Bottom;
            _info.Children.Add(new Border
            {
                MaxWidth = 760, MinHeight = _compact ? 76 : 100, HorizontalAlignment = HorizontalAlignment.Left, Child = title,
                Margin = new Thickness(0, gap, 0, 0),
            });
        }
        if (f.LatinTitle is { Length: > 0 } latin && latin != f.Title)
        {
            var other = PlayerUi.Text(22, color: 0xB8FFFFFF);
            other.Text = latin;
            other.CharacterSpacing = 180;
            other.Margin = new Thickness(4, 6, 0, 0);
            _info.Children.Add(other);
        }

        var facts = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, gap, 0, 0) };
        void Fact(UIElement part)
        {
            if (facts.Children.Count > 0)
            {
                var dot = PlayerUi.Text(22, color: 0x66FFFFFF);
                dot.Text = "•";
                dot.Margin = new Thickness(14, 0, 14, 0);
                facts.Children.Add(dot);
            }
            facts.Children.Add(part);
        }
        TextBlock Words(string text)
        {
            var words = PlayerUi.Text(22, color: 0xD1FFFFFF);
            words.Text = text;
            return words;
        }
        if (f.Year is { } year) Fact(Words($"{year}"));
        if (f.Genres.Count > 0) Fact(Words(string.Join(" / ", f.Genres.Take(3))));
        if (f.Rating is { } rating)
        {
            var number = PlayerUi.Text(22, bold: true, color: Gold, tabular: true);
            number.Text = rating.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            Fact(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { PlayerIcons.Create(PlayerIcons.Star, 24, PlayerUi.Brush(Gold)), number } });
        }
        _info.Children.Add(facts);

        var body = PlayerUi.Text(_compact ? 22 : 24, color: PlayerUi.TextSecondary);
        body.Text = f.Overview;
        body.Width = 780;
        body.HorizontalAlignment = HorizontalAlignment.Left;
        body.TextWrapping = TextWrapping.Wrap;
        body.MaxLines = 2;
        body.LineHeight = body.FontSize * 1.6;
        body.Margin = new Thickness(0, gap, 0, 0);
        _info.Children.Add(body);
    }

    private const uint Gold = 0xFFFFD27A;

    private void ShowDots()
    {
        _dots.Visibility = _preview || _features.Count < 2 ? Visibility.Collapsed : Visibility.Visible;
        if (_dots.Visibility == Visibility.Collapsed) return;
        while (_dots.Children.Count > _features.Count) _dots.Children.RemoveAt(_dots.Children.Count - 1);
        // The click target stays the same as the carousel advances.
        while (_dots.Children.Count < _features.Count)
        {
            var index = _dots.Children.Count;
            var dot = Bare($"第 {index + 1} 部推荐");
            dot.IsTabStop = false;
            dot.AllowFocusOnInteraction = false;
            dot.Padding = new Thickness(5, 10, 5, 10);
            dot.Content = new Border { Height = 8, CornerRadius = new CornerRadius(4) };
            dot.Click += (_, _) => SwitchTo(index);
            _dots.Children.Add(dot);
        }
        for (var i = 0; i < _dots.Children.Count; i++)
        {
            var pill = (Border)((Button)_dots.Children[i]).Content;
            var width = i == _index ? 36 : 8;
            if (pill.Width == width) continue;
            pill.Width = width;
            pill.Background = PlayerUi.Brush(i == _index ? 0xFFFFFFFFu : 0x59FFFFFFu);
        }
    }
}
#endif
