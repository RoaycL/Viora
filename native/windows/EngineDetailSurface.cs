#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;
using VirtualKey = Windows.System.VirtualKey;

namespace Viora.WinUI;

/// <summary>What stands over the buttons.</summary>
internal sealed record DetailWords(string Title)
{
    public ImageSource? Logo { get; init; }
    /// <summary>「剧名  S1E3」 or the original title.</summary>
    public string? Under { get; init; }
    public string Facts { get; init; } = "";
    public string? Tagline { get; init; }
    public string Overview { get; init; } = "";
    public int OverviewLines { get; init; } = 3;
    /// <summary>「整剧评分」 / 「单集评分」 over the ratings.</summary>
    public string? RatingScope { get; init; }
    public double? Library { get; init; }
    public double? Tmdb { get; init; }
    public IReadOnlyList<ExternalRating> Ratings { get; init; } = [];
}

/// <summary>One button of the first line; without a label it is round.</summary>
internal sealed record DetailButton(string Key, string Name, string? Icon, Action? Run, bool Round = false, bool Large = false);

/// <summary>
/// 详情 as the stable app draws it (lib/features/detail/detail_layout.dart, item_detail_page.dart,
/// source_widgets.dart, episode_catalog.dart, detail_panels.dart): the picture fills the first screen with
/// title, facts and buttons at its foot; seasons, episodes, 播放资源, 演职员 and 相似推荐 follow below.
/// </summary>
internal sealed class EngineDetailSurface : EngineRowsPage
{
    private const double Side = ShellLayout.SafeRight;
    private readonly StackPanel _words = new() { Width = 1000, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Grid _head;
    private readonly Grid _buttons = new() { Margin = new Thickness(-Side, 36, -Side, 0) };
    private readonly Dictionary<string, Grid> _slots = [];
    private readonly TextBlock _episodeNote = Note("");
    private readonly StackPanel _sourceHead = new() { Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(Side, 24, Side, 18) };
    private readonly Border _info = new() { Margin = new Thickness(Side, 28, Side, 12), Visibility = Visibility.Collapsed };
    private FrameworkElement? _panel;
    private Action<VirtualKey>? _panelKey;
    private Control? _beforePanel;
    private bool _open;
    private string? _group;

    public EngineDetailSurface(string seed) : base(Side, 0.5, seed)
    {
        _head = new Grid
        {
            Padding = new Thickness(Side, 72, Side, 56),
            Children = { new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Children = { _words, _buttons } } },
        };
        Column.Children.Add(_head);
        Column.Children.Add(new Border { Height = 48 });
        foreach (var id in new[] { "seasons", "jump", "episodes" }) Slot(id);
        _episodeNote.Margin = new Thickness(Side, 12, Side, 0);
        Column.Children.Add(_episodeNote);
        _episodeNote.Visibility = _sourceHead.Visibility = Visibility.Collapsed;
        Column.Children.Add(_sourceHead);
        foreach (var id in new[] { "groups", "sources", "more" }) Slot(id);
        Column.Children.Add(_info);
        foreach (var id in new[] { "cast", "similar" }) Slot(id, 24);
        Column.Children.Add(End());
        Order("buttons", "seasons", "jump", "episodes", "groups", "sources", "more", "cast", "similar");
    }

    private void Slot(string id, double top = 0)
    {
        _slots[id] = new Grid { Margin = new Thickness(0, top, 0, 0) };
        Column.Children.Add(_slots[id]);
    }

    private void Set(string id, Line? line)
    {
        if (line is null) RemoveRow(id, _slots[id]);
        else Put(line, _slots[id]);
        Order("buttons", "seasons", "jump", "episodes", "groups", "sources", "more", "cast", "similar");
    }

    public override bool HasOverlay => _panel is not null || base.HasOverlay;

