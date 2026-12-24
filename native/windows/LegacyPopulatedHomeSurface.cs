using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Viora.WinUI;

internal sealed record LegacyHomeSpotlight(string Title, string? Summary,
    ImageSource? Backdrop, Brush Fallback, Action OpenDetails, string? SourceBadge = null);
internal sealed record LegacyHomePoster(LegacyPoster Tile, LegacyHomeSpotlight Spotlight);
internal sealed record LegacyHomeRail(string Heading, IReadOnlyList<LegacyHomePoster> Posters);

// Intentionally separate from the no-server welcome. Shell routing and actual
// metadata sources choose when to mount it; malformed or absent data never
// generate a fake populated Home in a normal build.
internal sealed partial class LegacyPopulatedHomeSurface : Grid
{
    private readonly Border _backdrop;
    private readonly Border _scrollScrim;
    private readonly ScrollViewer _scroll;
    private readonly Border _hero;
    private readonly Border _sourceBadge;
    private readonly TextBlock _sourceBadgeText;
    private readonly StackPanel _heading;
    private readonly TextBlock _title;
    private readonly TextBlock _summary;
    private readonly StackPanel _copy;
    private readonly StackPanel _rows;
    private readonly Button _details;
    private readonly ImageBrush _wallpaper = new() { Stretch = Stretch.UniformToFill };
    private readonly Dictionary<LegacyHomePoster, List<(LegacyMediaPosterRail Rail, int Index)>> _posterSlots =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LegacyHomeSpotlight, ImageSource?> _spotlightArt = new(ReferenceEqualityComparer.Instance);
    private LegacyHomeSpotlight? _current;

