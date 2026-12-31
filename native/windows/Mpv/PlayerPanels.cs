#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Windows.System;

namespace Viora.WinUI.Mpv;

/// <summary>Arrows along the card list move the selection. The other axis changes groups.</summary>
internal abstract class PlayerPanel : Grid
{
    protected readonly StackPanel Header = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _cards = new();
    protected readonly ScrollViewer CardList;
    private readonly List<(FrameworkElement View, Action<bool> Paint, Action Pick)> _items = [];
    private int _selected = -1;
    private Windows.Foundation.Point? _lastPointer;
    private bool _hover;

    // These are horizontal-only lists. WinUI already translates the vertical
    // wheel for them. A second handler also reversed native horizontal input.
    protected static ScrollViewer Horizontal(UIElement content) => new()
    {
        Content = content, IsTabStop = false,
        HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    private bool Vertical => _cards.Orientation == Orientation.Vertical;

    protected PlayerPanel(Orientation direction)
    {
        _cards.Orientation = direction;
        _cards.Spacing = Vertical ? 10 : 20;
        CardList = Vertical ? new ScrollViewer
        {
            Content = _cards, IsTabStop = false, VerticalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        } : Horizontal(_cards);
        CardList.Loaded += (_, _) => CenterSelection();
        Tapped += (_, e) => e.Handled = true;
        DoubleTapped += (_, e) => e.Handled = true;
    }

    protected PlayerPanel(double height, double cardsHeight) : this(Orientation.Horizontal)
    {
        Height = height;
        var header = Horizontal(Header);
        header.VerticalAlignment = VerticalAlignment.Top;
        Children.Add(header);
        CardList.Height = cardsHeight;
        CardList.VerticalAlignment = VerticalAlignment.Bottom;
        Children.Add(CardList);
    }

    protected void Head(string title, IEnumerable<(string Label, bool Selected, Action Pick)> groups)
    {
        Header.Children.Clear();
        var text = PlayerUi.Text(22, bold: true);
        text.Text = title;
        Header.Children.Add(text);
        foreach (var (label, selected, pick) in groups)
        {
            var button = PlayerUi.TextButton(PlayerUi.ButtonLabel(label), pick, selected);
            if (selected) button.Loaded += static (sender, _) =>
                ((Button)sender).StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            Header.Children.Add(button);
        }
    }

    protected void Cards(IReadOnlyList<(FrameworkElement View, Action<bool> Paint, Action Pick)> cards, int entry, bool appended = false)
    {
        // Late results append only. Do not recreate earlier cards or lose their scroll position.
        var keep = appended && _items.Count > 0;
        if (!keep)
        {
            _selected = entry >= 0 && entry < cards.Count ? entry : -1;
            _hover = false;
            _cards.Children.Clear();
            _items.Clear();
        }
        foreach (var (view, paint, pick) in cards)
        {
            var index = _items.Count;
            _items.Add((view, paint, pick));
            paint(index == _selected);
            // Scrolling with the keyboard can move cards under a stationary pointer.
            view.PointerMoved += (_, e) =>
            {
                if (_selected < 0) return;
                var at = e.GetCurrentPoint(this).Position;
                if (_lastPointer is { } last && last.X == at.X && last.Y == at.Y) return;
                _lastPointer = at;
                if (!_hover || _selected != index) Select(index, hover: true);
            };
            view.PointerExited += (_, _) =>
            {
                if (!_hover || _selected != index) return;
                _hover = false;
                if (!Vertical) paint(false); // A source stays selected for Enter.
            };
            view.Tapped += (_, e) => { e.Handled = true; pick(); };
            _cards.Children.Add(view);
        }
        if (!keep && CardList.IsLoaded) CenterSelection();
    }

    // The initial season may already have been replaced by the time Loaded runs.
    // Don't keep a reference to the first set of cards or its episode artwork.
    private void CenterSelection()
    {
        CardList.UpdateLayout();
        if (_selected < 0 || _selected >= _items.Count) return;
        if (Vertical)
        {
            _items[_selected].View.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.5, AnimationDesired = false });
            return;
        }
        var width = _items[_selected].View.Width;
        var offset = _selected * (width + _cards.Spacing) - (CardList.ViewportWidth - width) / 2;
        CardList.ChangeView(Math.Max(0, offset), null, null, true);
    }

    private void Select(int index, bool hover = false)
    {
        if (index < 0 || index >= _items.Count) return;
        if (_selected >= 0) _items[_selected].Paint(false);
        _selected = index;
        _hover = hover;
        _items[index].Paint(true);
        if (!hover) _items[index].View.StartBringIntoView(Vertical
            ? new BringIntoViewOptions { VerticalAlignmentRatio = 0.5 }
            : new BringIntoViewOptions { HorizontalAlignmentRatio = 0.5 });
    }

    /// <summary>The next group (season, resolution) in this direction.</summary>
    protected abstract void NextGroup(int way);

    public bool Key(VirtualKey key, bool repeat)
    {
        if (key == VirtualKey.Enter)
        {
            if (!repeat && _selected >= 0) _items[_selected].Pick();
            return true; // Even an empty or loading panel owns Enter.
        }
        if (key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)) return false;
        var way = key is VirtualKey.Left or VirtualKey.Up ? -1 : 1;
        if (Vertical != (key is VirtualKey.Up or VirtualKey.Down)) NextGroup(way);
        else if (_selected >= 0) Select(Math.Clamp(_selected + way, 0, _items.Count - 1));
        return true;
    }
}