    protected override void Fit(double width, double height)
    {
        _head.MinHeight = Math.Clamp(height * 0.68, 600, 1100);
        _words.Width = Math.Clamp(width - Side * 2, 0, 1000);
        if (_panel is Grid { Children: [_, FrameworkElement sheet] })
            FitPanel(sheet, width, height);
        _size = (width, height);
    }

    private (double Width, double Height) _size;

    private static void FitPanel(FrameworkElement sheet, double width, double height) =>
        (sheet.MaxWidth, sheet.MaxHeight) = (Math.Clamp(width - 80, 0, 1000), Math.Clamp(height - 80, 0, 900));

    public void Backdrop(MediaArt art) => Paint(art);

    private static TextBlock Note(string text)
    {
        var note = PlayerUi.Text(22, color: PlayerUi.TextTertiary);
        note.Text = text;
        note.HorizontalAlignment = HorizontalAlignment.Left;
        return note;
    }

    // ---- the top ----

    public void DetachLogo()
    {
        if (_words.Children.Count > 0 && _words.Children[0] is Image logo) logo.Source = null;
    }

    public void Say(DetailWords w)
    {
        _words.Children.Clear();
        if (w.Logo is not null)
            _words.Children.Add(new Image { Source = w.Logo, Stretch = Stretch.Uniform, MaxWidth = 640, Height = 160, HorizontalAlignment = HorizontalAlignment.Left });
        else
        {
            double size = w.Title.Length > 8 ? 72 : 100;
            var title = Words(w.Title, size, 0xFFFFFFFF, lines: 2, bold: true, height: 1.1);
            title.CharacterSpacing = (int)(2000 / size);
            _words.Children.Add(title);
        }
        if (w.Under is { Length: > 0 } under) Add(Words(under, 22, PlayerUi.TextSecondary, lines: 2), 12);
        if (w.Facts.Length > 0) Add(Words(w.Facts, 22, 0xD1FFFFFF), 22);
        Ratings(w);
        if (w.Tagline is { Length: > 0 } tagline)
        {
            var line = Words(tagline, 22, 0xFFFFFFFF, lines: 2);
            line.FontStyle = Windows.UI.Text.FontStyle.Italic;
            Add(line, 18);
        }
        if (w.Overview.Length > 0) Add(Words(w.Overview, 24, 0xCCFFFFFF, lines: w.OverviewLines, height: 1.65), 18);

        void Add(FrameworkElement view, double top)
        {
            view.Margin = new Thickness(0, top, 0, 0);
            _words.Children.Add(view);
        }
    }

    private static TextBlock Words(string text, double size, uint color, int lines = 1, bool bold = false, double height = 0)
    {
        var words = PlayerUi.Text(size, bold: bold, color: color);
        words.Text = text;
        words.TextWrapping = lines == 1 ? TextWrapping.NoWrap : TextWrapping.Wrap;
        words.MaxLines = lines;
        if (height > 0)
        {
            words.LineHeight = size * height;
            words.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        }
        return words;
    }