    internal LegacyPopulatedHomeSurface(LegacyHomeSpotlight initial, IReadOnlyList<LegacyHomeRail> sections,
        bool deferSpotlight = false)
    {
        _backdrop = new Border { IsHitTestVisible = false };
        Children.Add(_backdrop);
        Children.Add(Gradient(new(0, 0), new(1, 0), (0, 0x9907080B), (.32, 0x8007080B), (.65, 0x1F07080B), (1, 0x0007080B)));
        Children.Add(Gradient(new(.5, 0), new(.5, 1), (.4, 0x0007080B), (.66, 0xD907080B), (.82, 0xFF090A0D)));
        _scrollScrim = new Border { Background = Paint(ShellLayout.Background), IsHitTestVisible = false, Opacity = 0 };
        Children.Add(_scrollScrim);

        _sourceBadgeText = new TextBlock { CharacterSpacing = 50 };
        _sourceBadge = new Border
        {
            Background = Paint(0x24FFFFFF), Child = _sourceBadgeText,
            HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false,
        };
        AutomationProperties.SetAutomationId(_sourceBadgeText, "HomeSpotlightSourceBadge");
        _title = BuildHomeHeroTitle();
        _titleFrame = new Border { Child = _title, HorizontalAlignment = HorizontalAlignment.Left };
        _summary = new TextBlock { MaxLines = 2, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis };
        _details = new Button
        {
            Content = "详情", Background = Paint(0xFFF8F8F8), Foreground = Paint(0xFF141414),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _details.Click += (_, _) => _current?.OpenDetails();
        _copy = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        _heading = new StackPanel();
        _heading.Children.Add(_sourceBadge);
        _heading.Children.Add(_titleFrame);
        _copy.Children.Add(_heading);
        _copy.Children.Add(_summary);
        _copy.Children.Add(_details);
        _hero = new Border { Child = _copy };
        _rows = new StackPanel();
        _rows.Children.Add(_hero);
        _spotlightArt.Add(initial, initial.Backdrop);
        foreach (var section in sections)
        {
            if (section.Posters.Count == 0) continue;
            var cards = new LegacyPoster[section.Posters.Count];
            for (int i = 0; i < cards.Length; i++)
            {
                var model = section.Posters[i];
                cards[i] = model.Tile with { Preview = () =>
                {
                    if (!deferSpotlight) UpdateSpotlight(model.Spotlight);
                    model.Tile.Preview?.Invoke();
                } };
            }
            var rail = new LegacyMediaPosterRail(section.Heading, cards);
            _rows.Children.Add(rail);
            for (int i = 0; i < section.Posters.Count; i++)
            {
                var model = section.Posters[i];
                _spotlightArt.TryAdd(model.Spotlight, model.Spotlight.Backdrop);
                if (!_posterSlots.TryGetValue(model, out var slots))
                {
                    slots = [];
                    _posterSlots.Add(model, slots);
                }
                slots.Add((rail, i));
            }
        }
        _scroll = new ScrollViewer
        {
            Content = _rows, IsTabStop = false, VerticalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Children.Add(_scroll);
        _scroll.ViewChanged += (_, _) => UpdateScrollScrim();
        Loaded += (_, _) => UpdateScrollScrim();
        Unloaded += (_, _) => _scrollScrim.Opacity = 0;
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdateScrollScrim());
        UpdateSpotlight(initial);
        SizeChanged += (_, _) => SetViewport();
        Loaded += (_, _) => WatchHomeHeroTypography();
        Unloaded += (_, _) => StopWatchingHomeHeroTypography();
    }

    internal (ScrollViewer Scroll, FrameworkElement Hero, Button Target) BackHero => (_scroll, _hero, _details);

    internal bool FocusFirstPoster(FocusState state)
    {
        foreach (var child in _rows.Children)
        {
            if (child is LegacyMediaPosterRail rail && rail.FocusFirst(state)) return true;
        }
        return _details.Focus(state);
    }

#if DEBUG
    internal Button? FixturePointerTarget(LegacyHomePoster model) =>
        _posterSlots.TryGetValue(model, out var slots) && slots.Count == 1
            ? slots[0].Rail.FixturePointerTarget(slots[0].Index)
            : null;
#endif

    // The catalog owner validates its generation before publication. Reject
    // detached surfaces and structurally equal but unrelated records here.
    internal bool TrySetPosterArtwork(LegacyHomePoster model, ImageSource? artwork)
    {
        if (!IsLoaded || XamlRoot is null || !_posterSlots.TryGetValue(model, out var slots)) return false;
        foreach (var slot in slots) slot.Rail.SetArtwork(slot.Index, artwork);
        return true;
    }

    internal bool TrySetBackdrop(LegacyHomeSpotlight model, ImageSource? artwork)
    {
        if (!IsLoaded || XamlRoot is null || !_spotlightArt.ContainsKey(model)) return false;
        _spotlightArt[model] = artwork;
        if (ReferenceEquals(_current, model)) PaintBackdrop(model);
        return true;
    }

    // The opted-in preview driver commits an entire presentation, not an
    // image from one item and copy/actions from another. Do not retain art
    // for inactive items in this lane.
    internal bool TryPresentSpotlight(LegacyHomeSpotlight model, ImageSource? artwork)
    {
        if (!IsLoaded || XamlRoot is null || !_spotlightArt.ContainsKey(model)) return false;
        if (_current is { } previous && !ReferenceEquals(previous, model))
            _spotlightArt[previous] = null;
        _spotlightArt[model] = artwork;
        if (ReferenceEquals(_current, model)) PaintBackdrop(model);
        else UpdateSpotlight(model);
        return true;
    }

    private void UpdateSpotlight(LegacyHomeSpotlight value)
    {
        if (ReferenceEquals(_current, value)) return;
        _current = value;
        _sourceBadgeText.Text = value.SourceBadge ?? string.Empty;
        _sourceBadge.Visibility = string.IsNullOrEmpty(value.SourceBadge) ? Visibility.Collapsed : Visibility.Visible;
        _title.Text = value.Title;
        _summary.Text = value.Summary ?? string.Empty;
        _summary.Visibility = string.IsNullOrEmpty(value.Summary) ? Visibility.Collapsed : Visibility.Visible;
        ApplyHomeHeroTypography(ShellLayout.Scale(XamlRoot?.Size.Width ?? ActualWidth));
        PaintBackdrop(value);
    }

    private void PaintBackdrop(LegacyHomeSpotlight value)
    {
        var artwork = _spotlightArt[value];
        _wallpaper.ImageSource = artwork;
        _backdrop.Background = artwork is null ? value.Fallback : _wallpaper;
    }

    // v0.17.8 Home layers this shade above the static backdrop, below
    // content. Only the actual outer scroll moves it; focus is not a proxy.
    private void UpdateScrollScrim()
    {
        double opacity = IsLoaded && _scroll.IsLoaded && Visibility == Visibility.Visible && XamlRoot is { } root
            ? .45 * Math.Clamp(_scroll.VerticalOffset / (500 * ShellLayout.Scale(root.Size.Width)), 0, 1)
            : 0;
        if (_scrollScrim.Opacity != opacity) _scrollScrim.Opacity = opacity;
    }

    /// <summary>A row the poster rails don't cover (the engine's 热门人物 / 播出平台), after the shelves.</summary>
    internal void AppendRow(FrameworkElement row) => _rows.Children.Add(row);

    private void SetViewport()
    {
        var scale = ShellLayout.Scale(XamlRoot?.Size.Width ?? ActualWidth);
        _rows.Margin = new Thickness(176 * scale, 0, 0, 24 * scale);
        // The Hero has no trailing list gap. Only adjacent shelves are separated,
        // and empty sections were omitted when constructing these visual children.
        for (int i = 2; i < _rows.Children.Count; ++i)
            if (_rows.Children[i] is LegacyMediaPosterRail rail)
                rail.Margin = new Thickness(0, 36 * scale, 0, 0);
        _hero.MinHeight = Math.Clamp(ActualHeight * .68, 600 * scale, 1100 * scale);
        _hero.Padding = new Thickness(0, 72 * scale, 76 * scale, 56 * scale);
        _copy.MaxWidth = Math.Max(0, Math.Min(900 * scale, ActualWidth - 252 * scale));
        _copy.HorizontalAlignment = HorizontalAlignment.Left;
        _sourceBadge.Padding = new Thickness(12 * scale, 4 * scale, 12 * scale, 4 * scale);
        _sourceBadge.CornerRadius = new CornerRadius(6 * scale);
        _sourceBadgeText.FontSize = 20 * scale;
        ApplyHomeHeroTypography(scale);
        _summary.FontSize = 22 * scale;
        _details.Height = 70 * scale;
        _details.CornerRadius = new CornerRadius(35 * scale);
        _details.Padding = new Thickness(28 * scale, 0, 28 * scale, 0);
        UpdateScrollScrim();
    }

    private static Border Gradient(Point from, Point to, params (double Offset, uint Argb)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = from, EndPoint = to };
        foreach (var (offset, argb) in stops)
            brush.GradientStops.Add(new GradientStop { Offset = offset, Color = ColorOf(argb) });
        return new Border { Background = brush, IsHitTestVisible = false };
    }

    private static Windows.UI.Color ColorOf(uint argb) =>
        Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private static SolidColorBrush Paint(uint argb) => new(ColorOf(argb));
}
