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
using Windows.System;

namespace Viora.WinUI.Mpv;

/// <summary>
/// The two panels that take the button row's place (stable SourcesPanel and EpisodesPanel): a
/// line with the groups or seasons, then cards side by side. ← → pick a card, ↑ ↓ change the
/// group, Enter plays it.
/// </summary>
internal abstract class PlayerPanel : Grid
{
    private readonly StackPanel _head = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _cards = new() { Orientation = Orientation.Horizontal, Spacing = 20 };
    private readonly ScrollViewer _scroll;
    private readonly List<(FrameworkElement View, Action<bool> Paint, Action Pick)> _items = [];
    private int _selected = -1;
    private Windows.Foundation.Point? _lastPointer;
    private bool _hover;

    // These are horizontal-only lists. WinUI already translates the vertical
    // wheel for them. A second handler also reversed native horizontal input.
    private static ScrollViewer Horizontal(UIElement content) => new()
    {
        Content = content, IsTabStop = false,
        HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    protected PlayerPanel(double height, double cardsHeight)
    {
        Height = height;
        var header = Horizontal(_head);
        header.VerticalAlignment = VerticalAlignment.Top;
        Children.Add(header);
        _scroll = Horizontal(_cards);
        _scroll.Height = cardsHeight;
        _scroll.VerticalAlignment = VerticalAlignment.Bottom;
        _scroll.Loaded += (_, _) => CenterSelection();
        Children.Add(_scroll);
        // The page's click-to-pause must not see clicks between the cards.
        Tapped += (_, e) => e.Handled = true;
    }

    protected void Head(string title, IEnumerable<(string Label, bool Selected, Action Pick)> groups, string? note = null, bool failed = false)
    {
        _head.Children.Clear();
        var text = PlayerUi.Text(22, bold: true);
        text.Text = title;
        _head.Children.Add(text);
        foreach (var (label, selected, pick) in groups)
        {
            var button = PlayerUi.TextButton(PlayerUi.ButtonLabel(label), pick, selected);
            if (selected) button.Loaded += static (sender, _) =>
                ((Button)sender).StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            _head.Children.Add(button);
        }
        if (note is null) return;
        var small = PlayerUi.Text(18, color: failed ? 0xFFFF6B6B : PlayerUi.TextTertiary);
        small.Text = note;
        small.Margin = new Thickness(20, 0, 0, 0);
        _head.Children.Add(small);
    }

    protected void Cards(IReadOnlyList<(FrameworkElement View, Action<bool> Paint, Action Pick)> cards, int entry, bool appended = false)
    {
        // Other servers only append sources to this group. Keep the user's card and scroll position.
        var keep = appended && _selected >= 0 && _selected < cards.Count;
        if (!keep) _selected = entry >= 0 && entry < cards.Count ? entry : -1;
        _hover = false;
        _cards.Children.Clear();
        _items.Clear();
        _items.AddRange(cards);
        for (int i = 0; i < cards.Count; i++)
        {
            var index = i;
            var (view, paint, pick) = cards[i];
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
                paint(false); // Remember the card for the next arrow key.
            };
            view.Tapped += (_, e) => { e.Handled = true; pick(); };
            _cards.Children.Add(view);
        }
        if (!keep && _scroll.IsLoaded) CenterSelection();
    }

    // The initial season may already have been replaced by the time Loaded runs.
    // Don't keep a reference to the first set of cards or its episode artwork.
    private void CenterSelection()
    {
        _scroll.UpdateLayout();
        if (_selected < 0 || _selected >= _items.Count) return;
        var width = _items[_selected].View.Width;
        var offset = _selected * (width + _cards.Spacing) - (_scroll.ViewportWidth - width) / 2;
        _scroll.ChangeView(Math.Max(0, offset), null, null, true);
    }

    private void Select(int index, bool hover = false)
    {
        if (index < 0 || index >= _items.Count) return;
        if (_selected >= 0) _items[_selected].Paint(false);
        _selected = index;
        _hover = hover;
        _items[index].Paint(true);
        if (!hover) _items[index].View.StartBringIntoView(new BringIntoViewOptions { HorizontalAlignmentRatio = 0.5 });
    }

    /// <summary>The next group (season, resolution) in this direction.</summary>
    protected abstract void NextGroup(int way);

