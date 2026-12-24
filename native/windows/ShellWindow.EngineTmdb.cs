#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;

namespace Viora.WinUI;

// The stable home's last two rows, from TMDB: 热门人物 (round 160 portraits, name and
// department) and 播出平台 (300×170 network logos on light grey). A person opens their
// work, a network its shows, as a poster grid; titles on this server open their detail.
internal sealed partial class ShellWindow
{
    private const double HomeRowsWidth = 1920 - 176;

    private void AppendTmdbRows(LegacyPopulatedHomeSurface home, HomePage page)
    {
        if (page.People.Count > 0)
            home.AppendRow(ScaledRow(home, TmdbRow("热门人物", page.People.Select(PersonButton))));
        if (page.Networks.Count > 0)
            home.AppendRow(ScaledRow(home, TmdbRow("播出平台", page.Networks.Select(NetworkButton))));
    }

    /// <summary>Design-unit content scaled like the rails around it (ShellLayout.Scale), 36 apart.</summary>
    private static Viewbox ScaledRow(FrameworkElement home, FrameworkElement content)
    {
        content.Width = HomeRowsWidth;
        var box = new Viewbox { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Child = content };
        void Fit()
        {
            var s = ShellLayout.Scale(home.XamlRoot?.Size.Width ?? home.ActualWidth);
            if (s <= 0) return;
            box.Width = HomeRowsWidth * s;
            box.Margin = new Thickness(0, 36 * s, 0, 0);
        }
        Fit();
        home.SizeChanged += (_, _) => Fit();
        home.Loaded += (_, _) => Fit();
        return box;
    }

    private static FrameworkElement TmdbRow(string heading, IEnumerable<Button> buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24 };
        foreach (var button in buttons) row.Children.Add(button);
        return new StackPanel
        {
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = heading, FontFamily = BodyFont, FontSize = 28, FontWeight = new() { Weight = 700 }, Foreground = Brush(0xEBFFFFFF) },
                new ScrollViewer
                {
                    Content = row, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                    VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false,
                    Padding = new Thickness(0, 8, 0, 8),
                },
            },
        };
    }

    private Button PersonButton(TmdbPerson person)
    {
        var image = new Image { Stretch = Stretch.UniformToFill };
        var art = new Border { Width = 160, Height = 160, CornerRadius = new CornerRadius(80), Background = Brush(0xFF1F2433), Child = image };
        var body = new StackPanel { Spacing = 6, Width = 180 };
        body.Children.Add(art);
        art.HorizontalAlignment = HorizontalAlignment.Center;
        body.Children.Add(new TextBlock
        {
            Text = person.Name, FontFamily = BodyFont, FontSize = 20, Foreground = Brush(0xE0FFFFFF), Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (!string.IsNullOrEmpty(person.Role))
            body.Children.Add(new TextBlock
            {
                Text = person.Role, FontFamily = BodyFont, FontSize = 16, Foreground = Brush(0x8CFFFFFF),
                HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            });
        var button = CardButton(body, art);
        button.Click += (_, _) => ShowEngineCards(person.Name, "参与的作品", () => Engine.PersonCredits(person.Id));
        if (person.ProfilePath is { Length: > 0 } path) _ = TmdbPicture(image, path, "w185", 185);
        return button;
    }

    private Button NetworkButton(TmdbNetwork network)
    {
        var image = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(40, 30, 40, 30) };
        var art = new Border { Width = 300, Height = 170, CornerRadius = new CornerRadius(16), Background = Brush(0xFFF2F2F5), Child = image };
        var button = CardButton(art, art);
        AutomationName(button, network.Name);
        button.Click += (_, _) => ShowEngineCards(network.Name, "正在播出的剧", () => Engine.NetworkTitles(network.Id));
        _ = TmdbPicture(image, network.LogoPath, "w300", 300);
        return button;
    }

    private static void AutomationName(Button button, string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);

    private static Button CardButton(UIElement body, Border art)
    {
        var button = new Button
        {
            Content = body, Padding = new Thickness(0), Background = Brush(0x00000000), BorderThickness = new Thickness(0),
        };
        button.GotFocus += (_, _) => { art.BorderBrush = White; art.BorderThickness = new Thickness(3); };
        button.LostFocus += (_, _) => art.BorderThickness = new Thickness(0);
        return button;
    }

    private async Task TmdbPicture(Image image, string path, string size, int width)
    {
        var file = await EngineImages.File($"tmdb|{path}|{size}", () => Task.FromResult<PlaybackRequest?>(
            new PlaybackRequest(Engine.TmdbImage(path, size), [])));
        if (file is not null) image.Source = Bitmap(file, width);
    }

    /// <summary>TMDB titles as a poster grid over the current page; Esc comes back.</summary>
    private void ShowEngineCards(string title, string subtitle, Func<Task<List<HomeTile>>> read)
    {
        int generation = ++_enginePageGeneration;
        var column = new StackPanel { Spacing = 12 };
        column.Children.Add(Heading(title));
        var status = Muted("正在读取…", 22);
        column.Children.Add(status);
        MountEnginePage(column);
        GoDeeper(() => ClearEnginePage());
        _ = Fill();

        async Task Fill()
        {
            List<HomeTile> tiles;
            try { tiles = await read(); }
            catch (Exception failure) when (failure is EngineException or InvalidOperationException)
            {
                if (generation == _enginePageGeneration) status.Text = EngineTrialSession.Describe(failure);
                return;
            }
            if (generation != _enginePageGeneration) return;
            status.Text = tiles.Count == 0 ? "TMDB 上没有找到" : $"{subtitle} · {tiles.Count} 部";
            var grid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 248, ItemHeight = 440, Margin = new Thickness(0, 24, 0, 0) };
            foreach (var tile in tiles) grid.Children.Add(TileButton(tile));
            column.Children.Add(grid);
            if (grid.Children.FirstOrDefault() is Control first) FocusOnLoad(first);
        }
    }

    private Button TileButton(HomeTile tile)
    {
        var (title, subtitle, _) = TileText(tile);
        var image = new Image { Stretch = Stretch.UniformToFill };
        var art = new Border { Width = 220, Height = 330, CornerRadius = new CornerRadius(14), Background = Brush(0xFF172336), Child = image };
        var caption = new StackPanel { Spacing = 4, Width = 220, Margin = new Thickness(0, 12, 0, 0) };
        caption.Children.Add(new TextBlock { Text = title, FontFamily = BodyFont, FontSize = 20, Foreground = Brush(0xE0FFFFFF), TextTrimming = TextTrimming.CharacterEllipsis });
        var onServer = tile is HomeTile.Card { OnServer: not null };
        var line = string.Join(" · ", new[] { subtitle, onServer ? "媒体库已有" : null }.Where(s => !string.IsNullOrEmpty(s)));
        if (line.Length > 0)
            caption.Children.Add(new TextBlock { Text = line, FontFamily = BodyFont, FontSize = 17, Foreground = Brush(0x8CFFFFFF), TextTrimming = TextTrimming.CharacterEllipsis });
        var body = new StackPanel();
        body.Children.Add(art);
        body.Children.Add(caption);
        var button = CardButton(body, art);
        button.Click += (_, _) => OpenEngineDetail(tile, Brush(0xFF172336));
        if (tile is HomeTile.Card { Value.PosterPath: { Length: > 0 } poster }) _ = TmdbPicture(image, poster, "w342", 342);
        return button;
    }
}
#endif
