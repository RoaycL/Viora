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

// 资源库 and the pages under it, in the stable app's layout:
//   资源库: title, "N 台服务器 · 电影 · 剧集", 添加服务器 / 测速全部, four server cards a row;
//   a server: 继续观看, 媒体库 (wide cards), 最新 · <library> rows;
//   a library: title, count, sort chips, poster grid.
// 观看记录 / 收藏 / 搜索 reuse the poster grid. Esc goes back one page.
internal sealed partial class ShellWindow
{
    private Grid? _enginePage;
    private readonly Stack<Action> _engineBack = new();
    private int _enginePageGeneration;

    /// <summary>
    /// Puts an engine page over the shell content (the rail stays on top). Pages are laid
    /// out on the stable app's 1920-wide design canvas and scaled to the window like the
    /// rest of the shell. <paramref name="scrolls"/>: wrap in a page scroller.
    /// </summary>
    private Grid MountEnginePage(FrameworkElement content, bool scrolls = true)
    {
        ClearEnginePage(keepBack: true);
        var page = new Grid { Background = Brush(ShellLayout.Background) };
        page.Children.Add(CreateLibraryAmbient());
        var canvas = new Grid();
        page.Children.Add(new Viewbox { Stretch = Stretch.Fill, Child = canvas });
        void Fit(double width, double height)
        {
            if (width <= 0 || height <= 0) return;
            var s = ShellLayout.Scale(width);
            canvas.Width = width / s;
            canvas.Height = height / s;
        }
        Fit(_root.ActualWidth, _root.ActualHeight);
        page.SizeChanged += (_, e) => Fit(e.NewSize.Width, e.NewSize.Height);
        var padding = new Thickness(ShellLayout.ContentLeft, ShellLayout.PageTop, ShellLayout.SafeRight, scrolls ? 160 : 24);
        content.Margin = padding;
        if (scrolls)
        {
            canvas.Children.Add(new ScrollViewer
            {
                Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                IsTabStop = false,
            });
        }
        else canvas.Children.Add(content);
        _view.Visibility = Visibility.Collapsed;
        _welcomeBackdrop.Visibility = Visibility.Collapsed;
        int railIndex = _root.Children.IndexOf(_railShade);
        _root.Children.Insert(Math.Max(0, railIndex), page);
        _enginePage = page;
        return page;
    }

    private void ClearEnginePage(bool keepBack = false)
    {
        if (!keepBack) { _engineBack.Clear(); _enginePageGeneration++; }
        if (_enginePage is null) return;
        if (_populatedDetail is { } detail && _populatedHome is null && _engineHome is null)
        {
            _root.Children.Remove(detail);
            _populatedDetail = null;
            _returnPosterFocus = null;
        }
        _root.Children.Remove(_enginePage);
        _enginePage = null;
        if (_engineHome is { } home)
        {
            // A person's work or a network's shows lay over 首页: back on the card they came from.
            if (!keepBack) home.FocusLast(_keyboard ? FocusState.Keyboard : FocusState.Programmatic);
            return;
        }
        _view.Visibility = Visibility.Visible;
    }

    /// <summary>Esc / Back inside the engine pages; false at the first page (the shell takes over).</summary>
    private bool EngineBack()
    {
        if (_engineBack.Count == 0) return false;
        _engineBack.Pop()();
        return true;
    }

    private void GoDeeper(Action back) => _engineBack.Push(back);

    /// <summary>Focus moves into the page once it is in the tree (before that, Focus does nothing and the rail keeps it).</summary>
    private void FocusOnLoad(Control target)
    {
        var state = _keyboard ? FocusState.Keyboard : FocusState.Programmatic;
        if (target.IsLoaded) { target.Focus(state); return; }
        target.Loaded += Once;
        void Once(object sender, RoutedEventArgs e)
        {
            target.Loaded -= Once;
            target.Focus(state);
        }
    }

