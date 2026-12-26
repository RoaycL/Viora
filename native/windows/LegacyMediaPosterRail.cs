using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Hosting;
using Windows.System;

namespace Viora.WinUI;

// Media sources provide prepared artwork and opaque identity. This view never
// fetches artwork, makes a playback decision or substitutes sample media.
internal sealed record LegacyPoster(
    string Title, string? Subtitle, ImageSource? Artwork, Brush Fallback, int? ResourceCount,
    Action Open, Action? Preview = null, int? CatalogNoCoverPalette = null);

internal sealed class LegacyMediaPosterRail : Grid
{
    private const double PosterDesignWidth = 220; // Flutter v0.17.8 PosterCard.width / FocusRow.itemExtent
    private const double FocusScale = 1.04; // v0.17.8 VFocusable: half of the 8% base scale on desktop
    private const double FocusBleed = 28; // v0.17.8 FocusRow.focusBleed
    private static readonly TimeSpan FocusDuration = TimeSpan.FromMilliseconds(150);
    private readonly Windows.UI.ViewManagement.UISettings _motion = new();
    private readonly List<Card> _cards = [];
    private readonly ScrollViewer _viewport;
    private Card? _focused, _hovered, _emphasized;
    private double _scale = ShellLayout.MinimumScale;
    private readonly TextBlock _heading;
    private readonly StackPanel _items;
    private readonly StackPanel _root;

    private sealed record Card(StackPanel Slot, Button Target, Border Art, Brush Fallback, Border Outline, Border Shade, TextBlock Title,
        TextBlock? Subtitle, TextBlock? FallbackTitle, Grid? CatalogPlaceholder, Border? Badge, TextBlock? BadgeText, bool Dimmed,
        Grid Frame, Canvas ShadowHost, ScaleTransform Transform)
    {
        internal Storyboard? Motion;
        internal SpriteVisual? ShadowVisual;
    }

