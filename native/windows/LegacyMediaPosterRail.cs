using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Viora.WinUI;

// Media sources provide prepared artwork and opaque identity. This view never
// fetches artwork, makes a playback decision or substitutes sample media.
internal sealed record LegacyPoster(
    string Title, string? Subtitle, ImageSource? Artwork, Brush Fallback, int? ResourceCount,
    Action Open, Action? Preview = null);

internal sealed class LegacyMediaPosterRail : Grid
{
    private const double PosterDesignWidth = 220; // Flutter v0.17.8 PosterCard.width / FocusRow.itemExtent
    private readonly List<Card> _cards = [];
    private readonly TextBlock _heading;
    private readonly StackPanel _items;
    private readonly StackPanel _root;

    private sealed record Card(StackPanel Slot, Button Target, Border Art, Brush Fallback, Border Outline, Border Shade, TextBlock Title,
        TextBlock? Subtitle, TextBlock FallbackTitle, Border? Badge, TextBlock? BadgeText, bool Dimmed);

    internal LegacyMediaPosterRail(string heading, IReadOnlyList<LegacyPoster> posters)
    {
        _root = new StackPanel();
        _heading = new TextBlock { Text = heading, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(_heading, AutomationHeadingLevel.Level2);
        _items = new StackPanel { Orientation = Orientation.Horizontal };
        _root.Children.Add(_heading);
        _root.Children.Add(new ScrollViewer
        {
            Content = _items, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsTabStop = false,
        });
        Children.Add(_root);

        for (int i = 0; i < posters.Count; i++) AddPoster(posters[i], i);
        Visibility = _cards.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SizeChanged += (_, _) => ResizeCards();
    }

    internal bool FocusFirst(FocusState state) => _cards.Count != 0 && _cards[0].Target.Focus(state);

    internal void SetArtwork(int index, ImageSource? artwork)
    {
        var card = _cards[index];
        card.Art.Background = ArtworkBrush(artwork, card.Fallback);
        card.FallbackTitle.Visibility = artwork is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Brush ArtworkBrush(ImageSource? artwork, Brush fallback) => artwork is null
        ? fallback : new ImageBrush { ImageSource = artwork, Stretch = Stretch.UniformToFill };

    private void AddPoster(LegacyPoster poster, int index)
    {
        var art = new Grid();
        var picture = new Border { IsHitTestVisible = false, Background = ArtworkBrush(poster.Artwork, poster.Fallback) };
        art.Children.Add(picture);
        TextBlock? badgeText = null;
        Border? badge = null;
        var fallbackTitle = new TextBlock
        {
            Text = poster.Title, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Bottom,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold, IsHitTestVisible = false,
            Visibility = poster.Artwork is null ? Visibility.Visible : Visibility.Collapsed,
        };
        art.Children.Add(fallbackTitle);
        var shade = new Border { Background = Paint(0xFF090A0D), IsHitTestVisible = false };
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
        element.Children.Add(target);
        element.Children.Add(title);
        if (subtitle is not null) element.Children.Add(subtitle);
        var card = new Card(element, target, picture, poster.Fallback, outline, shade, title, subtitle, fallbackTitle, badge, badgeText, poster.ResourceCount == 0);
        _cards.Add(card);
        _items.Children.Add(element);
        PaintFocus(card, false);
        target.Click += (_, _) => poster.Open();
        target.GotFocus += (_, _) =>
        {
            PaintFocus(card, true);
            target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            poster.Preview?.Invoke();
        };
        target.LostFocus += (_, _) => PaintFocus(card, false);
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
        var scale = ShellLayout.Scale(XamlRoot?.Size.Width ?? ActualWidth);
        _heading.FontSize = 28 * scale;
        _root.Spacing = 22 * scale;
        _items.Spacing = 24 * scale;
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
        }
    }

    private static void PaintFocus(Card card, bool focused)
    {
        card.Outline.BorderThickness = new Thickness(focused ? 2 : 0);
        card.Shade.Opacity = card.Dimmed && !focused ? .5 : 0;
        var captionOpacity = card.Dimmed ? .55 : 1;
        card.Title.Opacity = captionOpacity;
        if (card.Subtitle is { } subtitle) subtitle.Opacity = captionOpacity;
    }

    private static SolidColorBrush Paint(uint argb) =>
        new(Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
}
