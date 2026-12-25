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
    public Func<Task<ImageSource?>>? Backdrop { get; init; }
    public Func<Task<ImageSource?>>? Logo { get; init; }
}

internal enum MediaCardShape { Poster, Landscape, Person, Brand }

internal sealed record MediaCard(string Key, string Title, Action Open)
{
    public string? Suffix { get; init; }
    public string? Subtitle { get; init; }
    /// <summary>On a wide card's picture: 「看到 26:16」.</summary>
    public string? Caption { get; init; }
    public double? Progress { get; init; }
    public Action? Play { get; init; }
    /// <summary>Right click.</summary>
    public Action? Menu { get; init; }
    public Func<Task<ImageSource?>>? Picture { get; init; }
    /// <summary>Shown at the top while the card is in focus.</summary>
    public HomeFeature? Feature { get; init; }
}

internal sealed record MediaRow(string Title, MediaCardShape Shape, IReadOnlyList<MediaCard> Cards);

/// <summary>
/// 首页 as the stable app draws it on Windows (lib/features/home/home_page.dart, home_hero.dart,
/// lib/ui/rows/cards.dart): the picture behind everything, up to eight titles taking turns at the
/// top with dots in the corner, and rows of cards below. A card in focus or under the pointer
/// puts its title and picture at the top. All sizes are on the 2240-wide design canvas.
/// </summary>
internal sealed class EngineHomeSurface : Grid
{
    private const double Left = ShellLayout.ContentLeft, Right = ShellLayout.SafeRight;
    private const double Bleed = 28, RowHeader = 48, ButtonsBottom = 56;
    private static readonly TimeSpan RotateEvery = TimeSpan.FromSeconds(8);