    internal LegacyMediaPosterRail(string heading, IReadOnlyList<LegacyPoster> posters)
    {
        _root = new StackPanel();
        _heading = new TextBlock { Text = heading, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(_heading, AutomationHeadingLevel.Level2);
        _items = new StackPanel { Orientation = Orientation.Horizontal };
        _root.Children.Add(_heading);
        _viewport = new ScrollViewer
        {
            Content = _items, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsTabStop = false,
        };
        _root.Children.Add(_viewport);
        Children.Add(_root);

        for (int i = 0; i < posters.Count; i++) AddPoster(posters[i], i);
        Visibility = _cards.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SizeChanged += (_, _) => ResizeCards();
        Loaded += (_, _) => ResizeCards();
        Unloaded += (_, _) =>
        {
            _focused = _hovered = _emphasized = null;
            foreach (var card in _cards)
            {
                PaintFocus(card, false, animate: false);
                if (card.ShadowVisual is not { } visual) continue;
                ElementCompositionPreview.SetElementChildVisual(card.ShadowHost, null);
                visual.Shadow?.Dispose();
                visual.Brush?.Dispose();
                visual.Dispose();
                card.ShadowVisual = null;
            }
        };
    }

    internal bool FocusFirst(FocusState state) => _cards.Count != 0 && _cards[0].Target.Focus(state);

#if DEBUG
    // The opt-in owned fixture binds to the real input region, not a second overlay.
    internal Button FixturePointerTarget(int index) => _cards[index].Target;
    private Func<Button, bool>? _fixtureKeyboardReveal;
    private Button? _fixtureRememberedFocus;

    internal void BindFixtureKeyboardReveal(Func<Button, bool> governs) => _fixtureKeyboardReveal = governs;

    internal Button FixtureRememberedTarget => _fixtureRememberedFocus ?? _cards[0].Target;
    internal bool OwnsFixtureButton(Button target) => _cards.Exists(c => ReferenceEquals(c.Target, target));

    internal Button? FixtureAdjacentButton(Button target, int step)
    {
        int index = _cards.FindIndex(c => ReferenceEquals(c.Target, target));
        int next = index + step;
        return index >= 0 && (uint)next < (uint)_cards.Count ? _cards[next].Target : null;
    }

    private void RevealFixtureCardHorizontally(Card card)
    {
        double offset = _viewport.HorizontalOffset;
        double width = _viewport.ViewportWidth;
        var bounds = card.Slot.TransformToVisual(_items).TransformBounds(
            new Windows.Foundation.Rect(0, 0, card.Slot.ActualWidth, card.Slot.ActualHeight));
        double left = bounds.Left, right = bounds.Right;
        double target = left < offset ? left : right > offset + width ? right - width : offset;
        target = Math.Clamp(target, 0, _viewport.ScrollableWidth);
        if (double.IsFinite(target) && Math.Abs(offset - target) > .01)
            _viewport.ChangeView(target, null, null, disableAnimation: true);
    }
#endif

    internal void SetArtwork(int index, ImageSource? artwork)
    {
        PaintArtwork(_cards[index], artwork);
    }

    private static void PaintArtwork(Card card, ImageSource? artwork)
    {
        card.Art.Background = artwork is null ? card.Fallback :
            new ImageBrush { ImageSource = artwork, Stretch = Stretch.UniformToFill };
        if (card.CatalogPlaceholder is { } placeholder)
        {
            placeholder.Visibility = artwork is null ? Visibility.Visible : Visibility.Collapsed;
            card.Art.Visibility = artwork is null ? Visibility.Collapsed : Visibility.Visible;
        }
        if (card.FallbackTitle is { } title)
            title.Visibility = artwork is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddPoster(LegacyPoster poster, int index)
    {
        var art = new Grid();
        var picture = new Border { IsHitTestVisible = false };
        var placeholder = poster.CatalogNoCoverPalette is { } palette && (uint)palette < (uint)NoCoverPalettes.Length
            ? MakeCatalogPlaceholder(NoCoverPalettes[palette]) : null;
        if (placeholder is not null) art.Children.Add(placeholder);
        art.Children.Add(picture);
        TextBlock? badgeText = null;
        Border? badge = null;
        TextBlock? fallbackTitle = null;
        // The legacy non-null ServerImage fallback has a regular caption,
        // but no duplicate title inside the art.
        if (placeholder is null)
        {
            fallbackTitle = new TextBlock
            {
                Text = poster.Title, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Bottom,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold, IsHitTestVisible = false,
            };
            art.Children.Add(fallbackTitle);
        }
        var shade = new Border { Background = Paint(0xFF07080B), IsHitTestVisible = false };
        art.Children.Add(shade);
        if (poster.ResourceCount is { } sources)
        {
            badgeText = new TextBlock { Text = sources == 0 ? "无资源" : $"{sources} 个资源" };
            badge = new Border
            {
                Background = Paint(0xB3090A0D), CornerRadius = new CornerRadius(6), Child = badgeText,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
            };
            art.Children.Add(badge);
        }
        var outline = new Border { BorderBrush = Paint(0xFFFFFFFF), IsHitTestVisible = false };
        art.Children.Add(outline);
        var target = new Button
        {
            Style = (Style)Application.Current.Resources["VioraShellChromeButton"], Content = art,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            Padding = new Thickness(0), BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(target, poster.Title);
        AutomationProperties.SetHelpText(target, poster.ResourceCount is { } count ?
            (count == 0 ? "无资源" : $"{count} 个资源") : poster.Subtitle ?? "");
        var title = Caption(poster.Title);
        var subtitle = poster.Subtitle is { Length: > 0 } label ? Caption(label) : null;
        if (subtitle is not null) subtitle.Foreground = Paint(0x99FFFFFF);
        // The horizontal StackPanel measures children without a width constraint.
        // Constrain the entire card, not just the poster; otherwise a caption's
        // intrinsic width determines the card pitch and defeats ellipsis.
        var element = new StackPanel { Width = PosterDesignWidth * ShellLayout.Scale(XamlRoot?.Size.Width ?? ActualWidth) };
        // Keep the fixed caption slot and Button shape. Only the poster frame
        // scales, and only at render time; the row never remeasures its siblings.
        var transform = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        var frame = new Grid { RenderTransform = transform, RenderTransformOrigin = new Windows.Foundation.Point(.5, .5) };
        var shadowHost = new Canvas { IsHitTestVisible = false };
        frame.Children.Add(shadowHost);
        frame.Children.Add(target);
        element.Children.Add(frame);
        element.Children.Add(title);
        if (subtitle is not null) element.Children.Add(subtitle);
        var card = new Card(element, target, picture, poster.Fallback, outline, shade, title, subtitle, fallbackTitle,
            placeholder, badge, badgeText, poster.ResourceCount == 0, frame, shadowHost, transform);
        PaintArtwork(card, poster.Artwork);
        _cards.Add(card);
        _items.Children.Add(element);
        PaintFocus(card, false, animate: false);
        target.Click += (_, _) => poster.Open();
        target.GotFocus += (_, _) =>
        {
            _focused = card;
            if (target.FocusState == FocusState.Keyboard) _hovered = null;
            RefreshEmphasis();
#if DEBUG
            if (_fixtureKeyboardReveal is { } governs)
            {
                _fixtureRememberedFocus = target; // actual control identity, not a title
                if (governs(target))
                    RevealFixtureCardHorizontally(card);
                else
                    target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            }
            else
#endif
                target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            poster.Preview?.Invoke();
        };
        target.LostFocus += (_, _) =>
        {
            if (ReferenceEquals(_focused, card)) _focused = null;
            RefreshEmphasis();
        };
        target.PointerMoved += (_, e) =>
        {
            // Only real pointer movement paints hover. It does not request
            // focus, publish a media preview or invoke the card action.
            if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
                ReferenceEquals(_hovered, card)) return;
            _hovered = card;
            RefreshEmphasis();
        };
        target.PointerExited += (_, _) =>
        {
            if (!ReferenceEquals(_hovered, card)) return;
            _hovered = null;
            RefreshEmphasis();
        };
        target.KeyDown += (_, e) =>
        {
            int next = e.Key switch { VirtualKey.Left => index - 1, VirtualKey.Right => index + 1, _ => -1 };
            if (next >= 0 && next < _cards.Count)
                e.Handled = _cards[next].Target.Focus(FocusState.Keyboard);
        };

        static TextBlock Caption(string text)
        {
            var label = new TextBlock { Text = text, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
            AutomationProperties.SetAccessibilityView(label, AccessibilityView.Raw);
            return label;
        }
    }

    private void ResizeCards()
    {
        // Use the window's layout scale, not the rail's already inset width.
        var scale = _scale = ShellLayout.Scale(XamlRoot?.Size.Width ?? ActualWidth);
        _heading.FontSize = 28 * scale;
        _root.Spacing = 22 * scale;
        _items.Spacing = 24 * scale;
        // Borrow room for the painted overflow without changing the first
        // poster's leading edge, card pitch or total row footprint.
        double bleed = FocusBleed * scale;
        _items.Margin = new Thickness(bleed);
        _viewport.Margin = new Thickness(-bleed);
        foreach (var card in _cards)
        {
            card.Slot.Width = card.Target.Width = PosterDesignWidth * scale;
            card.Target.Height = 330 * scale;
            card.Target.CornerRadius = card.Outline.CornerRadius = new CornerRadius(16 * scale);
            if (card.Target.Content is Grid artwork)
            {
                // The background and dim overlays stay clipped to the same corners.
                foreach (var layer in artwork.Children)
                    if (layer is Border border && !ReferenceEquals(border, card.Badge))
                        border.CornerRadius = card.Target.CornerRadius;
            }
            if (card.CatalogPlaceholder is { } placeholder)
                foreach (var layer in placeholder.Children)
                    if (layer is Border border)
                        border.CornerRadius = card.Target.CornerRadius;
            card.Title.Margin = new Thickness(0, 12 * scale, 0, 0);
            card.Title.FontSize = 22 * scale;
            if (card.Subtitle is { } sub)
            {
                sub.FontSize = 18 * scale;
                sub.Margin = new Thickness(0, 4 * scale, 0, 0);
            }
            if (card.FallbackTitle is { } fallback)
            {
                fallback.FontSize = 24 * scale;
                fallback.Margin = new Thickness(14 * scale);
            }
            if (card.Badge is { } badge && card.BadgeText is { } text)
            {
                badge.Margin = new Thickness(12 * scale);
                badge.Padding = new Thickness(8 * scale, 3 * scale, 8 * scale, 3 * scale);
                text.FontSize = 16 * scale;
            }
            PaintFocus(card, ReferenceEquals(_emphasized, card), animate: false);
        }
    }

    private void RefreshEmphasis()
    {
        // Keep a real focus indication visible even when a mouse happens to
        // cross the rail. A hover is decoration only while focus is elsewhere.
        var next = _focused ?? _hovered;
        if (ReferenceEquals(_emphasized, next)) return;
        var prior = _emphasized;
        _emphasized = next;
        if (prior is not null) PaintFocus(prior, false, animate: true);
        if (next is not null) PaintFocus(next, true, animate: true);
    }

    private void PaintFocus(Card card, bool active, bool animate)
    {
        bool motion = _motion.AnimationsEnabled;
        card.Outline.BorderThickness = new Thickness(active ? 2 * _scale : 0);
        card.Shade.Opacity = card.Dimmed && !active ? .5 : 0;
        var captionOpacity = card.Dimmed ? .55 : 1;
        card.Title.Opacity = captionOpacity;
        if (card.Subtitle is { } subtitle) subtitle.Opacity = captionOpacity;

        var scale = active && motion ? FocusScale : 1;
        var startingScale = card.Transform.ScaleX;
        card.Motion?.Stop();
        card.Motion = null;
        card.Transform.ScaleX = card.Transform.ScaleY = scale;
        if (animate && motion && card.Frame.IsLoaded && Math.Abs(startingScale - scale) > .001)
        {
            var animation = new Storyboard();
            foreach (string property in new[] { nameof(ScaleTransform.ScaleX), nameof(ScaleTransform.ScaleY) })
            {
                var axis = new DoubleAnimation
                {
                    From = startingScale, To = scale, Duration = new Duration(FocusDuration),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop,
                };
                Storyboard.SetTarget(axis, card.Transform);
                Storyboard.SetTargetProperty(axis, property);
                animation.Children.Add(axis);
            }
            card.Motion = animation;
            animation.Begin();
        }

        if (active && motion && card.ShadowHost.IsLoaded)
        {
            var visual = card.ShadowVisual;
            if (visual is null)
            {
                var compositor = ElementCompositionPreview.GetElementVisual(card.ShadowHost).Compositor;
                visual = compositor.CreateSpriteVisual();
                // Default rectangular composition mask softens under the
                // rounded art; this shadow is decoration, not another UI element.
                visual.Shadow = compositor.CreateDropShadow();
                ElementCompositionPreview.SetElementChildVisual(card.ShadowHost, visual);
                card.ShadowVisual = visual;
            }
            visual.Size = new Vector2((float)card.Target.Width, (float)card.Target.Height);
            var drop = (DropShadow)visual.Shadow;
            drop.Color = Windows.UI.Color.FromArgb(255, 0, 0, 0);
            drop.Opacity = .25f;
            drop.BlurRadius = (float)(24 * _scale);
            drop.Offset = new Vector3(0, (float)(10 * _scale), 0);
            visual.IsVisible = true;
        }
        else if (card.ShadowVisual is { } shadow) shadow.IsVisible = false;
    }

    // Flutter v0.17.8 ServerImage.placeholderArt: sum UTF-16 code units, then mod 6.
    private static readonly (uint Base, uint Deep, uint Light)[] NoCoverPalettes =
    [
        (0xFF2E5C8A, 0xFF0C1626, 0xFFC9D6FF), (0xFF7A4A2E, 0xFF1E120A, 0xFFFFD9A8),
        (0xFF5A3C8A, 0xFF120C22, 0xFFF2C4FF), (0xFF2E6A5C, 0xFF0A1A16, 0xFF9FE3C8),
        (0xFF6A2E4A, 0xFF1A0A12, 0xFFFF9FC4), (0xFF3A4A4A, 0xFF0E1414, 0xFFA8C8C0),
    ];

    internal static int CatalogNoCoverPalette(string itemId)
    {
        int palette = 0;
        foreach (char unit in itemId)
            palette = (palette + unit) % NoCoverPalettes.Length;
        return palette;
    }

    /// <summary>The picture's stand-in as one brush (the engine's pages): the palette's two dark tones.</summary>
    internal static Brush NoCover(string itemId)
    {
        var (light, deep, _) = NoCoverPalettes[CatalogNoCoverPalette(itemId)];
        return new LinearGradientBrush
        {
            StartPoint = new(0.2, 0), EndPoint = new(0.8, 1),
            GradientStops = { new GradientStop { Offset = 0, Color = Argb(light) }, new GradientStop { Offset = 1, Color = Argb(deep) } },
        };
    }

    private static Grid MakeCatalogPlaceholder((uint Base, uint Deep, uint Light) palette)
    {
        var layer = new Grid { IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(layer, AccessibilityView.Raw);
        var main = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute };
        main.GradientStops.Add(new GradientStop { Offset = 0, Color = Argb(palette.Base) });
        main.GradientStops.Add(new GradientStop { Offset = 1, Color = Argb(palette.Deep) });
        var low = Halo(palette.Base);
        var high = Halo(palette.Light);
        layer.Children.Add(new Border { Background = main });
        layer.Children.Add(new Border { Background = low });
        layer.Children.Add(new Border { Background = high });
        layer.SizeChanged += (_, args) =>
        {
            double w = args.NewSize.Width, h = args.NewSize.Height, side = Math.Min(w, h);
            if (side <= 0) return;
            // ArtView: CSS angle 150°, followed by circular haloes relative to the shortest side.
            main.StartPoint = new Windows.Foundation.Point(w * .25, h * .0669872981077807);
            main.EndPoint = new Windows.Foundation.Point(w * .75, h * .9330127018922193);
            low.Center = low.GradientOrigin = new Windows.Foundation.Point(w * .18, h * .85);
            low.RadiusX = low.RadiusY = side * .75;
            high.Center = high.GradientOrigin = new Windows.Foundation.Point(w * .72, h * .30);
            high.RadiusX = high.RadiusY = side * .72;
        };
        return layer;

        static RadialGradientBrush Halo(uint color)
        {
            var gradient = new RadialGradientBrush { MappingMode = BrushMappingMode.Absolute };
            gradient.GradientStops.Add(new GradientStop { Offset = 0, Color = Argb(color) });
            gradient.GradientStops.Add(new GradientStop { Offset = 1, Color = Argb(color & 0xFFFFFF) });
            return gradient;
        }
    }

    private static SolidColorBrush Paint(uint argb) => new(Argb(argb));

    private static Windows.UI.Color Argb(uint argb) =>
        Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
