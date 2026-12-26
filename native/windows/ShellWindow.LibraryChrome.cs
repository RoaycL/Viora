using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using ThemeSettings = Microsoft.UI.System.ThemeSettings;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private sealed record LibraryChrome(Grid Header, TextBlock Title, TextBlock Summary, Button Add, Border Empty,
        StackPanel AddContent, Viewbox AddIcon, TextBlock AddLabel,
        StackPanel Message, TextBlock EmptyTitle, TextBlock EmptyBody);
    private LibraryChrome? _libraryChrome;

    private Button MountLibraryChrome(bool openHomeDraft)
    {
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock
        {
            Text = "资源库", VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, CharacterSpacing = 42,
            Foreground = White, FontFamily = ChromeBold, FontWeight = new() { Weight = 900 },
        };
        var heading = new Grid();
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var summary = new TextBlock
        {
            Visibility = Visibility.Collapsed, FontFamily = BodyFont, Foreground = Brush(0x8CFFFFFF),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(summary, 1);
        heading.Children.Add(title);
        heading.Children.Add(summary);
        header.Children.Add(heading);
        _view.Children.Add(header);
        var emptyTitle = new TextBlock
        {
            Text = "还没有媒体服务器", Foreground = White, FontFamily = ChromeBold, FontWeight = new() { Weight = 700 },
            TextWrapping = TextWrapping.Wrap,
        };
        var emptyBody = new TextBlock
        {
            Text = "当前原生预览可保存 Emby、Jellyfin、Plex 或飞牛影视的服务器草稿。实际连接尚未开放；也可以在下方添加并播放本地视频。",
            Foreground = Secondary, FontFamily = BodyFont, TextWrapping = TextWrapping.Wrap,
        };
        var message = new StackPanel();
        message.Children.Add(emptyTitle);
        message.Children.Add(emptyBody);
        var empty = new Border
        {
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = message,
            Background = ChromeGlass,
            BorderBrush = ChromeBorder,
        };
        _view.Children.Add(empty);
        Grid? ambient = null;
        ThemeSettings? ambientTheme = null;
        TypedEventHandler<ThemeSettings, object>? ambientThemeChanged = null;
        bool draftStoreAvailable = false;
        header.Loaded += (_, _) => UpdateAmbient();
        header.Unloaded += (_, _) =>
        {
            RetireAmbientTheme();
            RemoveAmbient();
        };
        var add = AddServerDrafts(header, count =>
        {
            draftStoreAvailable = count.HasValue;
            // Only locally saved drafts are known; do not imply server connectivity or media totals.
            summary.Text = count is > 0 ? $"{count} 个服务器草稿" : string.Empty;
            summary.Visibility = count is > 0 ? Visibility.Visible : Visibility.Collapsed;
            empty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateAmbient();
        }, openHomeDraft);

        void RemoveAmbient()
        {
            if (ambient is null) return;
            _root.Children.Remove(ambient);
            ambient = null;
        }

        void RetireAmbientTheme()
        {
            var owner = ambientTheme;
            var changed = ambientThemeChanged;
            ambientTheme = null;
            ambientThemeChanged = null;
            if (owner is not null && changed is not null)
                owner.Changed -= changed;
        }

        bool AllowAmbientColors()
        {
            try
            {
                if (ambientTheme is null)
                {
                    var owner = ThemeSettings.CreateForWindowId(AppWindow.Id);
                    TypedEventHandler<ThemeSettings, object> changed = (_, _) =>
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            // A posted event cannot recreate old Library decorations.
                            if (ReferenceEquals(ambientTheme, owner)) UpdateAmbient();
                        });
                    owner.Changed += changed;
                    ambientTheme = owner;
                    ambientThemeChanged = changed;
                }
                return !ambientTheme.HighContrast;
            }
            catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException)
            {
                // A decoration is optional; an unavailable contrast read must not block the page.
                RetireAmbientTheme();
                return false;
            }
        }

        void UpdateAmbient()
        {
            // The Library owns its backdrop regardless of item count. A failed or pending
            // initial draft read still leaves the plain canvas, not a populated state.
            if (_exiting || !draftStoreAvailable || !header.IsLoaded ||
                _selected != ShellPage.Library || !IsDescendant(header, _view))
            {
                RetireAmbientTheme();
                RemoveAmbient();
                return;
            }
            if (!AllowAmbientColors())
            {
                RemoveAmbient();
                return;
            }
            int contentIndex = _root.Children.IndexOf(_view);
            if (ambient is not null || contentIndex < 0) return;
            ambient = CreateLibraryAmbient();
            _root.Children.Insert(contentIndex, ambient);
        }
        add.Style = (Style)Application.Current.Resources["VioraShellChromeButton"];
        // Decorative only: the existing Button owns its label, tab stop, and draft command.
        var label = new TextBlock
        {
            Text = AutomationProperties.GetName(add), FontFamily = ChromeBold, FontWeight = new() { Weight = 700 },
            VerticalAlignment = VerticalAlignment.Center,
        };
        var plus = new GeometryGroup();
        plus.Children.Add(new LineGeometry { StartPoint = new(6, 14), EndPoint = new(22, 14) });
        plus.Children.Add(new LineGeometry { StartPoint = new(14, 6), EndPoint = new(14, 22) });
        var glyph = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = plus, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        };
        var plate = new Canvas { Width = 28, Height = 28 };
        plate.Children.Add(glyph);
        var icon = new Viewbox { Child = plate, VerticalAlignment = VerticalAlignment.Center };
        var content = new StackPanel { Orientation = Orientation.Horizontal, IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(label, AccessibilityView.Raw);
        content.Children.Add(icon);
        content.Children.Add(label);
        add.Content = content;
        void Paint()
        {
            (add.Background, add.Foreground, add.BorderBrush) = add.FocusState == FocusState.Unfocused
                ? (SearchIdle, White, ChromeBorder) : (White, RailFocusInk, Neutral);
            label.Foreground = glyph.Stroke = add.Foreground;
        }
        add.GotFocus += (_, _) => Paint();
        add.LostFocus += (_, _) => Paint();
        Paint();
        _libraryChrome = new(header, title, summary, add, empty, content, icon, label, message, emptyTitle, emptyBody);
        return add;
    }

    private static Grid CreateLibraryAmbient()
    {
        // v0.17.8 LibraryPage._Ambient: alignment (0.7,-1)/(-0.6,1).
        // Flutter's circular radius is a fraction of the shortest viewport side.
        var layer = new Grid { IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(layer, AccessibilityView.Raw);
        var cool = MakeGlow(0x59788CFF, 0x00788CFF);
        var warm = MakeGlow(0x2EFF8CBE, 0x00FF8CBE);
        layer.Children.Add(new Border { Background = cool });
        layer.Children.Add(new Border { Background = warm });
        layer.SizeChanged += (_, args) =>
        {
            double w = args.NewSize.Width, h = args.NewSize.Height;
            double side = System.Math.Min(w, h);
            if (side <= 0) return;
            cool.Center = cool.GradientOrigin = new Windows.Foundation.Point(w * .85, 0);
            cool.RadiusX = cool.RadiusY = side * .9;
            warm.Center = warm.GradientOrigin = new Windows.Foundation.Point(w * .2, h);
            warm.RadiusX = warm.RadiusY = side * .8;
        };
        return layer;

        static RadialGradientBrush MakeGlow(uint center, uint edge)
        {
            var brush = new RadialGradientBrush { MappingMode = BrushMappingMode.Absolute };
            brush.GradientStops.Add(new GradientStop { Offset = 0, Color = Argb(center) });
            brush.GradientStops.Add(new GradientStop { Offset = 1, Color = Argb(edge) });
            return brush;
        }
    }

    private void LayoutLibraryChrome(double scale)
    {
        if (_libraryChrome is not { } ui) return;
        // v0.17.8 LibraryPage h1, 40 gap, 1000-wide Glass and 44 inset.
        ui.Title.FontSize = 48 * scale;
        ui.Summary.FontSize = 20 * scale;
        ui.Title.Margin = new Thickness(0, 0, 24 * scale, 0);
        ui.AddLabel.FontSize = 24 * scale;
        ui.AddIcon.Width = ui.AddIcon.Height = 28 * scale;
        ui.AddContent.Spacing = 12 * scale;
        ui.Add.MinHeight = 64 * scale;
        ui.Add.Padding = new Thickness(28 * scale, 0, 32 * scale, 0);
        ui.Add.CornerRadius = new CornerRadius(40 * scale);
        ui.Add.BorderThickness = new Thickness(scale);
        ui.Header.Margin = new Thickness(0, 0, 0, System.Math.Max(0, 40 * scale - _view.Spacing));
        ui.Empty.MaxWidth = 1000 * scale;
        ui.Empty.Padding = new Thickness(44 * scale);
        ui.Empty.CornerRadius = new CornerRadius(24 * scale);
        ui.Empty.BorderThickness = new Thickness(scale);
        ui.Message.Spacing = 16 * scale;
        ui.EmptyTitle.FontSize = 32 * scale;
        ui.EmptyBody.FontSize = 24 * scale;
        ui.EmptyBody.LineHeight = 38.4 * scale;
    }
}