    private void Ratings(DetailWords w)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 22 };
        void Badge(FrameworkElement mark, string value, string tip)
        {
            var number = PlayerUi.Text(19, bold: true);
            number.Text = value;
            var badge = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Background = PlayerUi.Brush(0), Children = { mark, number } };
            ToolTipService.SetToolTip(badge, tip);
            line.Children.Add(badge);
        }
        string One(double value) => value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        if (w.Library is > 0 and var library) Badge(PlayerIcons.Create(PlayerIcons.Star, 26, PlayerUi.Brush(0xFFFFC94D)), One(library), $"媒体库 · {One(library)}");
        if (w.Tmdb is > 0 and var tmdb) Badge(Mark("TMDB", 17, 0xFF01B4E4, 0), One(tmdb), $"TMDB · {One(tmdb)}");
        foreach (var r in w.Ratings)
            Badge(r.Source switch
            {
                RatingSource.Imdb => Mark("IMDb", 15, 0xFF000000, 0xFFF5C518),
                RatingSource.RottenTomatoes => PlayerIcons.Create(PlayerIcons.RottenTomatoes, 24, PlayerUi.Brush(0xFFFA320A)),
                RatingSource.Metacritic => PlayerIcons.Create(PlayerIcons.Metacritic, 24, PlayerUi.Brush(0xFFFFCC34)),
                _ => PlayerIcons.Create(PlayerIcons.Trakt, 24, PlayerUi.Brush(0xFFED1C24)),
            }, r.Short, string.Join(" · ", new[] { EngineTrialSession.RatingLabel(r.Source), r.Short, r.Votes is { } v ? $"{v} 票" : "" }.Where(s => s.Length > 0)));
        if (line.Children.Count == 0) return;
        if (w.RatingScope is { } scope)
        {
            var words = Words(scope, 18, PlayerUi.TextTertiary);
            words.Margin = new Thickness(0, 14, 0, 0);
            _words.Children.Add(words);
            line.Margin = new Thickness(0, 6, 0, 0);
        }
        else line.Margin = new Thickness(0, 14, 0, 0);
        _words.Children.Add(line);

        static Border Mark(string text, double size, uint ink, uint fill)
        {
            var words = PlayerUi.Text(size, bold: true, color: ink);
            words.Text = text;
            return new Border
            {
                Height = 24, CornerRadius = new CornerRadius(4), Background = PlayerUi.Brush(fill), Child = words, VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(fill == 0 ? 0 : 5, 0, fill == 0 ? 0 : 5, 0),
            };
        }
    }

    public void Actions(IEnumerable<DetailButton> buttons)
    {
        Put(Buttons("buttons", buttons.Select(b => (b.Key, (Control)(b.Round && b.Run is { } run ? Round(b.Name, b.Icon!, run) : Pill(b.Name, b.Icon, b.Run, b.Large)))), toTop: true), _buttons);
        Order("buttons", "seasons", "jump", "episodes", "groups", "sources", "more", "cast", "similar");
    }

    // ---- seasons and episodes ----

    public void Seasons(IReadOnlyList<(int Number, string Name)> seasons, int chosen, Action<int> pick)
    {
        if (seasons.Count < 2) { Set("seasons", null); return; }
        if (seasons.Count <= 6)
        {
            Set("seasons", Buttons("seasons", seasons.Select(s => ($"{s.Number}", (Control)Chip(s.Name, s.Number == chosen, () => pick(s.Number)))), gap: 12));
            return;
        }
        // Many seasons: one button that opens the list.
        var current = seasons.FirstOrDefault(s => s.Number == chosen, seasons[0]);
        var open = Bare("选择季");
        var words = PlayerUi.Text(22);
        words.Text = current.Name;
        words.MaxWidth = 470; // 560 less the two insets, spacing and arrow.
        var arrows = new Border { Width = 24, Height = 24 };
        var pill = new Border
        {
            Height = 68, CornerRadius = new CornerRadius(34), Padding = new Thickness(24, 0, 24, 0), MaxWidth = 560,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18, Children = { words, arrows } },
        };
        open.Content = pill;
        Watch(open, on =>
        {
            var ink = PlayerUi.Brush(on ? ShellLayout.Background : 0xFFFFFFFF);
            pill.Background = PlayerUi.Brush(on ? 0xFFFFFFFFu : 0x33FFFFFFu);
            words.Foreground = ink;
            arrows.Child = PlayerIcons.Create(PlayerIcons.UnfoldMore, 24, ink);
        });
        open.Click += (_, _) => PickSeason(seasons, current.Number, pick);
        Set("seasons", Buttons("seasons", [("all", open)]));
    }

    public void Episodes(MediaRow? row, string? note = null, string? show = null, int? latest = null)
    {
        _episodeNote.Text = note ?? "";
        _episodeNote.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        if (row is null || row.Cards.Count <= 6) Set("jump", null);
        if (row is null || row.Cards.Count == 0) { Set("episodes", null); return; }
        var line = Cards("episodes", row, longSeason: row.Cards.Count > 20);
        line.Remembered = show;
        Set("episodes", line);
        // The row opens at the episode to go on with.
        var at = show is null ? -1 : row.Cards.ToList().FindIndex(c => c.Key == show);
        if (at > 0 && _shownEpisodes != row.Title + row.Cards[0].Key && line.Scroll is { } scroll)
            SetInitialOffset(scroll, at * line.Pitch);
        _shownEpisodes = row.Title + row.Cards[0].Key;
        line.Remembered = show;
        if (row.Cards.Count <= 6) return;
        var prefix = row.Cards[0].Key.Split('/')[0] + "/";
        var number = new TextBox { Width = 154, PlaceholderText = "输入集号", IsSpellCheckEnabled = false, MaxLength = 9,
            Text = _jumpSeason == prefix ? _jumpNumber?.Text ?? "" : "" };
        (_jumpSeason, _jumpNumber) = (prefix, number);
        EngineForm.Bare(number, 20);
        var error = Note("");
        void Locate(string? key, string message)
        {
            var index = key is null ? -1 : row.Cards.ToList().FindIndex(c => c.Key == key);
            if (index < 0 || line.Scroll is not { } viewer)
            {
                error.Text = message;
                return;
            }
            error.Text = "";
            viewer.ChangeView(Math.Max(0, index * line.Pitch - (viewer.ViewportWidth - line.Pitch) / 2), null, null, true);
            line.AtKey(key!)?.Focus(FocusState.Programmatic);
        }
        void Jump() => Locate(int.TryParse(number.Text.Trim(), out var value) ? prefix + value : null, "本季没有这一集");
        number.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { e.Handled = true; Jump(); }
        };
        var go = Chip("定位", false, Jump);
        number.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Right && number.SelectionLength == 0 && number.SelectionStart == number.Text.Length)
                e.Handled = go.Focus(FocusState.Keyboard);
        };
        var tools = Buttons("jump", [("number", number), ("go", go),
            ("current", Chip("当前集", false, () => Locate(show, "当前集不在本季"))),
            ("latest", Chip("最新可播", false, () => Locate(latest is null ? null : prefix + latest, "本季暂无可播资源")))]);
        error.VerticalAlignment = VerticalAlignment.Center;
        if (tools.Scroll?.Content is StackPanel buttons) buttons.Children.Add(error);
        tools.View.Margin = new Thickness(0, 4, 0, 16);
        Set("jump", tools);
    }

    private string? _shownEpisodes;
    private string? _jumpSeason;
    private TextBox? _jumpNumber;

    // ---- 播放资源 ----

    private static readonly string[] Groups = ["4K", "1080P", "其他"];

    /// <param name="empty">What to say when nothing was found; null hides the whole part.</param>
    public void Sources(IReadOnlyList<PlayerSource> options, PlayerSource? chosen, bool loading, string? caption, string? empty,
        Action<PlayerSource> choose, Action<PlayerSource> play, int missed, Action retry)
    {
        var show = options.Count > 0 || loading || empty is not null;
        _sourceHead.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _sourceHead.Children.Clear();
        _sourceHead.Children.Add(Words("播放资源", 28, 0xEBFFFFFF, bold: true));
        var facts = string.Join(" · ", new[]
        {
            options.Count > 0 ? $"{options.Count} 个版本 · {options.Select(o => o.ServerId).Distinct().Count()} 台服务器" : "",
            caption ?? "", options.Count > 0 && loading ? "正在获取其他服务器的资源…" : "",
        }.Where(s => s.Length > 0));
        if (facts.Length > 0) _sourceHead.Children.Add(Words(facts, 20, PlayerUi.TextTertiary));
        if (options.Count == 0)
        {
            Set("groups", !show ? null : Buttons("groups", [("none", loading ? Chip("正在获取资源", false, () => { }) : Pill(empty!, null, missed > 0 ? retry : null))]));
            Set("sources", null);
            Set("more", null);
            _info.Visibility = Visibility.Collapsed;
            return;
        }
        var groups = Groups.Where(g => options.Any(o => PlayerRules.ResolutionGroup(o.Source) == g)).ToArray();
        chosen ??= options[0];
        var group = _group is { } g0 && groups.Contains(g0) ? g0 : PlayerRules.ResolutionGroup(chosen.Source);
        void Again() => Sources(options, chosen, loading, caption, empty, choose, play, missed, retry);
        var filters = groups.Select(g => (g, (Control)Chip($"{g} · {options.Count(o => PlayerRules.ResolutionGroup(o.Source) == g)}", g == group,
            () => { _group = g; Again(); }))).ToList();
        if (missed > 0) filters.Add(("retry", Chip($"重试失败项 · {missed} 台", false, retry)));
        Set("groups", Buttons("groups", filters, gap: 12));
        Set("sources", Cards("sources", new MediaRow("", MediaCardShape.Source, options.Where(o => PlayerRules.ResolutionGroup(o.Source) == group).Select(o =>
        {
            var on = o.VersionKey == chosen.VersionKey;
            return new MediaCard(o.VersionKey, $"{PlayerRules.Resolution(o.Source)} {PlayerRules.Range(o.Source)} {o.ServerName}", () => { if (on) play(o); else choose(o); })
            {
                Drawn = () => SourceCard(o, on),
            };
        }).ToList())));
        var more = Pill(_open ? "收起媒体信息" : "展开媒体信息", _open ? PlayerIcons.ExpandLess : PlayerIcons.ExpandMore, () =>
        {
            _open = !_open;
            Again();
            // The border is already loaded. Wait for its new height, and scroll only on the user's expansion.
            _info.LayoutUpdated -= ShowInfo;
            if (_open) _info.LayoutUpdated += ShowInfo;
        });
        Set("more", Buttons("more", [("more", more)]));
        _info.Visibility = _open ? Visibility.Visible : Visibility.Collapsed;
        _info.Child = _open ? MediaFacts(chosen) : null;
    }

    private void ShowInfo(object? sender, object e)
    {
        _info.LayoutUpdated -= ShowInfo;
        if (!_info.IsLoaded || _info.Visibility != Visibility.Visible || Scroll.ViewportHeight <= 0) return;
        // Column intentionally blocks automatic BringIntoView from focus changes.
        var top = _info.TransformToVisual(Column).TransformPoint(new Windows.Foundation.Point()).Y;
        var target = Math.Min(top, top + _info.ActualHeight - Scroll.ViewportHeight);
        if (target > Scroll.VerticalOffset)
            Scroll.ChangeView(null, Math.Min(target, Scroll.ScrollableHeight), null, !Motion);
    }

    /// <summary>How far away a server is, in ms, if it was measured.</summary>
    public Func<string, int?>? Latency { get; init; }

    private (FrameworkElement, Action<bool>) SourceCard(PlayerSource o, bool chosen)
    {
        var s = o.Source;
        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10.5, HorizontalAlignment = HorizontalAlignment.Left };
        if (PlayerRules.Resolution(s) is var r and not "未知") badges.Children.Add(PlayerUi.Badge(r, 0xFFFFFFFF));
        badges.Children.Add(PlayerUi.RangeBadge(PlayerRules.Range(s)));
        FrameworkElement corner = chosen ? PlayerIcons.Create(PlayerIcons.CheckCircle, 30, PlayerUi.Brush(0xFFFFFFFF))
            : Words(s.Container.Split(',')[0].ToUpperInvariant(), 18, PlayerUi.TextTertiary);
        corner.HorizontalAlignment = HorizontalAlignment.Right;
        var size = Words(string.Join("   ", new[] { s.Size is { } bytes ? PlayerRules.Size(bytes) : "", s.Bitrate is { } rate ? PlayerRules.Bitrate(rate) : "" }.Where(t => t.Length > 0)), 20, 0xFFFFFFFF);
        size.Margin = new Thickness(0, 10, 0, 0);
        var specs = Words(PlayerRules.Specs(s), 18, PlayerUi.TextTertiary);
        specs.Margin = new Thickness(0, 6, 0, 0);
        var server = Words(o.ServerName, 18, 0xFFFFFFFF, bold: true);
        var at = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 12, 0, 0) };
        at.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        at.ColumnDefinitions.Add(new ColumnDefinition());
        at.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        at.Children.Add(new Grid { Width = 24, Height = 24, Children = { ShellWindow.KindLogo(o.Kind, 24) } });
        Grid.SetColumn(server, 1);
        at.Children.Add(server);
        if (Latency?.Invoke(o.ServerId) is { } ms)
        {
            var far = Words($"{ms} ms", 18, ms < 150 ? PlayerUi.Ok : PlayerUi.Warn);
            Grid.SetColumn(far, 2);
            at.Children.Add(far);
        }
        var card = new Border
        {
            CornerRadius = new CornerRadius(16), Padding = new Thickness(24, 20, 20, 18), BorderBrush = PlayerUi.Brush(chosen ? 0xB3FFFFFFu : 0x1FFFFFFFu),
            BorderThickness = new Thickness(chosen ? 2 : 1),
            Child = new Grid
            {
                Children =
                {
                    new StackPanel { Children = { new Grid { Height = 30, Children = { badges, corner } }, size, specs } },
                    new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Children = { new Border { Height = 1, Background = PlayerUi.Brush(0x1AFFFFFF) }, at },
                    },
                },
            },
        };
        return (card, on => card.Background = PlayerUi.Brush(on ? 0x29FFFFFFu : 0x12FFFFFFu));
    }

    /// <summary>「展开媒体信息」: what the server says about the video, the sound and the subtitles.</summary>
    private static StackPanel MediaFacts(PlayerSource o)
    {
        var s = o.Source;
        var v = PlayerRules.Video(s);
        var audio = s.Streams.Where(x => x.Kind == StreamKind.Audio).ToList();
        var a = audio.FirstOrDefault(x => x.IsDefault) ?? audio.FirstOrDefault();
        var subtitles = s.Streams.Where(x => x.Kind == StreamKind.Subtitle).ToList();
        var cards = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 28 };
        if (v is not null)
            cards.Children.Add(Card("视频",
                ("标题", v.Title), ("分辨率", v.Width is { } w ? $"{w} × {(v.Height is { } h ? $"{h}" : "?")}" : null), ("色彩范围", PlayerRules.Range(s)),
                ("文件大小", s.Size is { } bytes ? PlayerRules.Size(bytes) : null), ("码率", s.Bitrate is { } rate ? PlayerRules.Bitrate(rate) : null),
                ("帧率", v.FrameRate is > 0 and var f ? PlayerRules.Fps(f) : null), ("编码", v.Codec?.ToUpperInvariant()), ("深度", v.BitDepth is > 0 and var d ? $"{d} bit" : null)));
        if (a is not null)
            cards.Children.Add(Card(audio.Count > 1 ? $"音频 · 共 {audio.Count} 条" : "音频",
                ("标题", a.Title), ("语言", PlayerRules.Language(a.Language)), ("编码", a.Codec?.ToUpperInvariant()),
                ("声道数", a.Channels is > 0 and var c ? $"{c}" : null), ("声道布局", a.Channels is > 0 and var n ? PlayerRules.Channels(n) : null)));
        if (subtitles.Count > 0)
            cards.Children.Add(Card($"字幕 · 共 {subtitles.Count} 条", subtitles.Take(10)
                .Select(x => (x.IsExternal ? "外挂" : "内封", (string?)(x.Title ?? string.Join(" · ", new[] { PlayerRules.Language(x.Language), x.Codec?.ToUpperInvariant() ?? "" }.Where(t => t.Length > 0)))))
                .Concat(subtitles.Count > 10 ? [("", "…")] : []).ToArray()));
        var all = new StackPanel();
        if (s.Name is { Length: > 0 } name)
        {
            var file = Words(name, 22, PlayerUi.TextSecondary, lines: 2);
            file.Margin = new Thickness(0, 0, 0, 20);
            all.Children.Add(file);
        }
        var scroll = Sideways(cards);
        BindRowInput(all, scroll, cards);
        all.Children.Add(scroll);
        if (PlayerRules.TimeOf(o.Item.AddedMs) is { } added)
        {
            var when = Words($"入库时间  {added.ToLocalTime():yyyy-MM-dd HH:mm}", 20, PlayerUi.TextTertiary);
            when.Margin = new Thickness(0, 24, 0, 0);
            all.Children.Add(when);
        }
        return all;

        static Border Card(string title, params (string Label, string? Value)[] rows)
        {
            var heading = Words(title, 22, 0xFFFFFFFF, bold: true);
            heading.Margin = new Thickness(0, 0, 0, 14);
            var list = new StackPanel { Children = { heading } };
            foreach (var (label, value) in rows)
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                var words = Words(value, 18, 0xFFFFFFFF, lines: 2);
                words.Margin = new Thickness(120, 0, 0, 0);
                var name = Words(label, 18, PlayerUi.TextTertiary);
                name.VerticalAlignment = VerticalAlignment.Top;
                list.Children.Add(new Grid { Margin = new Thickness(0, 5, 0, 5), Children = { name, words } });
            }
            return new Border
            {
                Width = 540, Padding = new Thickness(28, 22, 28, 22), CornerRadius = new CornerRadius(16), Background = PlayerUi.Brush(0x12FFFFFF),
                BorderBrush = PlayerUi.Brush(0x1FFFFFFF), BorderThickness = new Thickness(1), Child = list, VerticalAlignment = VerticalAlignment.Top,
            };
        }
    }

    public void More(MediaRow? cast, MediaRow? similar)
    {
        Set("cast", cast is { Cards.Count: > 0 } ? Cards("cast", cast) : null);
        Set("similar", similar is { Cards.Count: > 0 } ? Cards("similar", similar) : null);
    }

    // ---- 完整简介 and 选择季, on a panel in the middle ----

    public void Overview(string title, string overview)
    {
        var scroll = new ScrollViewer
        {
            Content = new Border { Padding = new Thickness(16), Child = Words(overview, 24, 0xFFFFFFFF, lines: 0, height: 1.65) }, IsTabStop = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        AutomationProperties.SetName(scroll, "完整简介");
        scroll.PointerPressed += (_, _) => scroll.Focus(FocusState.Pointer);
        Panel(title, scroll, scroll, (key, close) =>
        {
            if (close.FocusState != FocusState.Unfocused) { scroll.Focus(FocusState.Keyboard); return; }
            var direction = key == VirtualKey.Up ? -1 : key == VirtualKey.Down ? 1 : 0;
            var target = Math.Clamp(scroll.VerticalOffset + direction * scroll.ViewportHeight * .65, 0, scroll.ScrollableHeight);
            if (target == scroll.VerticalOffset) close.Focus(FocusState.Keyboard);
            else scroll.ChangeView(null, target, null, !Motion);
        });
    }

    private void PickSeason(IReadOnlyList<(int Number, string Name)> seasons, int chosen, Action<int> pick)
    {
        var list = new StackPanel { Spacing = 12, Margin = new Thickness(8) };
        var rows = new List<Button>();
        foreach (var (number, name) in seasons)
        {
            var button = Bare(name);
            var on = number == chosen;
            var words = PlayerUi.Text(22);
            words.Text = name;
            if (on) words.Margin = new Thickness(0, 0, 32, 0);
            var check = new Border { Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Right };
            var row = new Border { Height = 72, CornerRadius = new CornerRadius(14), Padding = new Thickness(24, 0, 24, 0), Child = new Grid { Children = { words, check } } };
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Content = row;
            Watch(button, focus =>
            {
                row.Background = PlayerUi.Brush(focus ? 0xFFFFFFFFu : on ? 0x33FFFFFFu : 0x0DFFFFFFu);
                var ink = PlayerUi.Brush(focus ? ShellLayout.Background : 0xFFFFFFFF);
                words.Foreground = ink;
                if (on) check.Child = PlayerIcons.Create(PlayerIcons.Check, 24, ink);
            });
            button.Click += (_, _) => { ClosePanel(); pick(number); };
            rows.Add(button);
            list.Children.Add(button);
        }
        var scroll = new ScrollViewer { Content = list, IsTabStop = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var remembered = Math.Max(0, seasons.ToList().FindIndex(s => s.Number == chosen));
        Panel($"选择季 · 共 {seasons.Count} 季", scroll, rows[remembered], (key, close) =>
        {
            var at = rows.FindIndex(b => b.FocusState != FocusState.Unfocused);
            if (at >= 0)
            {
                remembered = at;
                if (key is VirtualKey.Left or VirtualKey.Right || key == VirtualKey.Up && at == 0)
                {
                    close.Focus(FocusState.Keyboard);
                    return;
                }
                remembered = Math.Clamp(at + (key == VirtualKey.Up ? -1 : 1), 0, rows.Count - 1);
            }
            FocusInPanel(rows[remembered]);
        });
    }

    private static void FocusInPanel(Control target)
    {
        target.Focus(FocusState.Keyboard);
        target.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = .5, AnimationDesired = false });
    }

    private void Panel(string title, FrameworkElement body, Control initial, Action<VirtualKey, Button> key)
    {
        ClosePanel();
        _beforePanel = XamlRoot is { } root ? Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) as Control : null;
        var close = Round("关闭", PlayerIcons.Close, () => ClosePanel());
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.VerticalAlignment = VerticalAlignment.Center;
        var heading = Words(title, 32, 0xFFFFFFFF, lines: 2, bold: true);
        heading.Margin = new Thickness(0, 0, 92, 0);
        var inside = new Grid { RowSpacing = 24 };
        inside.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        inside.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        inside.Children.Add(new Grid { Children = { heading, close } });
        SetRow(body, 1);
        inside.Children.Add(body);
        var sheet = PlayerUi.Popup(28, new Thickness(36, 32, 36, 32), inside);
        sheet.HorizontalAlignment = HorizontalAlignment.Center;
        sheet.VerticalAlignment = VerticalAlignment.Center;
        sheet.Width = 1000;
        FitPanel(sheet, _size.Width, _size.Height);
        var back = new Border { Background = PlayerUi.Brush(0x8C07080B) };
        back.Tapped += (_, _) => ClosePanel();
        var panel = new Grid { Children = { back, sheet }, TabFocusNavigation = Microsoft.UI.Xaml.Input.KeyboardNavigationMode.Cycle };
        _panel = panel;
        _panelKey = k => key(k, close);
        panel.Loaded += (_, _) => { if (_panel == panel) FocusInPanel(initial); };
        Cover(panel);
    }

    /// <summary>False when no panel was open.</summary>
    public bool ClosePanel()
    {
        if (_panel is not { } panel) return false;
        Uncover(panel);
        _panel = null;
        _panelKey = null;
        var before = _beforePanel;
        _beforePanel = null;
        if (!IsLoaded || XamlRoot is not { } root) return true;
        try
        {
            if (before is { IsLoaded: true, IsEnabled: true } && ReferenceEquals(before.XamlRoot, root) &&
                before.Focus(FocusState.Programmatic)) return true;
        }
        catch (Exception e) when (e.HResult == unchecked((int)0x80070490))
        {
            AppLog.Fault("Detail.PanelFocus", e);
        }
        FocusFirst(FocusState.Programmatic);
        return true;
    }

    public override bool Navigate(VirtualKey key)
    {
        if (_panelKey is not { } panel) return base.Navigate(key);
        panel(key);
        return true;
    }
}
#endif