/// <summary>「播放资源」: this title's versions, on every server, by resolution.</summary>
internal sealed class PlayerSourcesPanel : PlayerPanel
{
    private static readonly string[] Groups = ["4K", "1080P", "其他"];
    private readonly string _versionKey;
    private readonly long _position;
    private readonly long? _runtime;
    private readonly Action<PlayerSource> _pick;
    private readonly TextBlock _summary = PlayerUi.Text(18, color: PlayerUi.TextSecondary);
    private readonly CancellationTokenSource _closed = new();
    private readonly List<PlayerSource> _options;
    private readonly EngineTrialSession _engine;
    private readonly string _home;
    private readonly Button _retry;
    private string? _group;
    private enum Grouping { Resolution, Server, All }
    private Grouping _by;

    public PlayerSourcesPanel(string versionKey, IReadOnlyList<PlayerSource> known, SourceSearch? more,
        Func<SourceBatch, SourceSearch> retry, EngineTrialSession engine, string home, long position, long? runtime, Action close, Action<PlayerSource> pick) : base(Orientation.Vertical)
    {
        (_versionKey, _pick) = (versionKey, pick);
        (_engine, _home) = (engine, home);
        (_position, _runtime) = (position, runtime);
        _options = known.DistinctBy(o => o.VersionKey).ToList();
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Bottom;
        // Leave the complete first card visible even at the 800×420 window size.
        Margin = new Thickness(0, 140, PlayerUi.SafeH, 214);
        Width = 580;
        MaxHeight = 900;

        var title = PlayerUi.Text(27, bold: true);
        title.Text = "片源与画质";
        var dismiss = new PlayerUi.IconButton(PlayerIcons.Close, "关闭片源面板", close, 24, 46).View;
        dismiss.HorizontalAlignment = HorizontalAlignment.Right;
        Button Compact(string name, Action action)
        {
            var text = PlayerUi.Text(17);
            text.Text = name;
            var button = PlayerUi.TextButton(text, action);
            button.Margin = new Thickness(0);
            button.Padding = new Thickness(12, 6, 12, 6);
            return button;
        }
        var modes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 54, 0) };
        foreach (var (mode, name) in new[] { (Grouping.Resolution, "画质"), (Grouping.Server, "服务器"), (Grouping.All, "全部") })
        {
            var button = Compact(name, () =>
            {
                if (_by == mode) return;
                _by = mode;
                _group = null;
                for (var i = 0; i < modes.Children.Count; i++)
                    PlayerUi.SelectTextButton((Button)modes.Children[i], i == (int)_by);
                Show();
            });
            PlayerUi.SelectTextButton(button, mode == _by);
            modes.Children.Add(button);
        }
        var heading = new Grid { Children = { title, modes, dismiss } };
        _retry = Compact("重试失败项", () =>
        {
            if (_closed.IsCancellationRequested || more is not { Finished: true }) return;
            more = retry(more.Current);
            _ = Watch(more);
        });
        _retry.Visibility = Visibility.Collapsed;
        _summary.VerticalAlignment = VerticalAlignment.Center;
        _summary.TextTrimming = TextTrimming.CharacterEllipsis;
        var status = new Grid { ColumnSpacing = 6, Children = { _summary, _retry } };
        status.ColumnDefinitions.Add(new ColumnDefinition());
        status.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_retry, 1);
        Header.Spacing = 8;
        var head = new StackPanel { Spacing = 8, Children = { heading, status, Horizontal(Header) } };
        var body = new Grid { RowSpacing = 16 };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition());
        body.Children.Add(head);
        Grid.SetRow(CardList, 1);
        body.Children.Add(CardList);
        // One tinted surface, even when there are many versions of this title.
        var surface = new Border
        {
            CornerRadius = new CornerRadius(24), Background = PlayerUi.Brush(0x9910141C),
            Padding = new Thickness(22, 14, 22, 20), Child = body,
        };
        Children.Add(PlayerUi.Frost(PlayerUi.Glass(24, new Thickness(0), surface)));
        Unloaded += (_, _) => Detach();
        Show();
        if (more is not null) _ = Watch(more);
        else _summary.Text = "本地播放";
    }

    // Detach this panel only. Playback recovery and the next opening can still use the search.
    public void Detach()
    {
        if (_closed.IsCancellationRequested) return;
        _closed.Cancel();
        _closed.Dispose();
    }

    private async Task Watch(SourceSearch search)
    {
        try
        {
            while (!_closed.IsCancellationRequested)
            {
                var changed = search.Changed;
                var batch = search.Current;
                var before = _options.Count;
                var seen = _options.Select(o => o.VersionKey).ToHashSet();
                var added = batch.Options.Where(o => seen.Add(o.VersionKey) && _engine.SourceAllowed(o, _home)).ToList();
                _options.AddRange(_engine.Ranked(added, _home));
                if (_options.Count > before) Show(before);
                var failures = batch.Missed.Length;
                _retry.Visibility = failures > 0 && search.Finished ? Visibility.Visible : Visibility.Collapsed;
                var state = !search.Finished ? " · 查找中…" : failures > 0 ? $" · {failures} 台失败" :
                    _options.Count <= 1 ? " · 暂无其他版本" : "";
                var best = _engine.Ranked(_options, _home, out var reason).FirstOrDefault();
                var tip = best is null || _options.Count < 2 ? "" :
                    $" · 推荐 {best.ServerName} {PlayerRules.Resolution(best.Source)}（{reason}）";
                _summary.Text = $"{_options.Count} 个版本{state}{tip}";
                if (search.Finished) break;
                await changed.WaitAsync(_closed.Token);
            }
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            AppLog.Fault("Player.Sources", e);
            if (!_closed.IsCancellationRequested) _summary.Text = "更新片源失败，请重新打开面板";
        }
    }

    private bool Current(PlayerSource o) => o.VersionKey == _versionKey;

    private string Bucket(PlayerSource o) => _by switch
    {
        Grouping.Server => o.ServerId,
        Grouping.All => "",
        _ => PlayerRules.ResolutionGroup(o.Source),
    };

    private string[] Shown() => _by == Grouping.Resolution
        ? Groups.Where(g => _options.Any(o => Bucket(o) == g)).ToArray()
        : _options.Select(Bucket).Distinct().ToArray();

    private void Show(int before = 0)
    {
        var groups = Shown();
        var current = _options.FirstOrDefault(Current);
        _group ??= current is null ? groups.FirstOrDefault() : Bucket(current);
        Header.Children.Clear();
        foreach (var group in groups)
        {
            if (_by == Grouping.All) break;
            var members = _options.Where(o => Bucket(o) == group).ToArray();
            var label = PlayerUi.Text(18, bold: true);
            var name = _by == Grouping.Server ? members[0].ServerName : group;
            label.Text = $"{name} · {members.Length}";
            label.MaxWidth = 200;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            var button = PlayerUi.TextButton(label, () => ChangeGroup(group), group == _group);
            button.Margin = new Thickness(0);
            button.Padding = new Thickness(12, 8, 12, 8);
            if (group == _group && before == 0) button.Loaded += static (sender, _) =>
                ((Button)sender).StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            Header.Children.Add(button);
        }
        var options = _options.Skip(before).Where(o => Bucket(o) == _group).ToList();
        Cards(options.Select(o => Card(o, Current(o))).ToList(), Math.Max(0, options.FindIndex(Current)), appended: before > 0);
    }

    private void ChangeGroup(string group)
    {
        if (group == _group) return;
        _group = group;
        Show();
    }

    protected override void NextGroup(int way)
    {
        var groups = Shown();
        if (groups.Length > 1) ChangeGroup(groups[Math.Clamp(Array.IndexOf(groups, _group) + way, 0, groups.Length - 1)]);
    }

    // The stable app's card: picture badges and a tick, size and bitrate, then the server's mark and name.
    private (FrameworkElement, Action<bool>, Action) Card(PlayerSource option, bool current)
    {
        const uint dim = 0xB3FFFFFF;
        var s = option.Source;
        var resolution = PlayerRules.Resolution(s);
        var range = PlayerRules.Video(s) is null ? "" : PlayerRules.Range(s);
        var differs = !current && !VioraEngineMethods.CompatibleResume(_position, _runtime, option.RuntimeMs);
        var restart = differs && !PlayerRules.FitsIn(_position, option.RuntimeMs);

        var top = new Grid { ColumnSpacing = 10, Height = 30 };
        top.ColumnDefinitions.Add(new ColumnDefinition());
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        if (resolution != "未知") badges.Children.Add(PlayerUi.Badge(resolution, 0xFFFFFFFF));
        if (range.Length > 0) badges.Children.Add(PlayerUi.RangeBadge(range));
        top.Children.Add(badges);
        // Only this panel knows the lengths differ. A hand-picked version keeps the time unless it ends before it.
        var warning = PlayerUi.Text(17, color: PlayerUi.Warn);
        warning.Text = restart ? "从头播放" : differs ? "时长不同" : "";
        warning.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(warning, 1);
        top.Children.Add(warning);
        var tick = PlayerIcons.Create(current ? PlayerIcons.CheckCircle : PlayerIcons.RadioButtonUnchecked, 26,
            PlayerUi.Brush(current ? 0xFF7BE07Bu : 0x66FFFFFFu));
        tick.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(tick, 2);
        top.Children.Add(tick);

        TextBlock Dim(string text)
        {
            var t = PlayerUi.Text(20, color: dim, tabular: true);
            (t.Text, t.VerticalAlignment) = (text, VerticalAlignment.Center);
            return t;
        }
        var size = s.Size is > 0 and var bytes ? (bytes / 1073741824d).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " GB" : "—";
        var rate = s.Bitrate is > 0 and var bps ? (bps / 1e6).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " Mbps" : "—";
        var storage = PlayerIcons.Create(PlayerIcons.SdStorageOutlined, 20, PlayerUi.Brush(dim));
        var speed = PlayerIcons.Create(PlayerIcons.Speed, 20, PlayerUi.Brush(dim));
        speed.Margin = new Thickness(14, 0, 0, 0);
        var facts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { storage, Dim(size), speed, Dim(rate) } };

        var name = PlayerUi.Text(20, color: 0xFFFFFFFF);
        name.Text = string.IsNullOrWhiteSpace(option.ServerName) ? option.Kind.ToString() : option.ServerName;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.VerticalAlignment = VerticalAlignment.Center;
        var server = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        server.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        server.ColumnDefinitions.Add(new ColumnDefinition());
        server.Children.Add(new Grid { Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center, Children = { ShellWindow.KindLogo(option.Kind, 22) } });
        Grid.SetColumn(name, 1);
        server.Children.Add(name);

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition());
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.Children.Add(top);
        Grid.SetRow(facts, 2);
        content.Children.Add(facts);
        Grid.SetRow(server, 3);
        content.Children.Add(server);
        var card = new Border
        {
            Child = content, Height = 160, Padding = new Thickness(24, 20, 20, 18), CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1.5), Margin = new Thickness(0, 0, 8, 0),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card,
            $"{resolution} {range} {name.Text} {size} {rate}{(current ? "，正在播放" : restart ? "，从头播放" : differs ? "，时长不同，接着当前进度播放" : "")}");
        void Paint(bool on)
        {
            card.BorderBrush = PlayerUi.Brush(on ? 0xE6FFFFFFu : current ? 0x99FFFFFFu : 0x1AFFFFFFu);
            card.Background = PlayerUi.Brush(on ? 0x40FFFFFFu : 0x26FFFFFFu);
        }
        return (card, Paint, () => _pick(option));
    }
}

