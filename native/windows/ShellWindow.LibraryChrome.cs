using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private sealed record LibraryChrome(Grid Header, TextBlock Title, Button Add, Border Empty,
        StackPanel Message, TextBlock EmptyTitle, TextBlock EmptyBody);
    private LibraryChrome? _libraryChrome;

    private Button MountLibraryChrome()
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
        header.Children.Add(title);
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
        var add = AddServerDrafts(header, count => empty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed);
        add.FontFamily = ChromeBold;
        add.FontWeight = new() { Weight = 700 };
        add.Style = (Style)Application.Current.Resources["VioraShellChromeButton"];
        void Paint() =>
            (add.Background, add.Foreground, add.BorderBrush) = add.FocusState == FocusState.Unfocused
                ? (SearchIdle, White, ChromeBorder) : (White, RailFocusInk, Neutral);
        add.GotFocus += (_, _) => Paint();
        add.LostFocus += (_, _) => Paint();
        Paint();
        _libraryChrome = new(header, title, add, empty, message, emptyTitle, emptyBody);
        return add;
    }

    private void LayoutLibraryChrome(double scale)
    {
        if (_libraryChrome is not { } ui) return;
        // v0.17.8 LibraryPage h1, 40 gap, 1000-wide Glass and 44 inset.
        ui.Title.FontSize = 48 * scale;
        ui.Title.Margin = new Thickness(0, 0, 24 * scale, 0);
        ui.Add.FontSize = 24 * scale;
        ui.Add.MinHeight = 64 * scale;
        ui.Add.Padding = new Thickness(28 * scale, 0, 28 * scale, 0);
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