    public bool Key(VirtualKey key, bool repeat)
    {
        switch (key)
        {
            case VirtualKey.Left: if (_selected >= 0) Select(Math.Max(0, _selected - 1)); return true;
            case VirtualKey.Right: if (_selected >= 0) Select(Math.Min(_items.Count - 1, _selected + 1)); return true;
            case VirtualKey.Up: NextGroup(-1); return true;
            case VirtualKey.Down: NextGroup(1); return true;
            case VirtualKey.Enter:
                if (!repeat && _selected >= 0) _items[_selected].Pick();
                return true; // Even an empty or loading panel owns Enter.
            default: return false;
        }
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
    private IReadOnlyList<PlayerSource> _options;
    private string? _group;
    private string? _note;
    private bool _failed;

    public PlayerSourcesPanel(string versionKey, IReadOnlyList<PlayerSource> known, Task<IReadOnlyList<PlayerSource>>? more,
        long position, long? runtime, Action<PlayerSource> pick) : base(270, 180)
    {
        (_versionKey, _options, _pick) = (versionKey, known, pick);
        (_position, _runtime) = (position, runtime);
        if (more is { IsCompleted: false }) _note = "正在查找各服务器上的资源…";
        if (more is null || !more.IsCompleted) Show();
        if (more is not null) _ = Add(more);
    }

    private async Task Add(Task<IReadOnlyList<PlayerSource>> more)
    {
        var before = _options.Count;
        try
        {
            _options = [.. _options, .. await more];
            _note = null;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { (_note, _failed) = ("查找资源失败", true); }
        Show(appended: true);
        MpvTrace.Write($"sources: {before} here, {_options.Count - before} more");
    }

    private bool Current(PlayerSource o) => o.VersionKey == _versionKey;

    private string[] Shown() => Groups.Where(g => _options.Any(o => PlayerRules.ResolutionGroup(o.Source) == g)).ToArray();

    private void Show(bool appended = false)
    {
        var groups = Shown();
        var current = _options.FirstOrDefault(Current);
        var group = _group ??= current is null ? groups.FirstOrDefault() : PlayerRules.ResolutionGroup(current.Source);
        Head("播放资源", groups.Select(g => (g, g == group, (Action)(() => { _group = g; Show(); }))), _note, _failed);
        var options = _options.Where(o => PlayerRules.ResolutionGroup(o.Source) == group).ToList();
        Cards(options.Select(o => Card(o, Current(o))).ToList(), Math.Max(0, options.FindIndex(Current)), appended);
    }

    protected override void NextGroup(int way)
    {
        var groups = Shown();
        if (groups.Length < 2) return;
        var current = _group ?? (_options.FirstOrDefault(Current) is { } c ? PlayerRules.ResolutionGroup(c.Source) : groups[0]);
        _group = groups[Math.Clamp(Array.IndexOf(groups, current) + way, 0, groups.Length - 1)];
        Show();
    }

    private (FrameworkElement, Action<bool>, Action) Card(PlayerSource option, bool current)
    {
        var s = option.Source;
        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10.5, VerticalAlignment = VerticalAlignment.Center };
        if (PlayerRules.Resolution(s) is var r and not "未知") badges.Children.Add(PlayerUi.Badge(r, 0xFFFFFFFF));
        var range = PlayerRules.Range(s);
        badges.Children.Add(PlayerUi.RangeBadge(range));
        var top = new Grid { Height = 30 };
        top.Children.Add(badges);
        var restart = !current && !VioraEngineMethods.CompatibleResume(_position, _runtime, option.RuntimeMs);
        var state = PlayerUi.Text(18, bold: true, color: current ? 0xFFA3F3D1 : restart ? 0xFFFFD08C : 0xB3FFFFFF);
        state.Text = current ? "当前播放" : restart ? "从头播放" : option.RuntimeMs is > 0 and var ms ? PlayerRules.Clock(ms / 1000d) : "";
        state.HorizontalAlignment = HorizontalAlignment.Right;
        top.Children.Add(state);

        StackPanel Fact(string icon, string text)
        {
            var words = PlayerUi.Text(20, color: 0xB3FFFFFF);
            words.Text = text;
            return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { PlayerIcons.Create(icon, 20, PlayerUi.Brush(0xB3FFFFFF)), words } };
        }
        var facts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20 };
        facts.Children.Add(Fact(PlayerIcons.SdStorageOutlined, s.Size is { } size ? $"{size / 1073741824.0:0.00} GB" : "—"));
        facts.Children.Add(Fact(PlayerIcons.Speed, s.Bitrate is { } rate ? $"{rate / 1_000_000.0:0.00} Mbps" : "—"));
        var server = PlayerUi.Text(22, bold: true);
        server.Text = option.ServerName;
        var content = new StackPanel { Spacing = 13, Children = { top, server, facts } };
        var padding = new Thickness(22, 18, 22, 16);
        var card = current ? PlayerUi.Glass(18, padding, content) : new Border
        {
            Child = content, Padding = padding, CornerRadius = new CornerRadius(18), Background = PlayerUi.Brush(0xB81C1E25),
        };
        card.Width = 360;
        card.Height = 160;
        card.BorderThickness = new Thickness(2);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, $"{PlayerRules.Resolution(s)} {range} {option.ServerName} {state.Text}");
        return (card, on => card.BorderBrush = PlayerUi.Brush(on ? 0xE6FFFFFFu : current ? 0x80A3F3D1u : 0x33FFFFFFu), () => _pick(option));
    }
}