/// <summary>「选集」: the series' episodes, season by season.</summary>
internal sealed class PlayerEpisodesPanel : PlayerPanel
{
    private QueueEpisode? _current;
    private bool _incomplete, _pending, _done;
    private readonly Action<QueueEpisode> _pick;
    private readonly Func<QueueEpisode, Task<string?>>? _picture;
    private QueueEpisode[] _episodes = [];
    private int? _season;

    // sofar: episodes already known (this server's own, or the last try), shown at once
    // while the other libraries are still being asked.
    public PlayerEpisodesPanel(Task<EpisodeQueue> episodes, EpisodeQueue? sofar, Func<QueueEpisode, Task<string?>>? picture,
        Action<QueueEpisode> pick) : base(310, 230)
    {
        (_picture, _pick) = (picture, pick);
        if (!episodes.IsCompletedSuccessfully)
        {
            if (sofar is not null) Early(sofar);
            else
            {
                Head("选集", []);
                Cards(Enumerable.Range(0, 7).Select(_ => Skeleton()).ToList(), -1);
            }
        }
        _ = Load(episodes);
    }

    /// <summary>A first look while other libraries are still answering. Ignored once the whole list is in.</summary>
    public void Early(EpisodeQueue sofar)
    {
        if (_done || sofar.Items.Length == 0) return;
        var same = _pending && Same(sofar);
        (_episodes, _current, _incomplete, _pending) = (sofar.Items, sofar.Current, false, true);
        Show(cards: !same);
    }