    private static TextBlock Heading(string text, double size = 56) => new()
    {
        Text = text, FontFamily = ChromeBold, FontWeight = new() { Weight = 900 }, FontSize = size,
        Foreground = White, CharacterSpacing = 42, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private TextBlock Muted(string text, double size = 20) => new()
    {
        Text = text, FontFamily = BodyFont, FontSize = size, Foreground = Brush(0x8CFFFFFF),
        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
    };

    private Button Pill(string text, Action click, bool primary = false)
    {
        var button = new Button
        {
            Content = text, FontFamily = ChromeBold, FontSize = 20, Height = 56, CornerRadius = new CornerRadius(28),
            Padding = new Thickness(28, 0, 28, 0), BorderBrush = ChromeBorder,
            Background = primary ? White : SearchIdle, Foreground = primary ? RailFocusInk : White,
        };
        button.GotFocus += (_, _) => { button.Background = White; button.Foreground = RailFocusInk; };
        button.LostFocus += (_, _) => { if (!primary) { button.Background = SearchIdle; button.Foreground = White; } };
        button.Click += (_, _) => click();
        return button;
    }

    // ---- 资源库: the server cards ----

    /// <summary>资源库 with the engine: saved servers as cards. Without any, the stable app's empty state.</summary>
    private void ShowEngineLibrary()
    {
        var servers = Engine.Servers();
        var column = new StackPanel { Spacing = 40 };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24 };
        header.Children.Add(Heading("资源库"));
        int movies = servers.Sum(s => s.MovieCount ?? 0), series = servers.Sum(s => s.SeriesCount ?? 0);
        if (servers.Length > 0)
            header.Children.Add(Muted($"{servers.Length} 台服务器" + (movies + series > 0 ? $" · 电影 {movies:N0} · 剧集 {series:N0}" : "")));
        var add = Pill("＋ 添加服务器", () => OpenEngine(EngineMode.Library));
        header.Children.Add(add);
        column.Children.Add(header);
        var status = Muted("");
        Button? firstCard = null;
        if (servers.Length == 0)
        {
            var empty = new Border
            {
                Background = ChromeGlass, BorderBrush = ChromeBorder, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(24), Padding = new Thickness(48), HorizontalAlignment = HorizontalAlignment.Left,
                Child = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = "还没有媒体服务器", FontFamily = ChromeBold, FontSize = 32, Foreground = White },
                        Muted("添加 Emby、Jellyfin、Plex 或飞牛影视服务器后，片子会显示在这里。"),
                    },
                },
            };
            column.Children.Add(empty);
        }
        else
        {
            var grid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 412, ItemHeight = 248 };
            foreach (var record in servers)
            {
                var card = ServerCard(record, status);
                firstCard ??= card;
                grid.Children.Add(card);
            }
            column.Children.Add(grid);
            column.Children.Add(status);
            column.Children.Add(Muted("单击进入 · 右键：测速和切换线路、WebDAV 同步、删除", 18));
        }
        AddLocalVideos(column);
        MountEnginePage(column);
        FocusOnLoad(firstCard ?? add);
        _pageFocus = firstCard ?? add;
    }

    private Button ServerCard(ServerRecord record, TextBlock status)
    {
        string kind = record.Kind switch
        {
            ServerKind.Emby => "EMBY", ServerKind.Jellyfin => "JELLYFIN", ServerKind.Plex => "PLEX", _ => "飞牛影视",
        };
        bool current = record.Id == Engine.ServerId;
        var dot = new Border
        {
            Width = 10, Height = 10, CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center,
            Background = Brush(current ? 0xFF4ADE80u : 0x59FFFFFFu),
        };
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition());
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.Children.Add(new Border
        {
            Background = Brush(0x1AFFFFFF), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 3, 8, 3),
            Child = new TextBlock { Text = kind, FontFamily = BodyFont, FontSize = 16, CharacterSpacing = 60, Foreground = Brush(0xB3FFFFFF) },
        });
        var ago = Muted(Ago(record.LastAccessMs), 16);
        Grid.SetColumn(ago, 1);
        ago.HorizontalAlignment = HorizontalAlignment.Right;
        ago.Margin = new Thickness(0, 0, 10, 0);
        top.Children.Add(ago);
        Grid.SetColumn(dot, 2);
        top.Children.Add(dot);
        var name = record.Name.Length > 0 ? record.Name : record.Username;
        var body = new Grid { RowSpacing = 8 };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition());
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.Children.Add(top);
        var title = new TextBlock { Text = name, FontFamily = ChromeBold, FontSize = 28, Foreground = White, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 12, 0, 0) };
        Grid.SetRow(title, 1);
        body.Children.Add(title);
        var note = Muted(record.Note is { Length: > 0 } n ? n : $"{record.Username} · {record.Lines.Length} 条线路", 18);
        note.TextWrapping = TextWrapping.NoWrap;
        note.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetRow(note, 2);
        body.Children.Add(note);
        var counts = new TextBlock
        {
            FontFamily = BodyFont, FontSize = 18, Foreground = Brush(0xBFFFFFFF),
            Text = $"电影 {(record.MovieCount is { } m ? m.ToString("N0") : "—")}    剧集 {(record.SeriesCount is { } c ? c.ToString("N0") : "—")}",
        };
        Grid.SetRow(counts, 4);
        body.Children.Add(counts);
        var card = new Button
        {
            Content = body, Width = 384, Height = 220, Padding = new Thickness(26, 22, 26, 20),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            CornerRadius = new CornerRadius(24), BorderThickness = new Thickness(1), BorderBrush = Brush(0x26FFFFFF),
            Background = Brush(0x14FFFFFF),
        };
        card.GotFocus += (_, _) => card.Background = Brush(0x29FFFFFF);
        card.LostFocus += (_, _) => card.Background = Brush(0x14FFFFFF);
        card.Click += (_, _) => _ = OpenEngineServer(record, status);
        card.RightTapped += (_, _) => OpenEngine(EngineMode.Library);
        return card;
    }

    private static string Ago(long? ms)
    {
        if (ms is not { } at) return "";
        var span = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(at);
        return span.TotalMinutes < 1 ? "刚刚" : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} 分钟前"
            : span.TotalDays < 1 ? $"{(int)span.TotalHours} 小时前" : $"{(int)span.TotalDays} 天前";
    }

    /// <summary>The local videos of the preview shell stay under the servers.</summary>
    private void AddLocalVideos(StackPanel column)
    {
        var add = Pill("添加本地视频", () => { }, false);
        add.IsEnabled = !_choosingLibraryFile;
        _localLibraryAdd = add;
        column.Children.Add(Muted("本地视频", 24));
        var row = new StackPanel { Spacing = 8 };
        row.Children.Add(add);
        foreach (var path in _library.Paths)
        {
            var open = new Button { Content = System.IO.Path.GetFileName(path), FontFamily = BodyFont, Background = Brush(0x14FFFFFF) };
            open.Click += (_, _) => OpenPlayer(path);
            row.Children.Add(open);
        }
        column.Children.Add(row);
        add.Click += async (_, _) => await ChooseLocalVideo(add);
    }

    // ---- a server ----

    private async Task OpenEngineServer(ServerRecord record, TextBlock status)
    {
        int generation = _enginePageGeneration;
        status.Text = $"正在连接「{(record.Name.Length > 0 ? record.Name : record.Username)}」…";
        MediaLibrary[]? libraries;
        try { libraries = await Engine.OpenServer(record.Id); }
        catch (Exception e) { status.Text = EngineTrialSession.Describe(e); return; }
        if (generation != _enginePageGeneration || _selected != ShellPage.Library) return;
        if (libraries is null)
        {
            status.Text = "这台服务器没有保存的密码，右键它重新登录。";
            return;
        }
        GoDeeper(ShowEngineLibrary);
        ShowEngineServer(record, libraries);
    }

    private void ShowEngineServer(ServerRecord record, MediaLibrary[] libraries)
    {
        int generation = _enginePageGeneration;
        var column = new StackPanel { Spacing = 36 };
        column.Children.Add(Heading(record.Name.Length > 0 ? record.Name : record.Username));
        var resumeSlot = new StackPanel();
        column.Children.Add(resumeSlot);
        Button? firstLibrary = null;
        if (libraries.Length > 0)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 28 };
            foreach (var library in libraries)
            {
                var card = LibraryCard(library, () => { GoDeeper(() => ShowEngineServer(record, libraries)); _ = OpenEngineLibrary(library); });
                firstLibrary ??= card;
                row.Children.Add(card);
            }
            column.Children.Add(new StackPanel
            {
                Spacing = 20,
                Children =
                {
                    new TextBlock { Text = "媒体库", FontFamily = BodyFont, FontSize = 28, FontWeight = new() { Weight = 600 }, Foreground = Brush(0xEBFFFFFF) },
                    new ScrollViewer
                    {
                        Content = row, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                        VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false,
                        Padding = new Thickness(0, 8, 0, 8),
                    },
                },
            });
        }
        else column.Children.Add(Muted("这个账号没有可见的媒体库"));
        var latestSlots = libraries.Take(8).Select(_ => new StackPanel()).ToArray();
        foreach (var slot in latestSlots) column.Children.Add(slot);
        // The stable server page: 继续观看, then 媒体库, then the 最新 rows.
        column.Children.Remove(resumeSlot);
        column.Children.Insert(1, resumeSlot);
        MountEnginePage(column);
        if (firstLibrary is not null) FocusOnLoad(firstLibrary);
        _ = Fill();

        async Task Fill()
        {
            try
            {
                var resume = await Engine.ResumeItems(20);
                if (generation != _enginePageGeneration) return;
                if (resume.Length > 0) resumeSlot.Children.Add(ItemRail("继续观看", resume));
                for (int i = 0; i < latestSlots.Length; i++)
                {
                    var items = await Engine.Latest(libraries[i].Id, 20);
                    if (generation != _enginePageGeneration) return;
                    if (items.Length > 0) latestSlots[i].Children.Add(ItemRail($"最新 · {libraries[i].Name}", items));
                }
            }
            catch (Exception e)
            {
                if (generation == _enginePageGeneration) resumeSlot.Children.Add(Muted(EngineTrialSession.Describe(e)));
            }
        }
    }

    /// <summary>The stable server page's wide library card: the library's picture (when the server has one) and its name.</summary>
    private Button LibraryCard(MediaLibrary library, Action open)
    {
        var palette = LegacyMediaPosterRail.CatalogNoCoverPalette(library.Id);
        var image = new Image { Stretch = Stretch.UniformToFill };
        var shade = new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new(0.5, 0), EndPoint = new(0.5, 1),
                GradientStops = { new GradientStop { Offset = 0, Color = Windows.UI.Color.FromArgb(0, 0, 0, 0) }, new GradientStop { Offset = 1, Color = Windows.UI.Color.FromArgb(0xB3, 0, 0, 0) } },
            },
        };
        var name = new TextBlock
        {
            Text = library.Name, FontFamily = ChromeBold, FontSize = 28, Foreground = White, Margin = new Thickness(24, 0, 24, 20),
            VerticalAlignment = VerticalAlignment.Bottom, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var art = new Grid { Background = Brush(palette switch { 0 => 0xFF1E2A44u, 1 => 0xFF2A1E3Fu, 2 => 0xFF1E3A36u, _ => 0xFF3A2A1Eu }) };
        art.Children.Add(image);
        art.Children.Add(shade);
        // As the stable card: server-made library pictures carry the name already.
        if (string.IsNullOrEmpty(library.PrimaryImageTag)) art.Children.Add(name);
        var card = new Button
        {
            Content = art, Width = 400, Height = 225, Padding = new Thickness(0), CornerRadius = new CornerRadius(16),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            BorderThickness = new Thickness(2), BorderBrush = Brush(0x00FFFFFF),
        };
        card.GotFocus += (_, _) => card.BorderBrush = White;
        card.LostFocus += (_, _) => card.BorderBrush = Brush(0x00FFFFFF);
        card.Click += (_, _) => open();
        _ = Paint();
        return card;

        async Task Paint()
        {
            if (string.IsNullOrEmpty(library.PrimaryImageTag)) return;
            var path = await EngineImages.File($"{library.Id}|library|{library.PrimaryImageTag}|800",
                () => Engine.LibraryImageRequest(library, 800));
            if (path is not null) image.Source = Bitmap(path, 800);
            else if (!art.Children.Contains(name)) art.Children.Add(name);
        }
    }

    /// <summary>
    /// A poster row of server titles (the stable FocusRow: heading, 220-wide posters with
    /// title and year); a poster opens the detail page. Drawn in design units, so the
    /// page's canvas scaling applies once.
    /// </summary>
    private FrameworkElement ItemRail(string heading, MediaItem[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 28 };
        foreach (var item in items) row.Children.Add(PosterButton(item));
        return new StackPanel
        {
            Spacing = 20,
            Children =
            {
                new TextBlock { Text = heading, FontFamily = BodyFont, FontSize = 28, FontWeight = new() { Weight = 600 }, Foreground = Brush(0xEBFFFFFF) },
                new ScrollViewer
                {
                    Content = row, HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                    VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false,
                    Padding = new Thickness(0, 6, 0, 6),
                },
            },
        };
    }

    private Button PosterButton(MediaItem item)
    {
        var (title, subtitle, _) = TileText(new HomeTile.Item(item));
        var image = new Image { Stretch = Stretch.UniformToFill };
        var art = new Border { Width = 220, Height = 330, CornerRadius = new CornerRadius(14), Background = Brush(0xFF172336), Child = image };
        var caption = new StackPanel { Spacing = 4, Width = 220, Margin = new Thickness(0, 12, 0, 0) };
        caption.Children.Add(new TextBlock { Text = title, FontFamily = BodyFont, FontSize = 20, Foreground = Brush(0xE0FFFFFF), TextTrimming = TextTrimming.CharacterEllipsis });
        if (!string.IsNullOrEmpty(subtitle))
            caption.Children.Add(new TextBlock { Text = subtitle, FontFamily = BodyFont, FontSize = 17, Foreground = Brush(0x8CFFFFFF), TextTrimming = TextTrimming.CharacterEllipsis });
        var body = new StackPanel();
        body.Children.Add(art);
        body.Children.Add(caption);
        var button = new Button
        {
            Content = body, Padding = new Thickness(0), Background = Brush(0x00000000), BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(14),
        };
        button.GotFocus += (_, _) => { art.BorderBrush = White; art.BorderThickness = new Thickness(3); };
        button.LostFocus += (_, _) => art.BorderThickness = new Thickness(0);
        button.Click += (_, _) => OpenEngineDetail(new HomeTile.Item(item), Brush(0xFF172336));
        _ = Paint();
        return button;

        async Task Paint()
        {
            if (await EngineImages.File(item, HomePosterWidth) is { } path) image.Source = Bitmap(path, (int)HomePosterWidth);
        }
    }

    // ---- a library: the poster grid ----

    private enum GridSort { Added, Name, Year, Rating }

    private async Task OpenEngineLibrary(MediaLibrary library)
    {
        int generation = _enginePageGeneration;
        var loading = new StackPanel { Spacing = 24, Children = { Heading(library.Name), Muted("正在读取…") } };
        MountEnginePage(loading);
        try
        {
            var items = await Engine.Items(library.Id);
            if (generation != _enginePageGeneration) return;
            ShowEngineGrid(library.Name, items, sortable: true);
        }
        catch (Exception e)
        {
            if (generation == _enginePageGeneration) ((TextBlock)loading.Children[1]).Text = EngineTrialSession.Describe(e);
        }
    }

    /// <summary>
    /// A poster wall, as the stable library grid: title, count, sort chips (library only),
    /// then 220-wide posters that load as they scroll into view.
    /// </summary>
    private void ShowEngineGrid(string title, IReadOnlyList<MediaItem> items, bool sortable, string? subtitle = null, FrameworkElement? extra = null, string? empty = null)
    {
        var layout = new Grid { RowSpacing = 28 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24 };
        header.Children.Add(Heading(title));
        header.Children.Add(Muted(subtitle ?? (items.Count == 0 ? "没有内容" : $"{items.Count} 部")));
        layout.Children.Add(header);
        if (extra is not null)
        {
            layout.Children.Add(extra);
            layout.RowDefinitions.Insert(0, new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(extra, 1);
        }
        if (items.Count == 0 && empty is not null)
        {
            var hint = Muted(empty, 22);
            hint.Margin = new Thickness(0, 80, 0, 0);
            Grid.SetRow(hint, extra is null ? 1 : 2);
            layout.Children.Add(hint);
        }
        var grid = new GridView
        {
            SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true,
            ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(GridTemplate),
            Padding = new Thickness(0, 0, 0, 120),
        };
        Grid.SetRow(grid, extra is null ? 1 : 2);
        layout.Children.Add(grid);
        if (sortable && items.Count > 1)
        {
            var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(24, 0, 0, 0) };
            foreach (var (sort, label) in new[] { (GridSort.Added, "最近添加"), (GridSort.Name, "名称"), (GridSort.Year, "年份"), (GridSort.Rating, "评分") })
                chips.Children.Add(Pill(label, () => grid.ItemsSource = Sorted(items, sort)));
            header.Children.Add(chips);
        }
        grid.ItemsSource = sortable ? Sorted(items, GridSort.Added) : items.ToList();
        grid.ContainerContentChanging += OnGridPoster;
        grid.ItemClick += (_, e) => { if (e.ClickedItem is MediaItem item) OpenEngineDetail(new HomeTile.Item(item), Brush(0xFF172336)); };
        MountEnginePage(layout, scrolls: false);
        if (extra is null)
            grid.Loaded += (_, _) =>
            {
                if (grid.ContainerFromIndex(0) is Control first) first.Focus(_keyboard ? FocusState.Keyboard : FocusState.Programmatic);
                else grid.Focus(FocusState.Programmatic);
            };
    }

    // ---- 观看记录 / 收藏 / 搜索 ----

    /// <summary>Signs in with what was saved when no server is open yet; false (and a hint on the page) when that can't be done.</summary>
    private async Task<bool> EngineReady(StackPanel page)
    {
        if (Engine.ServerId is not null) return true;
        if (Engine.LastServer() is not null && await Engine.Resume() is not null) return true;
        page.Children.Add(Muted("还没有登录媒体服务器。到「资源库」点「添加服务器」。"));
        return false;
    }

    private async Task ShowEngineCollection(ShellPage page, string title, Func<Task<MediaItem[]>> read,
        Func<MediaItem[], string> subtitle, string empty)
    {
        int generation = _enginePageGeneration;
        var loading = new StackPanel { Spacing = 24, Children = { Heading(title), Muted("同步中…") } };
        MountEnginePage(loading);
        try
        {
            if (!await EngineReady(loading)) return;
            var items = await read();
            if (generation != _enginePageGeneration || _selected != page) return;
            ShowEngineGrid(title, items, sortable: false, subtitle(items), empty: empty);
        }
        catch (Exception e)
        {
            if (generation == _enginePageGeneration) ((TextBlock)loading.Children[1]).Text = EngineTrialSession.Describe(e);
        }
    }

    private void ShowEngineHistory() => _ = ShowEngineCollection(ShellPage.History, "观看记录", Engine.History,
        items => $"继续观看 {items.Count(i => i.UserData is { Played: false, PositionMs: > 0 })} · 最近看过 {items.Count(i => i.UserData is not { Played: false, PositionMs: > 0 })}",
        "还没有观看记录。看过的电影和剧集会出现在这里，下次从上次停下的地方接着看。");

    private void ShowEngineFavorites() => _ = ShowEngineCollection(ShellPage.Favorites, "收藏", Engine.Favorites,
        items => $"{items.Length} 部作品", "还没有收藏。在作品详情页点「收藏」，就会出现在这里。");

    /// <summary>搜索: one box (片名、拼音或首字母), results across every saved server as a poster wall.</summary>
    private void ShowEngineSearch(string query = "", IReadOnlyList<MediaItem>? found = null, string? note = null)
    {
        var box = new TextBox
        {
            Text = query, PlaceholderText = "搜索片名、拼音或首字母", FontFamily = BodyFont, FontSize = 26,
            Height = 64, Width = 720, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(32),
            Padding = new Thickness(28, 14, 28, 0), Background = SearchIdle, Foreground = White, BorderBrush = ChromeBorder,
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            var text = box.Text.Trim();
            if (text.Length > 0) _ = RunSearch(text);
        };
        var items = found ?? [];
        ShowEngineGrid("搜索", items, sortable: false,
            found is null ? "输入后按回车" : items.Count == 0 ? $"没有找到「{query}」" : $"「{query}」· {items.Count} 部" + (note is null ? "" : $" · {note}"),
            extra: box);
        FocusOnLoad(box);
        _pageFocus = box;
    }

    private async Task RunSearch(string query)
    {
        int generation = _enginePageGeneration;
        var page = new StackPanel();
        try
        {
            if (!await EngineReady(page)) { ShowEngineSearch(query, [], "还没有登录媒体服务器"); return; }
            var found = await Engine.Search(query);
            if (generation != _enginePageGeneration || _selected != ShellPage.Search) return;
            ShowEngineSearch(query, found, Engine.SearchMissed.Count > 0 ? $"没连上：{string.Join("、", Engine.SearchMissed)}" : null);
        }
        catch (Exception e)
        {
            if (generation == _enginePageGeneration) ShowEngineSearch(query, [], EngineTrialSession.Describe(e));
        }
    }

    private static List<MediaItem> Sorted(IReadOnlyList<MediaItem> items, GridSort sort) => sort switch
    {
        GridSort.Name => items.OrderBy(i => i.Name, StringComparer.CurrentCulture).ToList(),
        GridSort.Year => items.OrderByDescending(i => i.Year ?? 0).ToList(),
        GridSort.Rating => items.OrderByDescending(i => i.CommunityRating ?? 0).ToList(),
        _ => items.OrderByDescending(i => i.AddedMs ?? 0).ToList(),
    };

    private const string GridTemplate =
        "<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
        "<Grid Width=\"220\" RowSpacing=\"10\" Margin=\"0,0,28,28\"><Grid.RowDefinitions><RowDefinition Height=\"330\"/><RowDefinition Height=\"Auto\"/><RowDefinition Height=\"Auto\"/></Grid.RowDefinitions>" +
        "<Border CornerRadius=\"14\" Background=\"#FF172336\"><Image Stretch=\"UniformToFill\"/></Border>" +
        "<TextBlock Grid.Row=\"1\" FontSize=\"20\" Foreground=\"#E0FFFFFF\" TextTrimming=\"CharacterEllipsis\" FontFamily=\"ms-appx:///Assets/Fonts/MiSans-400.ttf#MiSans\"/>" +
        "<TextBlock Grid.Row=\"2\" FontSize=\"17\" Foreground=\"#8CFFFFFF\" TextTrimming=\"CharacterEllipsis\" FontFamily=\"ms-appx:///Assets/Fonts/MiSans-400.ttf#MiSans\"/>" +
        "</Grid></DataTemplate>";

    /// <summary>Phase 0: the title at once; phase 1: the poster, set only if the card still shows that title.</summary>
    private void OnGridPoster(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not Grid card || args.Item is not MediaItem item) return;
        var image = (Image)((Border)card.Children[0]).Child;
        if (args.InRecycleQueue) { image.Source = null; return; }
        if (args.Phase == 0)
        {
            image.Source = null;
            var (title, subtitle, _) = TileText(new HomeTile.Item(item));
            ((TextBlock)card.Children[1]).Text = title;
            var marks = new List<string?> { subtitle };
            if (item.UserData is { Played: true }) marks.Add("已看完");
            else if (item.UserData is { PositionMs: > 0 }) marks.Add("看过一部分");
            if (Engine.ServerOf(item) is { } on) marks.Add($"在「{Engine.ServerName(on)}」");
            ((TextBlock)card.Children[2]).Text = string.Join(" · ", marks.Where(m => !string.IsNullOrEmpty(m)));
            args.RegisterUpdateCallback(1, OnGridPoster);
            return;
        }
        var container = args.ItemContainer;
        _ = Load();
        async Task Load()
        {
            var path = await EngineImages.File(item, HomePosterWidth);
            if (path is not null && ReferenceEquals(container.Content, item)) image.Source = Bitmap(path, (int)HomePosterWidth);
        }
    }
}
#endif