/// <summary>「选集」: the series' episodes, season by season.</summary>
internal sealed class PlayerEpisodesPanel : PlayerPanel
{
    private readonly string _current;
    private readonly Action<MediaItem> _pick;
    private readonly Func<MediaItem, Task<string?>>? _picture;
    private MediaItem[] _episodes = [];
    private int? _season;

    public PlayerEpisodesPanel(Task<MediaItem[]> episodes, string current, Func<MediaItem, Task<string?>>? picture, Action<MediaItem> pick) : base(310, 230)
    {
        (_current, _picture, _pick) = (current, picture, pick);
        if (!episodes.IsCompletedSuccessfully)
        {
            Head("选集", []);
            Cards(Enumerable.Range(0, 7).Select(_ => Skeleton()).ToList(), -1);
        }
        _ = Load(episodes);
    }

    private async Task Load(Task<MediaItem[]> episodes)
    {
        try { _episodes = await episodes; }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Head("获取集列表失败", []);
            Cards([], -1);
            return;
        }
        Show();
    }

    private void Show()
    {
        var seasons = PlayerRules.Seasons(_episodes);
        var current = _episodes.FirstOrDefault(e => e.Id == _current);
        int? season = _season ?? (current is null ? seasons.Length > 0 ? seasons[0] : null : current.SeasonNumber ?? 1);
        var shown = _episodes.Where(e => (e.SeasonNumber ?? 1) == season).ToList();
        Head(seasons.Length > 1 ? $"选集 · 共 {shown.Count} 集：" : $"选集{(season is { } s ? " · " + PlayerRules.SeasonLabel(s) : "")} · 共 {shown.Count} 集",
            seasons.Length > 1 ? seasons.Select(n => (PlayerRules.SeasonLabel(n), n == season, (Action)(() => { _season = n; Show(); }))) : []);
        Cards(shown.Select(Card).ToList(), Math.Max(0, shown.FindIndex(e => e.Id == _current)));
    }

    protected override void NextGroup(int way)
    {
        var seasons = PlayerRules.Seasons(_episodes);
        if (seasons.Length < 2) return;
        var now = _season ?? _episodes.FirstOrDefault(e => e.Id == _current)?.SeasonNumber ?? seasons[0];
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

    private (FrameworkElement, Action<bool>, Action) Card(MediaItem episode)
    {
        var current = episode.Id == _current;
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
        label.Text = PlayerRules.EpisodeLabel(episode);
        var card = new StackPanel { Width = 320, Spacing = 10, Background = PlayerUi.Brush(0), Children = { picture, label } };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, label.Text);
        // Only cards near the screen fetch their picture: a season can have hundreds.
        if (_picture is not null)
        {
            var art = new CardPicture(image, async () => await _picture(episode) is { } path ? new MediaArt(path, 640) : null);
            card.EffectiveViewportChanged += (_, e) => art.Show(Math.Abs(e.BringIntoViewDistanceX) <= 800);
            card.Unloaded += (_, _) => art.Show(false);
        }
        return (card, on => ring.BorderBrush = PlayerUi.Brush(on ? 0xFFFFFFFF : 0), () => _pick(episode));
    }
}
#endif