    private bool Same(EpisodeQueue queue) => queue.Current == _current && queue.Items.SequenceEqual(_episodes);

    private async Task Load(Task<EpisodeQueue> episodes)
    {
        EpisodeQueue result;
        try { result = await episodes; }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _done = true;
            if (_pending)
            {
                // Keep what is already on screen; say the rest didn't come.
                (_pending, _incomplete) = (false, true);
                Show(cards: false);
                return;
            }
            Head("获取集列表失败", []);
            Cards([], -1);
            return;
        }
        _done = true;
        // Other libraries usually only fill gaps: don't rebuild cards (and lose the scroll
        // position) when nothing changed.
        var same = _pending && Same(result);
        (_episodes, _current, _incomplete, _pending) = (result.Items, result.Current, result.Incomplete, false);
        Show(cards: !same);
    }

    private void Show(bool cards = true)
    {
        var seasons = PlayerRules.Seasons(_episodes.Select(e => e.Item));
        var current = _current;
        int? season = _season ?? (current is null ? seasons.Length > 0 ? seasons[0] : null : current.Season);
        var shown = _episodes.Where(e => (e.Season) == season).ToList();
        var count = _pending ? $"共 {shown.Count} 集 · 正在查找其他媒体库"
            : _incomplete ? $"已找到 {shown.Count} 集 · 部分服务器未响应，重新打开可重试" : $"共 {shown.Count} 集";
        Head(seasons.Length > 1 ? $"选集 · {count}" : $"选集{(season is { } s ? " · " + PlayerRules.SeasonLabel(s) : "")} · {count}",
            seasons.Length > 1 ? seasons.Select(n => (PlayerRules.SeasonLabel(n), n == season, (Action)(() => { _season = n; Show(); }))) : []);
        if (cards) Cards(shown.Select(Card).ToList(), Math.Max(0, shown.FindIndex(e => e == _current)));
    }

    protected override void NextGroup(int way)
    {
        var seasons = PlayerRules.Seasons(_episodes.Select(e => e.Item));
        if (seasons.Length < 2) return;
        var now = _season ?? _current?.Season ?? seasons[0];
        _season = seasons[Math.Clamp(Array.IndexOf(seasons, now) + way, 0, seasons.Length - 1)];
        Show();
    }

    private static (FrameworkElement, Action<bool>, Action) Skeleton() => (new StackPanel
    {
        Width = 320, Spacing = 14, IsHitTestVisible = false,
        Children =
        {
            new Border { Height = 180, CornerRadius = new CornerRadius(14), Background = PlayerUi.Brush(0x1AFFFFFF) },
            new Border { Width = 150, Height = 18, CornerRadius = new CornerRadius(6), Background = PlayerUi.Brush(0x14FFFFFF), HorizontalAlignment = HorizontalAlignment.Left },
        },
    }, _ => { }, () => { });

    private (FrameworkElement, Action<bool>, Action) Card(QueueEpisode row)
    {
        var episode = row.Item;
        var current = row == _current;
        var image = new Image { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var picture = new Grid { Height = 180, CornerRadius = new CornerRadius(14), Background = PlayerUi.Brush(0xFF1C2230), Children = { image } };
        if (episode is { UserData: { Played: false, PositionMs: > 0 } data, RuntimeMs: > 0 and var length })
        {
            picture.Children.Add(new Border { Height = 5, VerticalAlignment = VerticalAlignment.Bottom, Background = PlayerUi.Brush(0x4DFFFFFF) });
            picture.Children.Add(new Border
            {
                Height = 5, VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Left,
                Width = 320 * Math.Clamp((double)data.PositionMs / length, 0, 1), Background = PlayerUi.Brush(0xFFA9B6FF),
            });
        }
        if (current)
        {
            var now = PlayerUi.Text(16, bold: true);
            now.Text = "正在播放";
            picture.Children.Add(new Border
            {
                Margin = new Thickness(10), Padding = new Thickness(10, 3, 10, 3), CornerRadius = new CornerRadius(6), Child = now,
                Background = PlayerUi.Brush(0xFFA9B6FF), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            });
        }
        var ring = new Border { CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(3), IsHitTestVisible = false };
        picture.Children.Add(ring);
        var label = PlayerUi.Text(22, color: current ? 0xFFFFFFFF : 0xCCFFFFFF);
        label.Text = (row.ServerId != _current?.ServerId && row.ServerName.Length > 0 ? row.ServerName + " · " : "") +
            PlayerRules.EpisodeLabel(episode);
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        var card = new StackPanel { Width = 320, Spacing = 10, Background = PlayerUi.Brush(0), Children = { picture, label } };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, label.Text);
        // Only cards near the screen fetch their picture: a season can have hundreds.
        if (_picture is not null)
        {
            var art = new CardPicture(image, async () => await _picture(row) is { } path ? new MediaArt(path, 640) : null);
            card.EffectiveViewportChanged += (_, e) => art.Show(Math.Abs(e.BringIntoViewDistanceX) <= 800);
            card.Unloaded += (_, _) => art.Show(false);
        }
        return (card, on => ring.BorderBrush = PlayerUi.Brush(on ? 0xFFFFFFFF : 0), () => _pick(row));
    }
}
#endif