    private readonly IReadOnlyList<HomeFeature> _features;
    private readonly List<Row> _rows = [];
    private readonly Grid _design = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly ScaleTransform _scale = new();
    private readonly Image[] _pictures = [Picture(), Picture()];
    private readonly Border _shade = new() { Background = PlayerUi.Brush(ShellLayout.Background), Opacity = 0, IsHitTestVisible = false };
    private readonly ScrollViewer _scroll;
    private readonly Grid _hero = new();
    private readonly Button _heroHit;
    private readonly StackPanel _info = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false };
    private readonly Button _play;
    private readonly StackPanel _dots = new()
    {
        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(0, 0, Right, ButtonsBottom + 30),
    };
    private readonly DispatcherQueueTimer _rotate, _settle;
    private readonly bool _motion = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
    private HomeFeature? _shown, _wanted;
    private int _index, _front, _generation;
    private bool _preview, _hovered, _compact;
    private Point? _pointer;

    private sealed record Row(MediaRow Model, FrameworkElement Section, ScrollViewer Scroll, List<Card> Cards)
    {
        public int Remembered { get; set; }
        public double Height { get; set; }
    }

    private sealed record Card(MediaCard Model, Button Target, FrameworkElement Slot, Action Load);

    public EngineHomeSurface(IReadOnlyList<HomeFeature> features, IReadOnlyList<MediaRow> rows)
    {
        _features = features;
        Background = PlayerUi.Brush(ShellLayout.Background);
        _design.RenderTransform = _scale;
        Children.Add(_design);
        foreach (var picture in _pictures) _design.Children.Add(picture);
        _design.Children.Add(Shade(new(0, 0), new(1, 0), (0, 0x9907080B), (.32, 0x8007080B), (.65, 0x1F07080B), (1, 0x0007080B)));
        _design.Children.Add(Shade(new(0, 0), new(0, 1), (.4, 0x0007080B), (.66, 0xD907080B), (.82, 0xFF07080B)));
        _design.Children.Add(_shade);

        _heroHit = Bare("");
        _heroHit.HorizontalAlignment = HorizontalAlignment.Stretch;
        _heroHit.VerticalAlignment = VerticalAlignment.Stretch;
        _heroHit.Click += (_, _) => _shown?.Open();
        _play = BuildPlay();
        _hero.Children.Add(_heroHit);
        _hero.Children.Add(_info);
        _hero.Children.Add(_play);
        _hero.Children.Add(_dots);
        _hero.PointerEntered += (_, _) => { _hovered = true; Arm(); };
        _hero.PointerExited += (_, _) => { _hovered = false; Arm(); };
        foreach (var target in new[] { _heroHit, _play })
        {
            target.GotFocus += (_, _) => { if (_preview) BackToFeatures(); Arm(); };
            target.LostFocus += (_, _) => Arm();
        }

        var column = new StackPanel { Children = { _hero } };
        foreach (var row in rows.Where(r => r.Cards.Count > 0)) column.Children.Add(Build(row));
        column.Children.Add(End());
        _scroll = new ScrollViewer
        {
            Content = column, IsTabStop = false, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, BringIntoViewOnFocusChange = false,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 0, 40),
        };
        _scroll.ViewChanged += (_, _) =>
        {
            _shade.Opacity = Math.Clamp(_scroll.VerticalOffset / 500, 0, 1) * 0.45;
            LoadVisible();
            Arm();
        };
        _design.Children.Add(_scroll);

        var queue = DispatcherQueue;
        _rotate = queue.CreateTimer();
        _rotate.Interval = RotateEvery;
        _rotate.IsRepeating = false;
        _rotate.Tick += (_, _) => { if (CanRotate) SwitchTo(_index + 1); };
        _settle = queue.CreateTimer();
        _settle.Interval = TimeSpan.FromMilliseconds(220);
        _settle.IsRepeating = false;
        _settle.Tick += (_, _) => _ = Present(_wanted!);

        SizeChanged += (_, _) => Fit();
        Loaded += (_, _) => { Fit(); Arm(); };
        Unloaded += (_, _) => { _rotate.Stop(); _settle.Stop(); _generation++; };
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Arm());
        ShowDots();
        if ((features.FirstOrDefault() ?? rows.SelectMany(r => r.Cards).Select(c => c.Feature).FirstOrDefault(f => f is not null)) is { } first)
        {
            Say(first, null);
            _ = Present(first);
        }
    }

    // ---- what the shell asks for ----

    private Button HeroTarget => _play.Visibility == Visibility.Visible ? _play : _heroHit;

    public bool FocusHero(FocusState state) => HeroTarget.Focus(state);

    /// <summary>Back on the card a page was opened from.</summary>
    public bool FocusLast(FocusState state) => _last?.Focus(state) == true || FocusHero(state);

    private Button? _last;

    /// <summary>Back from further down: to the top and its button. False when already there.</summary>
    public bool BackToTop(FocusState state)
    {
        var there = _scroll.VerticalOffset < 1 && XamlRoot is { } root && FocusManager.GetFocusedElement(root) is var at &&
                    (ReferenceEquals(at, _play) || ReferenceEquals(at, _heroHit));
        if (there) return false;
        _scroll.ChangeView(null, 0, null, !_motion);
        return FocusHero(state);
    }

    /// <summary>Arrow keys: along a row, and between rows to the card last used there. False leaves the page (to the rail).</summary>
    public bool Navigate(VirtualKey key)
    {
        if (XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not Button at) return false;
        var row = _rows.FindIndex(r => r.Cards.Any(c => ReferenceEquals(c.Target, at)));
        if (row < 0 && !ReferenceEquals(at, _play) && !ReferenceEquals(at, _heroHit)) return false;
        if (key is VirtualKey.Left or VirtualKey.Right)
        {
            if (row < 0) return key == VirtualKey.Right;
            var next = _rows[row].Cards.FindIndex(c => ReferenceEquals(c.Target, at)) + (key == VirtualKey.Left ? -1 : 1);
            if (next < 0) return false;
            if (next < _rows[row].Cards.Count) _rows[row].Cards[next].Target.Focus(FocusState.Keyboard);
            return true;
        }
        if (key is not (VirtualKey.Up or VirtualKey.Down)) return false;
        var to = row + (key == VirtualKey.Up ? -1 : 1);
        if (to >= _rows.Count || to < -1) return true;
        if (to < 0)
        {
            _scroll.ChangeView(null, 0, null, !_motion);
            return FocusHero(FocusState.Keyboard);
        }
        Reveal(to);
        return _rows[to].Cards[Math.Clamp(_rows[to].Remembered, 0, _rows[to].Cards.Count - 1)].Target.Focus(FocusState.Keyboard);
    }

    /// <summary>For the CI pictures: which title is up and how many take turns.</summary>
    public string Describe => $"{_features.Count} at the top, showing {_index + 1}{(_preview ? " (a card's)" : "")}, play {_play.Visibility == Visibility.Visible}, logo {_info.Children.OfType<Image>().Any()}; rows {string.Join(", ", _rows.Select(r => $"{r.Model.Title} {r.Cards.Count}"))}";

    // ---- layout ----

    private void Fit()
    {
        if (ActualWidth < 1 || ActualHeight < 1) return;
        var k = ShellLayout.Scale(ActualWidth);
        _scale.ScaleX = _scale.ScaleY = k;
        double width = ActualWidth / k, height = ActualHeight / k;
        _design.Width = width;
        _design.Height = height;
        foreach (var picture in _pictures) (picture.Width, picture.Height) = (width, height);
        var preferred = Math.Clamp(height * 0.68, 600, 1100);
        // 继续观看 shows whole under the first screen when there is one.
        _hero.Height = _rows.FirstOrDefault() is { Model.Shape: MediaCardShape.Landscape } resume
            ? Math.Min(preferred, Math.Max(600, height - resume.Height)) : preferred;
        var compact = _hero.Height < 740;
        _info.Width = Math.Min(900, width - Left - Right);
        if (compact != _compact)
        {
            _compact = compact;
            if (_shown is { } shown) Say(shown, _info.Children.OfType<Image>().FirstOrDefault()?.Source);
        }
        LoadVisible();
    }

    private static Image Picture() => new() { Stretch = Stretch.UniformToFill, Opacity = 0, IsHitTestVisible = false };

    private static Border Shade(Point from, Point to, params (double Offset, uint Color)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = from, EndPoint = to };
        foreach (var (offset, color) in stops) brush.GradientStops.Add(new GradientStop { Offset = offset, Color = PlayerUi.Argb(color) });
        return new Border { Background = brush, IsHitTestVisible = false };
    }

    private static Button Bare(string name)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["VioraShellChromeButton"], Padding = new Thickness(0), BorderThickness = new Thickness(0),
            MinWidth = 0, MinHeight = 0, UseSystemFocusVisuals = false, Background = PlayerUi.Brush(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        if (name.Length > 0) AutomationProperties.SetName(button, name);
        return button;
    }

    // ---- the top ----

    private Button BuildPlay()
    {
        var button = Bare("播放");
        var label = PlayerUi.Text(26, bold: true);
        label.Text = "播放";
        var icon = new Border { Width = 32, Height = 32 };
        var pill = new Border
        {
            Height = 76, CornerRadius = new CornerRadius(38), BorderThickness = new Thickness(1), Padding = new Thickness(28, 0, 40, 0),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { icon, label } },
        };
        button.Content = pill;
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.VerticalAlignment = VerticalAlignment.Bottom;
        button.Margin = new Thickness(Left, 0, 0, ButtonsBottom);
        button.Visibility = Visibility.Collapsed;
        var over = false;
        void Draw()
        {
            var on = over || button.FocusState == FocusState.Keyboard;
            pill.Background = PlayerUi.Brush(on ? 0xFFFFFFFFu : 0x1FFFFFFFu);
            pill.BorderBrush = PlayerUi.Brush(on ? 0xFFFFFFFFu : 0x2EFFFFFFu);
            var ink = PlayerUi.Brush(on ? PlayerUi.Ink : 0xFFFFFFFF);
            label.Foreground = ink;
            icon.Child = PlayerIcons.Create(PlayerIcons.PlayArrow, 32, ink);
        }
        Draw();
        button.PointerEntered += (_, _) => { over = true; Draw(); };
        button.PointerExited += (_, _) => { over = false; Draw(); };
        button.GotFocus += (_, _) => Draw();
        button.LostFocus += (_, _) => Draw();
        button.Click += (_, _) => _shown?.Play?.Invoke();
        return button;
    }

    private bool CanRotate => IsLoaded && Visibility == Visibility.Visible && _motion && _features.Count > 1 && !_preview && !_hovered &&
        HeroTarget.FocusState != FocusState.Keyboard && _scroll.VerticalOffset < _hero.Height && !_settle.IsRunning;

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
        _preview = false;
        if (_features.Count > 0) Want(_features[_index]);
        ShowDots();
    }

    private void Want(HomeFeature feature)
    {
        _wanted = feature;
        _generation++;
        _settle.Stop();
        if (!ReferenceEquals(feature, _shown)) _settle.Start();
        else Arm();
    }

    /// <summary>The words change with their picture: the old pair stays until the new picture is here (or fails).</summary>
    private async Task Present(HomeFeature feature)
    {
        var generation = ++_generation;
        ImageSource? art = null, logo = null;
        var picture = Try(feature.Backdrop);
        var title = Try(feature.Logo);
        // A slow picture does not hold the words back for long.
        await Task.WhenAny(picture, Task.Delay(TimeSpan.FromSeconds(6)));
        await Task.WhenAny(title, Task.Delay(TimeSpan.FromSeconds(1.5)));
        if (generation != _generation) return;
        if (picture.IsCompleted) art = picture.Result;
        if (title.IsCompleted) logo = title.Result;
        Say(feature, logo);
        Paint(art);
        Arm();
        if (art is null && await picture is { } late && generation == _generation) Paint(late);
        if (logo is null && await title is { } lateLogo && generation == _generation) Say(feature, lateLogo);

        static async Task<ImageSource?> Try(Func<Task<ImageSource?>>? read)
        {
            if (read is null) return null;
            try { return await read(); }
            catch (Exception e) when (e is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine($"home picture: {e.GetType().Name}"); return null; }
        }
    }

    private void Paint(ImageSource? art)
    {
        var old = _pictures[_front];
        _front = 1 - _front;
        var next = _pictures[_front];
        next.Source = art;
        Fade(next, art is null ? 0 : 1);
        Fade(old, 0);
    }

    private void Fade(UIElement element, double to)
    {
        var fade = new DoubleAnimation { To = to, Duration = TimeSpan.FromMilliseconds(_motion ? 400 : 0) };
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, "Opacity");
        new Storyboard { Children = { fade } }.Begin();
    }

    private void Say(HomeFeature f, ImageSource? logo)
    {
        _shown = f;
        AutomationProperties.SetName(_heroHit, f.Title);
        var gap = _compact ? 16.0 : 22.0;
        _info.Children.Clear();
        _play.Visibility = f.Play is null ? Visibility.Collapsed : Visibility.Visible;
        _info.Margin = new Thickness(Left, 0, 0, f.Play is null ? ButtonsBottom + 20 : ButtonsBottom + 76 + 24);

        var badge = PlayerUi.Text(20);
        badge.Text = f.Badge;
        badge.CharacterSpacing = 50;
        var kind = PlayerUi.Text(20, color: 0xB8FFFFFF);
        kind.Text = f.Kind;
        kind.CharacterSpacing = 100;
        _info.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 12,
            Children =
            {
                new Border { Background = PlayerUi.Brush(0x24FFFFFF), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 4, 12, 4), Child = badge },
                kind,
            },
        });

        if (logo is not null)
            _info.Children.Add(new Image
            {
                Source = logo, Stretch = Stretch.Uniform, MaxWidth = 620, MaxHeight = _compact ? 112 : 150, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, gap, 0, 0),
            });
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
            Fact(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { PlayerIcons.Create(Star, 24, PlayerUi.Brush(Gold)), number } });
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
    private const string Star = "F1 M12 17.27 L18.18 21 L16.54 13.97 L22 9.24 L14.81 8.63 L12 2 L9.19 8.63 L2 9.24 L7.46 13.97 L5.82 21 Z";

    private void ShowDots()
    {
        _dots.Visibility = _preview || _features.Count < 2 ? Visibility.Collapsed : Visibility.Visible;
        _dots.Children.Clear();
        for (var i = 0; i < _features.Count; i++)
        {
            var index = i;
            var on = i == _index;
            var dot = Bare($"第 {i + 1} 部推荐");
            dot.IsTabStop = false;
            dot.AllowFocusOnInteraction = false;
            dot.Padding = new Thickness(5, 10, 5, 10);
            dot.Content = new Border { Width = on ? 36 : 8, Height = 8, CornerRadius = new CornerRadius(4), Background = PlayerUi.Brush(on ? 0xFFFFFFFFu : 0x59FFFFFFu) };
            dot.Click += (_, _) => SwitchTo(index);
            _dots.Children.Add(dot);
        }
    }

    // ---- rows ----

    private static (double Width, double Height, double Radius, double Gap, double Extent) Size(MediaCardShape shape) => shape switch
    {
        MediaCardShape.Landscape => (400, 225, 16, 24, 301),
        MediaCardShape.Person => (160, 160, 80, 40, 228),
        MediaCardShape.Brand => (300, 170, 16, 24, 170),
        _ => (220, 330, 16, 24, 406),
    };

    private FrameworkElement Build(MediaRow model)
    {
        var size = Size(model.Shape);
        var items = new StackPanel { Orientation = Orientation.Horizontal, Spacing = size.Gap, Margin = new Thickness(Left, Bleed, Right, Bleed) };
        var scroll = new ScrollViewer
        {
            Content = items, IsTabStop = false, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, BringIntoViewOnFocusChange = false,
            // Cards that went past the left edge do not show behind the navigation.
            Margin = new Thickness(Left - Bleed, 0, 0, 0),
        };
        items.Margin = new Thickness(Bleed, Bleed, Right, Bleed);
        var heading = PlayerUi.Text(28, bold: true, color: 0xEBFFFFFF);
        heading.Text = model.Title;
        heading.Margin = new Thickness(Left, 0, Right, 0);
        AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        var section = new StackPanel { Height = RowHeader + size.Extent + Bleed * 2 + 24, Children = { heading, scroll } };
        var row = new Row(model, section, scroll, []) { Height = RowHeader + size.Extent + Bleed * 2 + 24 };
        foreach (var card in model.Cards)
        {
            var made = Build(card, model.Shape, row, row.Cards.Count);
            row.Cards.Add(made);
            items.Children.Add(made.Slot);
        }
        scroll.ViewChanged += (_, _) => LoadVisible();
        _rows.Add(row);
        return section;
    }

    private Card Build(MediaCard model, MediaCardShape shape, Row row, int index)
    {
        var size = Size(shape);
        var picture = new Image { Stretch = shape == MediaCardShape.Brand ? Stretch.Uniform : Stretch.UniformToFill };
        var art = new Grid
        {
            Width = size.Width, Height = size.Height, CornerRadius = new CornerRadius(size.Radius),
            Background = shape == MediaCardShape.Brand ? PlayerUi.Brush(0xFFF2F2F5) : LegacyMediaPosterRail.NoCover(model.Key),
        };
        if (shape == MediaCardShape.Brand) picture.Margin = new Thickness(56, 48, 56, 48);
        art.Children.Add(picture);
        if (shape == MediaCardShape.Landscape)
        {
            art.Children.Add(Shade(new(0, 0), new(0, 1), (.5, 0), (1, 0x99000000)));
            if (model.Caption is { Length: > 0 } caption)
            {
                var words = PlayerUi.Text(18, color: 0xE0FFFFFF);
                words.Text = caption;
                words.HorizontalAlignment = HorizontalAlignment.Left;
                words.VerticalAlignment = VerticalAlignment.Bottom;
                words.Margin = new Thickness(16, 0, 0, 24);
                art.Children.Add(words);
            }
            if (model.Progress is { } progress)
                art.Children.Add(new Border
                {
                    Height = 4, CornerRadius = new CornerRadius(2), Background = PlayerUi.Brush(0x40FFFFFF), Margin = new Thickness(16, 0, 16, 12),
                    VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false,
                    Child = new Border
                    {
                        CornerRadius = new CornerRadius(2), Background = PlayerUi.Brush(0xFFFFFFFF), HorizontalAlignment = HorizontalAlignment.Left,
                        Width = 368 * Math.Clamp(progress, 0, 1),
                    },
                });
        }
        var ring = new Border { CornerRadius = new CornerRadius(size.Radius), BorderBrush = PlayerUi.Brush(0xFFFFFFFF), BorderThickness = new Thickness(2), Opacity = 0, IsHitTestVisible = false };
        art.Children.Add(ring);

        var target = Bare(model.Title);
        target.Content = art;
        target.CornerRadius = new CornerRadius(size.Radius);
        AutomationProperties.SetHelpText(target, string.Join("，", new[] { model.Suffix, model.Subtitle, model.Caption }.Where(s => !string.IsNullOrEmpty(s))));
        var grow = new ScaleTransform();
        var frame = new Grid { RenderTransform = grow, RenderTransformOrigin = new Point(.5, .5), Children = { target }, HorizontalAlignment = HorizontalAlignment.Center };
        Button? quick = null;
        if (model.Play is { } play)
        {
            // Under the pointer: ▶ plays at once; the rest of the card does what the card does.
            quick = Bare("直接播放");
            quick.IsTabStop = false;
            quick.AllowFocusOnInteraction = false;
            quick.Width = quick.Height = 48;
            quick.CornerRadius = new CornerRadius(24);
            quick.Content = new Border { CornerRadius = new CornerRadius(24), Background = PlayerUi.Brush(0xFFFFFFFF), Child = PlayerIcons.Create(PlayerIcons.PlayArrow, 32, PlayerUi.Brush(PlayerUi.Ink)) };
            quick.HorizontalAlignment = HorizontalAlignment.Right;
            quick.VerticalAlignment = shape == MediaCardShape.Landscape ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            quick.Margin = shape == MediaCardShape.Landscape ? new Thickness(0, 12, 14, 0) : new Thickness(0, 0, 12, 12);
            quick.Visibility = Visibility.Collapsed;
            quick.Click += (_, _) => play();
            frame.Children.Add(quick);
        }

        var slot = new StackPanel { Width = size.Width, Children = { frame } };
        if (shape == MediaCardShape.Person)
        {
            slot.Children.Add(Centered(model.Title, 20, 0xFFFFFFFF, 12));
            if (model.Subtitle is { Length: > 0 } role) slot.Children.Add(Centered(role, 16, PlayerUi.TextTertiary, 0));
        }
        else if (shape != MediaCardShape.Brand)
        {
            var title = PlayerUi.Text(22, color: 0xE0FFFFFF);
            title.Text = model.Title;
            title.Margin = new Thickness(0, 12, 0, 0);
            if (model.Suffix is { Length: > 0 } suffix)
                title.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "  " + suffix, Foreground = PlayerUi.Brush(PlayerUi.TextTertiary) });
            slot.Children.Add(title);
            if (model.Subtitle is { Length: > 0 } line)
            {
                var sub = PlayerUi.Text(18, color: PlayerUi.TextTertiary);
                sub.Text = line;
                sub.Margin = new Thickness(0, 4, 0, 0);
                slot.Children.Add(sub);
            }
        }

        var over = false;
        void Draw()
        {
            var on = over || target.FocusState == FocusState.Keyboard;
            ring.Opacity = on ? 1 : 0;
            if (quick is not null) quick.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            Grow(grow, on ? 1.04 : 1);
        }
        void Use()
        {
            row.Remembered = index;
            if (model.Feature is not { } feature) return;
            _preview = true;
            ShowDots();
            Want(feature);
        }
        // Only a real move counts: a page scrolling under a still pointer must not change anything.
        frame.PointerMoved += (_, e) =>
        {
            var at = e.GetCurrentPoint(null).Position;
            if (_pointer is { } last && Math.Abs(last.X - at.X) < 1 && Math.Abs(last.Y - at.Y) < 1) return;
            _pointer = at;
            if (over) return;
            over = true;
            Draw();
            if (target.FocusState == FocusState.Unfocused) target.Focus(FocusState.Pointer);
        };
        frame.PointerExited += (_, _) => { over = false; Draw(); };
        target.GotFocus += (_, _) =>
        {
            _last = target;
            Draw();
            Use();
            if (target.FocusState != FocusState.Keyboard) return;
            var left = index * (size.Width + size.Gap);
            row.Scroll.ChangeView(KeepInView(row.Scroll, left, size.Width), null, null, !_motion);
            Reveal(_rows.IndexOf(row));
        };
        target.LostFocus += (_, _) => Draw();
        target.Click += (_, _) => model.Open();
        if (model.Menu is { } menu) target.RightTapped += (_, e) => { e.Handled = true; menu(); };

        var asked = false;
        return new Card(model, target, slot, () =>
        {
            if (asked || model.Picture is null) return;
            asked = true;
            _ = Load();
        });

        async Task Load()
        {
            try { picture.Source = await model.Picture!(); }
            catch (Exception e) when (e is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine($"home card: {e.GetType().Name}"); }
        }

        static TextBlock Centered(string text, double size, uint color, double top)
        {
            var words = PlayerUi.Text(size, color: color);
            words.Text = text;
            words.TextAlignment = TextAlignment.Center;
            words.Margin = new Thickness(-10, top, -10, 0);
            return words;
        }
    }

    private void Grow(ScaleTransform transform, double to)
    {
        if (!_motion) return;
        var board = new Storyboard();
        foreach (var axis in new[] { "ScaleX", "ScaleY" })
        {
            var step = new DoubleAnimation { To = to, Duration = TimeSpan.FromMilliseconds(150), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Storyboard.SetTarget(step, transform);
            Storyboard.SetTargetProperty(step, axis);
            board.Children.Add(step);
        }
        board.Begin();
    }

    private static double? KeepInView(ScrollViewer scroll, double left, double width)
    {
        if (left < scroll.HorizontalOffset) return Math.Max(0, left);
        var past = left + width + Bleed * 2 - (scroll.HorizontalOffset + scroll.ViewportWidth);
        return past > 0 ? scroll.HorizontalOffset + past : null;
    }

    private double Top(int row) => _hero.Height + _rows.Take(row).Sum(r => r.Height);

    /// <summary>A row chosen with the keys comes to about a third of the way down.</summary>
    private void Reveal(int row)
    {
        var to = Math.Clamp(Top(row) - (_scroll.ViewportHeight - _rows[row].Height) * 0.32, 0, Math.Max(0, _scroll.ScrollableHeight));
        if (Math.Abs(to - _scroll.VerticalOffset) >= 1) _scroll.ChangeView(null, to, null, !_motion);
    }

    /// <summary>Pictures are fetched for the cards on the screen and about one screen around it.</summary>
    private void LoadVisible()
    {
        var height = _design.Height;
        if (double.IsNaN(height)) return;
        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            var top = Top(i) - _scroll.VerticalOffset;
            if (top > height + 900 || top + row.Height < -900) continue;
            var size = Size(row.Model.Shape);
            var first = (int)Math.Max(0, (row.Scroll.HorizontalOffset - 1600) / (size.Width + size.Gap));
            var last = (int)((row.Scroll.HorizontalOffset + _design.Width + 1600) / (size.Width + size.Gap));
            for (var c = first; c <= last && c < row.Cards.Count; c++) row.Cards[c].Load();
        }
    }

    /// <summary>「已经到底了」 between two lines.</summary>
    private static Grid End()
    {
        var words = PlayerUi.Text(20, color: PlayerUi.TextTertiary);
        words.Text = "已经到底了";
        words.Margin = new Thickness(20, 0, 20, 0);
        var line = new Grid { Height = 112, Padding = new Thickness(Left, 48, Right, 24) };
        for (var i = 0; i < 3; i++)
        {
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            FrameworkElement part = i == 1 ? words : new Border { Height = 1, Background = PlayerUi.Brush(0x1FFFFFFF), VerticalAlignment = VerticalAlignment.Center };
            SetColumn(part, i);
            line.Children.Add(part);
        }
        return line;
    }
}
#endif
