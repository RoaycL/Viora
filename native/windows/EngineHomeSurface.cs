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

/// <summary>
/// 首页 as the stable app draws it on Windows (lib/features/home/home_page.dart, home_hero.dart,
/// lib/ui/rows/cards.dart): the picture behind everything, up to eight titles taking turns at the
/// top with dots in the corner, and rows of cards below. A card in focus or under the pointer
/// puts its title and picture at the top. All sizes are on the 2240-wide design canvas.
/// </summary>
internal sealed class EngineHomeSurface : EngineRowsPage
{
    private const double ButtonsBottom = 56;
    private static readonly TimeSpan RotateEvery = TimeSpan.FromSeconds(8);

    private readonly IReadOnlyList<HomeFeature> _features;
    private readonly double _resumeHeight;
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
    private HomeFeature? _shown, _wanted;
    private int _index, _generation;
    private bool _preview, _hovered, _compact;

    public EngineHomeSurface(IReadOnlyList<HomeFeature> features, IReadOnlyList<MediaRow> rows) : base(ShellLayout.ContentLeft, 0.45)
    {
        _features = features;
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
        _hero.PointerEntered += (_, _) => { _hovered = true; Arm(); };
        _hero.PointerExited += (_, _) => { _hovered = false; Arm(); };
        foreach (var target in new[] { _heroHit, _play })
        {
            target.GotFocus += (_, _) => { if (_preview) BackToFeatures(); Arm(); };
            target.LostFocus += (_, _) => Arm();
        }

        var top = new Line("top", _hero) { ToTop = true };
        top.Stops.AddRange([("play", _play), ("open", _heroHit)]);
        Place(top);
        rows = rows.Where(r => r.Cards.Count > 0).ToList();
        foreach (var row in rows) Place(Cards(row.Title, row));
        Column.Children.Add(End());
        // 继续观看 shows whole under the first screen when there is one.
        _resumeHeight = rows.FirstOrDefault() is { Shape: MediaCardShape.Landscape } ? HeightOf(MediaCardShape.Landscape) + 24 : 0;
        _said = string.Join(", ", rows.Select(r => $"{r.Title} {r.Cards.Count}"));

        void Place(Line line)
        {
            var slot = new Grid { Margin = new Thickness(0, 0, 0, line.ToTop ? 0 : 24) };
            Column.Children.Add(slot);
            Put(line, slot);
        }

        var queue = DispatcherQueue;
        _rotate = queue.CreateTimer();
        _rotate.Interval = RotateEvery;
        _rotate.IsRepeating = false;
        _rotate.Tick += (_, _) => { if (CanRotate) SwitchTo(_index + 1); };
        _settle = queue.CreateTimer();
        _settle.Interval = TimeSpan.FromMilliseconds(220);
        _settle.IsRepeating = false;
        _settle.Tick += (_, _) => _ = Present(_wanted!);

        Loaded += (_, _) => Arm();
        Unloaded += (_, _) => { _rotate.Stop(); _settle.Stop(); _generation++; };
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Arm());
        ShowDots();
        if ((features.FirstOrDefault() ?? rows.SelectMany(r => r.Cards).Select(c => c.Feature).FirstOrDefault(f => f is not null)) is { } first)
        {
            Say(first, null);
            _ = Present(first);
        }
    }

    private Button HeroTarget => _play.Visibility == Visibility.Visible ? _play : _heroHit;
    private readonly string _said;

    /// <summary>For the CI pictures: which title is up and how many take turns.</summary>
    public string Describe => $"{_features.Count} at the top, showing {_index + 1}{(_preview ? " (a card's)" : "")}, play {_play.Visibility == Visibility.Visible}, logo {_info.Children.OfType<Image>().Any()}; rows {_said}";

    protected override void Scrolled() => Arm();

    protected override void Used(MediaCard card)
    {
        if (card.Feature is not { } feature) return;
        _preview = true;
        ShowDots();
        Want(feature);
    }

    protected override void Fit(double width, double height)
    {
        var preferred = Math.Clamp(height * 0.68, 600, 1100);
        _hero.Height = _resumeHeight > 0 ? Math.Min(preferred, Math.Max(600, height - _resumeHeight)) : preferred;
        var compact = _hero.Height < 740;
        _info.Width = Math.Min(900, width - Leading - Right);
        if (compact == _compact) return;
        _compact = compact;
        if (_shown is { } shown) Say(shown, _info.Children.OfType<Image>().FirstOrDefault()?.Source);
    }

    // ---- the top ----

    private bool CanRotate => IsLoaded && Visibility == Visibility.Visible && Motion && _features.Count > 1 && !_preview && !_hovered &&
        HeroTarget.FocusState != FocusState.Keyboard && Scroll.VerticalOffset < _hero.Height && !_settle.IsRunning;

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

    private void Say(HomeFeature f, ImageSource? logo)
    {
        _shown = f;
        AutomationProperties.SetName(_heroHit, f.Title);
        _heroHit.IsTabStop = f.Play is null; // the keys go to 播放 when there is one
        var gap = _compact ? 16.0 : 22.0;
        _info.Children.Clear();
        _play.Visibility = f.Play is null ? Visibility.Collapsed : Visibility.Visible;
        _info.Margin = new Thickness(Leading, 0, 0, f.Play is null ? ButtonsBottom + 20 : ButtonsBottom + 76 + 24);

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
}
#endif
