using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private sealed record HomeCard(LocalHomeClip Clip, StackPanel Element, Button Button, List<Border> Artwork,
        Border Outline, TextBlock Header, TextBlock Subtitle, TextBlock? Overlay, Border? Badge, ScaleTransform Transform)
    {
        internal bool Hovered { get; set; }
    }

    private sealed record HomeShelf(LocalHomeShelf Kind, StackPanel Element, TextBlock Heading, ScrollViewer Scroll,
        StackPanel Items, List<HomeCard> Order, Dictionary<string, HomeCard> ByIdentity)
    {
        internal string? LastIdentity { get; set; }
        internal int LastIndex { get; set; }
        internal bool Wide => Kind == LocalHomeShelf.Recent;
    }

    private sealed record HomeRows(HomeShelf Recent, HomeShelf Added)
    {
        internal double Scale { get; set; }
        internal Dictionary<(bool Wide, int Slot), Brush[]> Art { get; } = [];
    }

    private HomeRows? _homeRows;
    private static readonly SolidColorBrush ShelfHeading = Brush(0xEBFFFFFF);
    private static readonly SolidColorBrush ShelfTitle = Brush(0xE0FFFFFF);
    private static readonly SolidColorBrush ShelfMeta = Brush(0x8CFFFFFF);
    private static readonly SolidColorBrush ShelfTagFill = Brush(0x59000000);
    private static readonly SolidColorBrush ShelfTagInk = Brush(0xE6FFFFFF);

    // v0.17.8 server_image.dart fallback palette, applied only to a real owned
    // local clip. These are gradients, not thumbnails or metadata artwork.
    private static readonly (uint Base, uint Deep, uint Light)[] LocalArt =
    [
        (0xFF2E5C8A, 0xFF0C1626, 0xFFC9D6FF), (0xFF7A4A2E, 0xFF1E120A, 0xFFFFD9A8),
        (0xFF5A3C8A, 0xFF120C22, 0xFFF2C4FF), (0xFF2E6A5C, 0xFF0A1A16, 0xFF9FE3C8),
        (0xFF6A2E4A, 0xFF1A0A12, 0xFFFF9FC4), (0xFF3A4A4A, 0xFF0E1414, 0xFFA8C8C0),
    ];

    private void MountHomeRows(Panel parent)
    {
        var recent = MakeShelf(LocalHomeShelf.Recent, "最近播放 · 本地");
        var added = MakeShelf(LocalHomeShelf.Added, "本次添加 · 本地");
        var rows = _homeRows = new HomeRows(recent, added);
        parent.Children.Add(recent.Element);
        parent.Children.Add(added.Element);

        // Match the existing History update callback, but preserve the Home
        // parent/scroll and unaffected native card controls.
        _refreshHistory = () =>
        {
            if (!ReferenceEquals(_homeRows, rows) || _selected != ShellPage.Home || _exiting) return;
            var previous = _lastContent;
            UpdateShelf(rows, recent);
            UpdateShelf(rows, added);
            if (previous is not null && (FindCard(recent, previous) >= 0 || FindCard(added, previous) >= 0))
                _lastContent = previous;
        };
        _refreshHistory();

        static HomeShelf MakeShelf(LocalHomeShelf kind, string title)
        {
            var heading = new TextBlock { Text = title, FontFamily = ChromeBold, Foreground = ShelfHeading };
            var items = new StackPanel { Orientation = Orientation.Horizontal };
            var scroll = new ScrollViewer
            {
                Content = items, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalContentAlignment = VerticalAlignment.Top, IsTabStop = false,
            };
            var section = new StackPanel { Visibility = Visibility.Collapsed };
            section.Children.Add(heading);
            section.Children.Add(scroll);
            return new HomeShelf(kind, section, heading, scroll, items, [], new Dictionary<string, HomeCard>(StringComparer.Ordinal));
        }
    }

    private void UpdateShelf(HomeRows rows, HomeShelf row)
    {
        var desired = LocalHomeShelves.Snapshot(row.Kind, _history, _library);
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var clip in desired) live.Add(clip.Identity);
        for (int i = row.Order.Count - 1; i >= 0; --i)
        {
            if (live.Contains(row.Order[i].Clip.Identity)) continue;
            row.ByIdentity.Remove(row.Order[i].Clip.Identity);
            row.Order.RemoveAt(i);
            row.Items.Children.RemoveAt(i);
        }
        for (int i = 0; i < desired.Length; ++i)
        {
            var clip = desired[i];
            if (i < row.Order.Count && row.Order[i].Clip.Identity == clip.Identity) continue;
            if (!row.ByIdentity.TryGetValue(clip.Identity, out var card))
            {
                card = MakeHomeCard(rows, row, clip);
                row.ByIdentity.Add(clip.Identity, card);
                SizeCard(card, rows.Scale > 0 ? rows.Scale : ShellLayout.Scale(_root.ActualWidth));
            }
            else
            {
                int from = row.Order.IndexOf(card);
                row.Order.RemoveAt(from);
                row.Items.Children.RemoveAt(from);
            }
            row.Order.Insert(i, card);
            row.Items.Children.Insert(i, card.Element);
        }
        row.Element.Visibility = row.Order.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private HomeCard MakeHomeCard(HomeRows rows, HomeShelf row, LocalHomeClip clip)
    {
        var art = new Grid();
        var layers = new List<Border>();
        foreach (Brush brush in ArtPaint(rows, row.Wide, clip.FilePath))
        {
            var layer = new Border { Background = brush, IsHitTestVisible = false };
            layers.Add(layer);
            art.Children.Add(layer);
        }
        var overlay = new TextBlock
        {
            Text = row.Wide ? "本地" : clip.Title, FontFamily = row.Wide ? BodyFont : ChromeBold,
            Foreground = row.Wide ? ShelfTagInk : White,
            MaxLines = row.Wide ? 1 : 2, TextWrapping = row.Wide ? TextWrapping.NoWrap : TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false,
        };
        AutomationProperties.SetAccessibilityView(overlay, AccessibilityView.Raw);
        Border? badge = null;
        if (row.Wide)
        {
            badge = new Border
            {
                Background = ShelfTagFill, Child = overlay, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
            };
            art.Children.Add(badge);
        }
        else
        {
            overlay.VerticalAlignment = VerticalAlignment.Bottom;
            art.Children.Add(overlay);
        }
        var outline = new Border { BorderBrush = Neutral, IsHitTestVisible = false };
        art.Children.Add(outline);
        var transform = new ScaleTransform();
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["VioraShellChromeButton"],
            Content = art, Background = Neutral, BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            RenderTransformOrigin = new Point(.5, .5), RenderTransform = transform,
        };
        AutomationProperties.SetName(button, clip.Title);
        AutomationProperties.SetHelpText(button, row.Wide ? "重新打开本次会话的视频" : "打开本次加入的本地视频");
        var name = new TextBlock
        {
            Text = clip.Title, FontFamily = BodyFont, Foreground = ShelfTitle, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var subtitle = new TextBlock
        {
            Text = row.Wide ? "本次会话" : "本地视频", FontFamily = BodyFont, Foreground = ShelfMeta,
        };
        AutomationProperties.SetAccessibilityView(name, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(subtitle, AccessibilityView.Raw);
        var element = new StackPanel();
        element.Children.Add(button);
        element.Children.Add(name);
        element.Children.Add(subtitle);
        var card = new HomeCard(clip, element, button, layers, outline, name, subtitle, overlay, badge, transform);
        button.Click += (_, _) =>
        {
            if (!ReferenceEquals(_homeRows, rows) || _selected != ShellPage.Home || _exiting
                || !row.ByIdentity.TryGetValue(clip.Identity, out var active) || !ReferenceEquals(card, active)
                || !LocalHomeShelves.Owns(clip, _history, _library)) return;
            _lastContent = button;
            if (clip.Replay is { } replay) OpenPlayer(replay: replay);
            else OpenPlayer(clip.FilePath);
        };
        button.GotFocus += (_, _) =>
        {
            int i = row.Order.IndexOf(card);
            if (i >= 0)
            {
                row.LastIdentity = clip.Identity;
                row.LastIndex = i;
            }
            PaintCard(card);
        };
        button.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(() => PaintCard(card));
        button.PointerEntered += (_, _) => { card.Hovered = true; PaintCard(card); };
        button.PointerExited += (_, _) => { card.Hovered = false; PaintCard(card); };
        return card;
    }

    private static Brush[] ArtPaint(HomeRows rows, bool wide, string seed)
    {
        int slot = LocalHomeShelves.ArtSeed(seed, LocalArt.Length);
        if (rows.Art.TryGetValue((wide, slot), out var cached)) return cached;
        var (baseColor, deep, light) = LocalArt[slot];
        double w = wide ? LocalHomeShelves.LandscapeWidth : LocalHomeShelves.PosterWidth;
        double h = wide ? LocalHomeShelves.LandscapeImage : LocalHomeShelves.PosterImage;
        double min = Math.Min(w, h);
        var paint = new List<Brush>
        {
            new LinearGradientBrush
            {
                StartPoint = new Point(.25, .5 - Math.Sqrt(3) / 4),
                EndPoint = new Point(.75, .5 + Math.Sqrt(3) / 4),
                GradientStops = [Stop(0, baseColor), Stop(1, deep)],
            },
            Glow(.18, .85, .75, baseColor), Glow(.72, .30, .72, light),
        };
        if (wide) paint.Add(new LinearGradientBrush
        {
            StartPoint = new Point(.5, 0), EndPoint = new Point(.5, 1),
            GradientStops = [Stop(.5, 0x00000000), Stop(1, 0x99000000)],
        });
        return rows.Art[(wide, slot)] = paint.ToArray();

        RadialGradientBrush Glow(double x, double y, double radius, uint color)
        {
            var brush = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.RelativeToBoundingBox, Center = new Point(x, y), GradientOrigin = new Point(x, y),
                RadiusX = radius * min / w, RadiusY = radius * min / h,
            };
            brush.GradientStops.Add(Stop(0, color));
            brush.GradientStops.Add(Stop(1, color & 0x00FFFFFF));
            return brush;
        }
        static GradientStop Stop(double offset, uint color) => new() { Offset = offset, Color = Argb(color) };
    }

    private void LayoutHomeRows(double s)
    {
        if (_homeRows is not { } rows || rows.Scale == s) return;
        rows.Scale = s;
        SizeShelf(rows.Recent);
        SizeShelf(rows.Added);

        void SizeShelf(HomeShelf shelf)
        {
            shelf.Heading.FontSize = LocalHomeShelves.Heading * s;
            shelf.Heading.MinHeight = LocalHomeShelves.HeadingHeight * s;
            shelf.Element.Margin = new Thickness(0, 0, 0, LocalHomeShelves.CardGap * s);
            double bleed = LocalHomeShelves.FocusBleed * s;
            shelf.Scroll.Margin = new Thickness(-bleed, 0, -bleed, 0);
            shelf.Items.Margin = new Thickness(bleed);
            shelf.Items.Spacing = LocalHomeShelves.CardGap * s;
            foreach (var card in shelf.Order) SizeCard(card, s);
        }
    }

    private static void SizeCard(HomeCard card, double s)
    {
        bool wide = card.Clip.Shelf == LocalHomeShelf.Recent;
        double image = (wide ? LocalHomeShelves.LandscapeImage : LocalHomeShelves.PosterImage) * s;
        card.Element.Width = card.Button.Width = (wide ? LocalHomeShelves.LandscapeWidth : LocalHomeShelves.PosterWidth) * s;
        card.Element.MinHeight = image + (LocalHomeShelves.CaptionGap + LocalHomeShelves.CaptionHeight) * s;
        card.Button.Height = image;
        card.Button.CornerRadius = new CornerRadius(LocalHomeShelves.CardRadius * s);
        foreach (var layer in card.Artwork) layer.CornerRadius = card.Button.CornerRadius;
        card.Outline.CornerRadius = card.Button.CornerRadius;
        card.Outline.BorderThickness = new Thickness(2 * s);
        card.Header.FontSize = 22 * s;
        card.Header.Margin = new Thickness(0, LocalHomeShelves.CaptionGap * s, 0, 4 * s);
        card.Subtitle.FontSize = 18 * s;
        if (card.Badge is { } badge)
        {
            badge.Margin = new Thickness(16 * s, 14 * s, 0, 0);
            badge.Padding = new Thickness(10 * s, 4 * s, 10 * s, 4 * s);
            badge.CornerRadius = new CornerRadius(6 * s);
        }
        if (card.Overlay is { } overlay)
        {
            overlay.FontSize = (wide ? 16 : 24) * s;
            if (!wide) overlay.Margin = new Thickness(14 * s, 0, 14 * s, 14 * s);
        }
    }

    private static void PaintCard(HomeCard card)
    {
        bool focused = card.Hovered || card.Button.FocusState != FocusState.Unfocused;
        card.Outline.BorderBrush = focused ? White : Neutral;
        card.Transform.ScaleX = card.Transform.ScaleY = focused ? 1.08 : 1;
    }

    private static int FindCard(HomeShelf row, DependencyObject? focused) =>
        row.Order.FindIndex(card => ReferenceEquals(card.Button, focused));

    private bool NavigateHomeRows(DependencyObject? focused, VirtualKey key)
    {
        if (_homeRows is not { } rows || _welcome is not { } welcome) return false;
        if (ReferenceEquals(focused, welcome.Open) && key == VirtualKey.Down)
            return FocusShelf(rows.Recent) || FocusShelf(rows.Added);
        var row = rows.Recent;
        int index = FindCard(row, focused);
        if (index < 0) { row = rows.Added; index = FindCard(row, focused); }
        if (index < 0) return false;
        switch (key)
        {
            case VirtualKey.Left:
                if (index == 0) SelectedRailButton().Focus(FocusState.Keyboard);
                else FocusCard(row.Order[index - 1]);
                return true;
            case VirtualKey.Right:
                if (index + 1 < row.Order.Count) FocusCard(row.Order[index + 1]);
                return true;
            case VirtualKey.Up:
                if (ReferenceEquals(row, rows.Recent) || !FocusShelf(rows.Recent))
                    welcome.Open.Focus(FocusState.Keyboard);
                return true;
            case VirtualKey.Down:
                if (ReferenceEquals(row, rows.Recent)) FocusShelf(rows.Added);
                return true;
            default:
                return false;
        }
    }

    private static bool FocusShelf(HomeShelf row)
    {
        int keyIndex = row.LastIdentity is { } identity && row.ByIdentity.TryGetValue(identity, out var remembered)
            ? row.Order.IndexOf(remembered) : -1;
        int index = LocalHomeShelves.RememberedIndex(keyIndex, row.LastIndex, row.Order.Count);
        return index >= 0 && FocusCard(row.Order[index]);
    }

    private static bool FocusCard(HomeCard card)
    {
        if (!card.Button.Focus(FocusState.Keyboard)) return false;
        card.Button.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        return true;
    }
}
