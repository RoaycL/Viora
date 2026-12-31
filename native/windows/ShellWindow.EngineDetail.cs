#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

// 详情, over whatever page it was opened from (lib/features/detail/item_detail_page.dart and
// lib/features/tmdb/tmdb_detail_page.dart). Pages lie on each other: a title, someone in its cast,
// another title of theirs; Esc and the mouse's back button take the top one away.
internal sealed partial class ShellWindow
{
    private sealed record Layer(FrameworkElement View, FrameworkElement Under, Control? Return, EngineDetail? Detail);

    private readonly List<Layer> _layers = [];

    private EngineDetail? TopDetail => _layers.LastOrDefault()?.Detail;

    /// <summary>The versions an open detail page lists for this one, the top page first.</summary>
    private IReadOnlyList<PlayerSource>? ListedSources(string versionKey)
    {
        for (var i = _layers.Count - 1; i >= 0; i--)
            if (_layers[i].Detail?.SourcesFor(versionKey) is { } listed) return listed;
        return null;
    }

    private void PushLayer(FrameworkElement view, EngineDetail? detail = null)
    {
        _homeWarm?.Cancel();
        TopDetail?.StopWarm();
        AppLog.Page(view.GetType().Name);
        var under = _layers.LastOrDefault()?.View ?? _enginePage ?? _engineHome ?? (FrameworkElement)_view;
        var focused = _root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control c && IsDescendant(c, under) ? c : null;
        view.TabFocusNavigation = KeyboardNavigationMode.Cycle; // Tab stays on the top page
        _layers.Add(new Layer(view, under, focused, detail));
        _root.Children.Add(view);
        under.Visibility = Visibility.Collapsed;
        // In from the right: the page lies over the one it was opened from.
        Motion.PageIn(view, 64);
        UpdateCaption();
    }

    /// <summary>Takes the top page away and goes back to where it was opened from. False when there is none.</summary>
    private bool PopLayer()
    {
        if (_exiting || _layers.Count == 0) return false;
        var top = _layers[^1];
        if (top.Detail?.View.ClosePanel() == true) return true;
        _layers.RemoveAt(_layers.Count - 1);
        AppLog.Page(top.Under.GetType().Name);
        top.Detail?.Close();
        top.Under.Visibility = Visibility.Visible;
        Motion.PageIn(top.Under, -40);
        top.Under.UpdateLayout();
        var state = _keyboard ? FocusState.Keyboard : FocusState.Programmatic;
        // The row underneath can be rebuilt while the detail is on screen.
        if (top.Under is { IsLoaded: true, XamlRoot: { } root } && ReferenceEquals(root, _root.XamlRoot) &&
            IsDescendant(top.Under, _root))
        {
            try
            {
                if (top.Return is not { IsLoaded: true, IsEnabled: true } back || !ReferenceEquals(back.XamlRoot, root) ||
                    !IsDescendant(back, top.Under) || !back.Focus(state)) FocusContent(state);
            }
            catch (Exception e) when (e.HResult == unchecked((int)0x80070490))
            {
                AppLog.Fault("Detail.RestoreFocus", e);
                if (top.Under is EngineRowsPage page) page.FocusFirst(state);
            }
        }
        // It slides back out to the right while the page under it is already usable.
        var leaving = top.View;
        Motion.PageOut(leaving, 64, () => _root.Children.Remove(leaving));
        UpdateCaption();
        return true;
    }

    private void ClearLayers()
    {
        foreach (var layer in _layers)
        {
            layer.Detail?.Close();
            _root.Children.Remove(layer.View);
        }
        if (_layers.Count > 0) _layers[0].Under.Visibility = Visibility.Visible;
        _layers.Clear();
        UpdateCaption();
    }

    private void Open(EngineDetail detail)
    {
        PushLayer(detail.View, detail);
        detail.Start();
    }

    private int _watchedRequest;

    /// <summary>选集 and right-click pin this episode. A completed card lets the series choose what's next.</summary>
    private async void OpenWatched(MediaItem item, string server, bool next = false)
    {
        var request = ++_watchedRequest;
        var origin = TopRows;
        bool Current() => !_exiting && request == _watchedRequest && ReferenceEquals(origin, TopRows) && _mpvPage is null;
        if (item is not { Kind: ItemKind.Episode, SeriesId: { } series }) { OpenOn(new ServerItem(server, item)); return; }
        try
        {
            var whole = await Engine.Item(server, series);
            if (!Current()) return;
            var season = next ? null : item.SeasonNumber;
            Open(new EngineDetail(this, new ServerItem(server, whole), season, season is null ? null : item.EpisodeNumber));
        }
        catch (Exception e) { if (Current()) SayOnHome(EngineTrialSession.Describe(e)); }
    }

    private async Task<MediaArt?> ServerArt(string server, MediaItem item, int width, bool backdrop = false)
    {
        var path = await EngineImages.File(server, item, (uint)width, backdrop);
        return path is null ? null : new MediaArt(path, width);
    }

    /// <summary>The title as its server has it as a picture.</summary>
    private async Task<DecodedArt?> ServerLogo(ServerItem o)
    {
        if (o.Item.LogoImageTag is not { Length: > 0 } tag || o.Item.Kind == ItemKind.Episode) return null;
        return await EngineImages.File($"{o.ServerId}|{o.Item.Id}|logo|{tag}", () => Engine.Logo(o.ServerId, o.Item, 640)) is { } path
            ? await new MediaArt(path, 640).Decode() : null;
    }

    /// <summary>
    /// One open 详情: it shows what the card already knew, and each answer (the server, TMDB, the other
    /// servers, the ratings) fills in its own part when it comes. Everything runs on the UI thread.
    /// </summary>
    private sealed partial class EngineDetail
    {
        private readonly ShellWindow _shell;
        private readonly TmdbCard? _card;
        private readonly bool _series;
        private ServerItem? _home;
        private readonly DetailMarks _marks = new();
        private int _homeRequest;
        private MediaItem? _parent, _nextUp;
        private TmdbDetail? _tmdb;
        private DecodedArt? _logo;
        /// <summary>The browsed server's own; only for the name it has there (it is usually in English).</summary>
        private DecodedArt? _ownLogo;
        private IReadOnlyList<ExternalRating> _ratings = [];
        private bool _tmdbKnown, _nextKnown, _copiesKnown, _open = true, _busy;
        private List<ServerItem> _copies = [];
        /// <summary>Each copy's episodes; null when that server did not answer.</summary>
        private readonly Dictionary<string, MediaItem[]?> _episodes = [];
        private readonly Dictionary<int, TmdbEpisode[]?> _seasons = [];
        private int? _season, _episode;
        // A ticket while loading, null once the current copy has answered.
        private readonly Dictionary<(string Server, string Item), object?> _asked = [];
        private readonly List<PlayerSource> _options = [];
        private readonly EngineTrialSession.CopyLookup _lookup = new();
        private readonly HashSet<(string Server, string Item)> _missingSources = [];
        private string? _target, _chosen;

        public EngineDetailSurface View { get; }

        private EngineTrialSession Engine => _shell.Engine;
        private MediaItem? Item => _home?.Item;
        private bool IsEpisode => Item?.Kind == ItemKind.Episode;

        public EngineDetail(ShellWindow shell, ServerItem home, int? season = null, int? episode = null)
        {
            (_shell, _home, _season, _episode) = (shell, home, season, episode);
            _series = home.Item.Kind == ItemKind.Series;
            View = new EngineDetailSurface(home.Item.Id) { Latency = shell.Engine.Latency };
        }

        public EngineDetail(ShellWindow shell, TmdbCard card)
        {
            (_shell, _card, _series, _nextKnown) = (shell, card, card.IsTv, true);
            View = new EngineDetailSurface($"tmdb-{card.Id}") { Latency = shell.Engine.Latency };
        }

        public void StopWarm() => _warming?.Cancel();

        public void Close()
        {
            _open = false;
            _warming?.Cancel();
            View.DetachLogo();
            _logo?.Dispose();
            _ownLogo?.Dispose();
            _logo = _ownLogo = null;
        }

        public void Start()
        {
            ShowTop();
            ShowSources(Options);
            _shell.WhenLoaded(View, () => View.FocusFirst(_shell._keyboard ? FocusState.Keyboard : FocusState.Programmatic));
            _ = Load();
        }

        /// <summary>After playing: the server knows a new position.</summary>
        public void Refresh()
        {
            _ = Run(LoadHome);
            foreach (var copy in _copies) AskEpisodes(copy);
            if (_series) return;
            foreach (var (server, item) in _options.Select(o => (o.ServerId, o.Item)).DistinctBy(o => (o.ServerId, o.Item.Id)).ToList())
            {
                if (_home is { } home && server == home.ServerId && item.Id == home.Item.Id) continue;
                _ = Run(async () => Renew(server, [await Engine.Item(server, item.Id)]));
            }
        }

        /// <summary>The versions on the page follow their item's new position.</summary>
        private void Renew(string server, IReadOnlyList<MediaItem> items)
        {
            for (var i = 0; i < _options.Count; i++)
                if (_options[i].ServerId == server && items.FirstOrDefault(e => e.Id == _options[i].Item.Id) is { } fresh) _options[i] = _options[i] with { Item = fresh };
        }

        private async Task Load()
        {
            var home = _home;
            // The card already identifies its own movie, episode or series.
            if (home is not null && !IsEpisode)
            {
                _copies = [home];
                AskEpisodes(home);
            }
            AskSources();
            var details = Task.WhenAll(Run(LoadHome), Run(LoadTmdb));
            _ = Run(() => LoadCopies(details));
            await details;
            if (!_open || _tmdb is null && home is null) return;
            await Run(async () =>
            {
                _ratings = _tmdb is { } t && (home is null || Item!.ImdbId is null && Item.TmdbId is not null) ? await Engine.RatingsOf(t)
                    : Item is { } item ? await Engine.RatingsOf(item, _parent) : [];
                ShowTop();
            });
        }

        /// <summary>One source failing leaves the rest of the page as it is.</summary>
        private async Task Run(Func<Task> step)
        {
            if (!_open) return;
            try { await step(); }
            catch (Exception e) when (e is EngineException or InvalidOperationException or FormException or TimeoutException)
            {
                AppLog.Write($"operation=detail stage={step.Method.Name} outcome=failed errorCode={e.GetType().Name}");
            }
            if (_open) ShowBelow();
        }

        // ---- what the servers and TMDB say ----

        private async Task LoadHome()
        {
            if (_home is not { } home) return;
            _ = Run(LoadBackdrop);
            if (_series) _ = Run(LoadNext);
            var request = ++_homeRequest;
            var revision = _marks.Revision;
            var fresh = await Engine.Item(home.ServerId, home.Item.Id);
            if (!_open || request != _homeRequest) return;
            fresh = fresh with { UserData = _marks.Merge(revision, Item?.UserData, fresh.UserData) };
            _home = new ServerItem(home.ServerId, fresh);
            Renew(home.ServerId, [fresh]);
            ShowTop();
            if (_ownLogo is null) _ = Run(async () =>
            {
                if (await _shell.ServerLogo(_home) is not { } logo) return;
                if (!_open || _ownLogo is not null) { logo.Dispose(); return; }
                _ownLogo = logo;
                ShowTop();
            });
            if (fresh is { Kind: ItemKind.Episode, SeriesId: { } series } && _parent is null) _parent = await Engine.Item(home.ServerId, series);
        }

        private async Task LoadNext()
        {
            try { _nextUp = await Engine.NextUp(_home!.ServerId, _home.Item.Id); }
            finally { _nextKnown = true; }
        }

        private async Task LoadBackdrop()
        {
            var art = _home is { } home ? await _shell.ServerArt(home.ServerId, home.Item, (int)HomeBackdropWidth, backdrop: true) : null;
            if (art is null && (_tmdb?.Card.BackdropPath ?? _card?.BackdropPath) is { Length: > 0 } path) art = await _shell.TmdbArt(path, "w1280", (int)HomeBackdropWidth);
            if (art is null || !_open || _backdrop) return;
            _backdrop = true;
            View.Backdrop(art);
        }

        private bool _backdrop;

        private async Task LoadTmdb()
        {
            if (_card is not null) _ = Run(LoadBackdrop);
            try
            {
                var id = _card?.Id ?? (!IsEpisode && long.TryParse(Item?.TmdbId, out var known) ? known : (long?)null);
                if (id is { } title) _tmdb = await Engine.TmdbTitle(_series, title);
            }
            finally { _tmdbKnown = true; }
            if (!_open || _tmdb is not { } t) return;
            ShowTop();
            ShowMore(t);
            _ = Run(LoadBackdrop);
            if (t.LogoPath is { Length: > 0 } logo)
                _ = Run(async () =>
                {
                    if (await _shell.TmdbArt(logo, "w500", 640) is not { } art || await art.Decode() is not { } decoded) return;
                    if (!_open) { decoded.Dispose(); return; }
                    _logo = decoded;
                    ShowTop();
                });
        }

        private async Task LoadCopies(Task details)
        {
            var series = _series || IsEpisode;
            ServerItem? Origin() => IsEpisode && _parent is { } parent ? new ServerItem(_home!.ServerId, parent) : _home;
            (string? Tmdb, string? Imdb) Ids()
            {
                var title = IsEpisode ? _parent : Item;
                return (title?.TmdbId ?? (_tmdb?.Card.Id ?? _card?.Id)?.ToString(CultureInfo.InvariantCulture), title?.ImdbId ?? _tmdb?.ImdbId);
            }
            try
            {
                void Show(IReadOnlyList<ServerItem> copies)
                {
                    if (!_open || _copies.Select(Key).SequenceEqual(copies.Select(Key))) return;
                    _copies = [.. copies];
                    foreach (var copy in _copies) if (!_episodes.ContainsKey(Key(copy))) AskEpisodes(copy);
                    ShowBelow();
                }
                // Publish indexed hits before metadata arrives. Use fresh names
                // and IDs for the one live search, including TMDB-only cards.
                TmdbCard? Card() => _home is null ? _tmdb?.Card ?? _card : null;
                if (_lookup.Failed.Count == 0 && (!IsEpisode || _parent is not null))
                    Show(Engine.LocalCopiesOf(Origin(), EngineTrialSession.DetailProbe(Origin(), series, Ids().Tmdb, Ids().Imdb, Card())));
                await details;
                if (!_open || IsEpisode && _parent is null) return;
                var ids = Ids();
                Show(await Engine.CopiesOf(Origin(), series, ids.Tmdb, ids.Imdb, Show, Card(), _lookup));
            }
            finally { _copiesKnown = true; }
        }

        private static string Key(ServerItem copy) => $"{copy.ServerId}/{copy.Item.Id}";

        /// <summary>A series' episodes on one server.</summary>
        private void AskEpisodes(ServerItem copy)
        {
            if (copy.Item.Kind != ItemKind.Series || !_asking.Add(Key(copy))) return;
            _ = Run(async () =>
            {
                MediaItem[]? found = null;
                try
                {
                    found = await Engine.EpisodesOf(copy);
                    Renew(copy.ServerId, found);
                }
                finally
                {
                    _episodes[Key(copy)] = found ?? _episodes.GetValueOrDefault(Key(copy));
                    _asking.Remove(Key(copy));
                }
            });
        }

        private readonly HashSet<string> _asking = [];

        // ---- which episode ----

        private List<MediaItem> Library => _copies.SelectMany(c => _episodes.GetValueOrDefault(Key(c)) ?? []).ToList();

        private bool EpisodesKnown => _copiesKnown && !_copies.Any(c => _asking.Contains(Key(c)));

        private (int Season, int Episode)? Begin(IReadOnlyList<MediaItem> library)
        {
            var start = _nextUp?.EpisodeNumber is not null ? _nextUp : PlayerRules.StartEpisode(library);
            return start?.EpisodeNumber is { } episode ? (start.SeasonNumber ?? 1, episode) : null;
        }

        private IReadOnlyList<(int Number, string Name)> AllSeasons => PlayerRules.SeasonList(_tmdb?.SeasonList ?? [], Library);

        private (int Season, int Episode, IReadOnlyList<TmdbEpisode> List) Place()
        {
            var library = Library;
            var seasons = PlayerRules.SeasonList(_tmdb?.SeasonList ?? [], library);
            var begin = Begin(library);
            var season = _season ?? begin?.Season ?? seasons.FirstOrDefault((Number: 1, Name: "")).Number;
            if (seasons.Count > 0 && !seasons.Any(s => s.Number == season)) season = seasons[0].Number;
            var list = PlayerRules.SeasonEpisodes(_seasons.GetValueOrDefault(season) ?? [], library, season);
            var episode = _episode ?? (begin?.Season == season ? begin?.Episode : null) ?? list.FirstOrDefault()?.Number ?? 1;
            return (season, episode, list);
        }

        /// <summary>TMDB's list of the season on the screen.</summary>
        private void AskSeason(int season)
        {
            if (_tmdb is not { } t || !t.SeasonList.Any(s => s.Number == season) || !_seasons.TryAdd(season, null)) return;
            _ = Run(async () =>
            {
                try { _seasons[season] = await Engine.TmdbSeason(t.Card.Id, season); }
                finally { _seasons[season] ??= []; }
            });
        }

        // ---- 播放资源 ----

        /// <summary>Asks every copy not asked yet for its versions of what is chosen now.</summary>
        private void AskSources()
        {
            if (_series && !_nextKnown && _episode is null) return; // else the first episode is asked everywhere, then the right one
            var place = _series ? Place() : default;
            var target = _series ? $"S{place.Season}E{place.Episode}" : "";
            if (target != _target)
            {
                // A wait for the old episode's versions must not get the new one's.
                (_target, _chosen) = (target, null);
                _options.Clear();
                _asked.Clear();
                _missingSources.Clear();
            }
            var visible = new HashSet<(string Server, string Item)>();
            if (IsEpisode) Ask(_home!.ServerId, Item!);
            foreach (var copy in _copies)
            {
                if (copy.Item.Kind == ItemKind.Movie) { Ask(copy.ServerId, copy.Item); continue; }
                var (season, number) = IsEpisode ? (Item!.SeasonNumber ?? 1, Item.EpisodeNumber) : (place.Season, place.Episode);
                if (number is null || copy.Item.Kind != ItemKind.Series) continue;
                foreach (var same in (_episodes.GetValueOrDefault(Key(copy)) ?? []).Where(e => (e.SeasonNumber ?? 1) == season && e.EpisodeNumber == number)) Ask(copy.ServerId, same);
            }

            // A refreshed index can remove a previously visible copy.
            if (_asked.Count != visible.Count)
            {
                foreach (var key in _asked.Keys.Except(visible).ToArray()) _asked.Remove(key);
                _missingSources.RemoveWhere(key => !visible.Contains(key));
                _options.RemoveAll(o => !visible.Contains((o.ServerId, o.Item.Id)));
            }

            void Ask(string server, MediaItem item)
            {
                var key = (server, item.Id);
                if (!visible.Add(key) || _asked.ContainsKey(key)) return;
                // A → B → A can have two requests for the same copy in flight.
                var ticket = _asked[key] = new object();
                var homeOwner = _shell._homeKept;
                bool Current() => _open && ReferenceEquals(ticket, _asked.GetValueOrDefault(key));
                _ = Run(async () =>
                {
                    PlayerSource? local = null;
                    PlayerSource[] found = [];
                    try
                    {
                        local = await Engine.DownloadedSource(server, item.Id);
                        if (!Current()) return;
                        if (local is not null && !_options.Any(s => s.VersionKey == local.VersionKey))
                        {
                            _options.Add(local);
                            ShowSelection();
                        }
                        // The index does not know how far a movie was watched.
                        var fresh = item.Kind == ItemKind.Movie && server != _home?.ServerId ? await Engine.Item(server, item.Id) : item;
                        if (!Current()) return;
                        if (fresh.Id != item.Id || fresh.Kind != item.Kind || fresh != item && !VioraEngineMethods.SameTitle(item, fresh)) return;
                        found = await Engine.SourcesOf(server, fresh);
                        if (fresh.Kind == ItemKind.Episode)
                        {
                            var parent = _copies.FirstOrDefault(c => c.ServerId == server && c.Item.Id == fresh.SeriesId)?.Item;
                            found = found.Select(source => source with { Parent = parent }).ToArray();
                        }
                        if (Current()) _shell.HomeQuality(homeOwner, server, fresh, found.Select(o => o.Source));
                    }
                    catch (Exception e) when (e is EngineException or InvalidOperationException or FormException or TimeoutException)
                    {
                        if (Current()) _missingSources.Add(key);
                        throw;
                    }
                    finally
                    {
                        if (Current())
                        {
                            _asked[key] = null;
                            if (local is not null && found.Any(o => o.VersionKey == local.VersionKey))
                                _options.RemoveAll(o => o.VersionKey == local.VersionKey);
                            _options.AddRange(found);
                            if (_home is { } home && home.ServerId == server && home.Item.Id == item.Id) Renew(server, [home.Item]);
                        }
                    }
                });
            }
        }

        private IReadOnlyList<PlayerSource> Options => Engine.Ranked(_options, _home?.ServerId);

        public IReadOnlyList<PlayerSource>? SourcesFor(string versionKey)
        {
            if (!_open || !_options.Any(o => o.VersionKey == versionKey)) return null;
            return Options;
        }

        private PlayerSource? Chosen(IReadOnlyList<PlayerSource> options) => options.FirstOrDefault(o => o.VersionKey == _chosen) ?? options.FirstOrDefault();

        private bool Loading => _asked.Values.Any(request => request is not null) || !EpisodesKnown || _series && !_nextKnown;

        private async void Play(PlayerSource choice, bool fromStart = false, bool manual = false)
        {
            if (_busy || !_open || _options.FirstOrDefault(s => s.VersionKey == choice.VersionKey) is not { } o) return;
            _busy = true;
            _warming?.Cancel();
            try
            {
                var at = fromStart ? 0 : Engine.ResumeAt(_options, o);
                await _shell.PlayOnEngine(new ServerItem(o.ServerId, o.Item), o.Source.Id, at, ask: false, manual: manual || _chosen == o.VersionKey);
            }
            catch (Exception e) { _shell.SayOnHome("播放失败：" + EngineTrialSession.Describe(e)); }
            finally { _busy = false; }
        }

        private string? _warmed;
        private CancellationTokenSource? _warming;

        private async void Warm(PlayerSource? o, long atMs)
        {
            if (o is not null && _warmed == o.VersionKey) return;
            _warming?.Cancel();
            _warmed = null;
            if (o is null || _busy || !_open) return;
            _warmed = o.VersionKey;
            using var stop = _warming = new CancellationTokenSource();
            try
            {
                await Task.Delay(1_500, stop.Token);
                if (_shell.TopDetail == this && _shell._mpvPage is null)
                    await Engine.Preload(o, atMs, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception e) when (Expected(e)) { MpvTrace.Write($"detail preload: {e.GetType().Name}"); }
            finally
            {
                if (ReferenceEquals(stop, _warming))
                {
                    _warming = null;
                    if (stop.IsCancellationRequested) _warmed = null;
                }
            }
        }

        // ---- drawing ----

        private void ShowBelow()
        {
            if (_series)
            {
                var (season, episode, list) = Place();
                AskSeason(season);
                ShowEpisodes(season, episode, list);
            }
            AskSources();
            ShowSelection();
        }

        private void ShowTop()
        {
            if (!_open) return;
            var item = Item;
            var card = _tmdb?.Card ?? _card;
            // A library that is not in Chinese shows TMDB's Chinese words.
            var translate = item is not null && !IsEpisode && card is not null && !PlayerRules.Chinese(item.Name) && PlayerRules.Chinese(card.Title);
            var title = item is null || translate ? card!.Title : item.Name;
            var overview = item is null || !PlayerRules.Chinese(item.Overview) && PlayerRules.Chinese(card?.Overview) || string.IsNullOrWhiteSpace(item.Overview)
                ? card?.Overview ?? item?.Overview ?? "" : item.Overview!;
            var genres = item is null || translate ? card!.Genres : item.Genres;
            var seasons = _series ? _tmdb?.Seasons ?? AllSeasons.Count(s => s.Number > 0) : 0;
            var minutes = item is not null ? item.RuntimeMs : _tmdb?.RuntimeMinutes * 60_000L;
            (_title, _overview) = (title, overview.Trim());
            View.Say(new DetailWords(title)
            {
                Logo = IsEpisode ? null : (title == item?.Name ? _ownLogo ?? _logo : _logo)?.Source,
                Under = IsEpisode ? item!.SeriesName is { } series ? $"{series}  {PlayerRules.EpisodeCode(item)}" : null
                    : item is null && card!.OriginalTitle is { } original && original != title ? original : null,
                Facts = string.Join("  •  ", new[]
                {
                    item is null ? _series ? "剧集" : "电影" : "", (item?.Year ?? (item is null ? card!.Year : null))?.ToString() ?? "", string.Join(" / ", genres.Take(3)),
                    !_series && minutes is > 0 and var ms ? PlayerRules.Duration(ms) : "", seasons > 0 ? $"{seasons} 季" : "", item?.OfficialRating ?? "",
                }.Where(s => s.Length > 0)),
                Tagline = item is null ? _tmdb?.Tagline : null, Overview = _overview, OverviewLines = item is null ? 4 : 3,
                RatingScope = _series ? "整剧评分" : IsEpisode ? "单集评分" : null,
                Library = item?.CommunityRating, Tmdb = item is null ? card!.Rating : null, Ratings = _ratings,
            });
            ShowButtons();
        }

        private string _title = "", _overview = "";

        private void ShowButtons(IReadOnlyList<PlayerSource>? options = null)
        {
            if (!_open) return;
            options ??= Options;
            var chosen = Chosen(options);
            var resume = Engine.ResumeAt(options, chosen);
            Warm(chosen, resume);
            var episode = chosen?.Item is { } playing ? PlayerRules.EpisodeCode(playing) : null;
            var place = _target is { Length: > 0 } t ? " " + t : "";
            var label = chosen is null ? Loading ? "正在获取资源" : _series ? $"暂无{place} 资源" : "暂无可播放资源"
                : resume > 0 ? $"继续{(episode is null ? "" : " " + episode)} · {PlayerRules.Clock(resume / 1000.0)}" : $"播放{(episode is null ? "" : " " + episode)}";
            var buttons = new List<DetailButton>
            {
                new("play", label, chosen is not null || Loading ? PlayerIcons.PlayArrow : PlayerIcons.Block, chosen is null ? null : () => Play(chosen), Large: true),
            };
            if (chosen is not null && resume > 0) buttons.Add(new("restart", "从头播放", PlayerIcons.Replay, () => Play(chosen, fromStart: true)));
            if (IsEpisode && Item!.SeriesId is not null) buttons.Add(new("series", "选集", PlayerIcons.FormatListNumbered, () => _shell.OpenWatched(Item!, _home!.ServerId)));
            if (_overview.Length > 0) buttons.Add(new("overview", "完整简介", PlayerIcons.Subject, () => View.Overview(_title, _overview)));
            if (Item is { } item)
            {
                var favorite = _marks.Favorite.Pending ?? item.UserData?.Favorite == true;
                var played = _marks.Played.Pending ?? item.UserData?.Played == true;
                buttons.Add(new("favorite", favorite ? "取消收藏" : "收藏", favorite ? PlayerIcons.Favorite : PlayerIcons.FavoriteBorder,
                    () => Mark(_marks.Favorite, !favorite), Round: true));
                buttons.Add(new("played", played ? "标记未看" : "标记已看", played ? PlayerIcons.CheckCircle : PlayerIcons.Check,
                    () => Mark(_marks.Played, !played), Round: true));
            }
            if (chosen is { Source.IsRemote: false, Item.Kind: ItemKind.Movie or ItemKind.Episode })
            {
                DownloadState? state = null;
                var unavailable = false;
                try { state = Engine.DownloadOf(chosen, EnginePlaces.DownloadDir)?.State; }
                catch (Exception e) when (e is EngineException.Storage or System.IO.IOException or UnauthorizedAccessException)
                {
                    // Reading the status can initialize the download directory. A disconnected
                    // Videos drive must not prevent the online title from opening.
                    unavailable = true;
                    AppLog.Write($"operation=detailDownloadStatus outcome=failed errorCode={e.GetType().Name}");
                }
                buttons.Add(new("download", unavailable ? "下载目录不可用，请检查存储设备和权限后重试" : state switch
                {
                    DownloadState.Done => "已下载（到「下载」页播放或删除）", DownloadState.Downloading => "下载中", DownloadState.Queued => "等待下载",
                    _ => $"下载这个版本（{PlayerRules.Resolution(chosen.Source)}{(chosen.Source.Size is { } size ? " · " + PlayerRules.Size(size) : "")}）",
                }, state switch
                {
                    DownloadState.Done => PlayerIcons.DownloadDone, DownloadState.Downloading or DownloadState.Queued => PlayerIcons.Downloading, _ => PlayerIcons.Download,
                }, () => Download(chosen), Round: true));
                if (chosen.Item is { Kind: ItemKind.Episode, SeriesId: { Length: > 0 }, EpisodeNumber: not null })
                    buttons.Add(new("batchDownload", "批量下载", PlayerIcons.CloudDownloadOutlined, () => BatchDownload(chosen), Round: true));
            }
            ServerItem? library = null;
            if (_home is null && _copies.Count > 0)
            {
                library = chosen?.LibraryCopy(_copies) ?? _copies[0];
                buttons.Add(new("library", "媒体库详情", PlayerIcons.VideoLibraryOutlined, () => _shell.Open(new EngineDetail(_shell, library)), Round: true));
            }
            // Keep pointer focus unless the buttons or the targets captured by their handlers changed.
            var said = (string.Join("|", buttons.Select(b => $"{b.Key} {b.Name} {b.Icon} {b.Run is null}")),
                chosen?.VersionKey, library?.ServerId, library?.Item.Id);
            if (said == _said) return;
            _said = said;
            View.Actions(buttons);
        }

        private (string Labels, string? Version, string? LibraryServer, string? LibraryItem) _said;

        private async void Mark(DetailMarks.Field field, bool value)
        {
            if (!_open || _home is null) return;
            var favorite = field == _marks.Favorite;
            var server = _home.ServerId;
            var account = Engine.AccountOf(server);
            bool Current() => !_shell._exiting && ReferenceEquals(account, Engine.AccountOf(server));
            try
            {
                await field.Set(value, Current, wanted => favorite
                    ? Engine.SetFavorite(server, _home.Item, wanted)
                    : Engine.SetPlayed(server, _home.Item, wanted),
                    confirmed =>
                    {
                        var item = _home.Item with { UserData = _marks.Apply(field, _home.Item.UserData, confirmed) };
                        _home = _home with { Item = item };
                        Renew(_home.ServerId, [item]);
                        if (_shell._exiting) return;
                        if (_shell._enginePage is EngineListPage page && page is CollectionPage or ServerPage) page.Return();
                        if (!favorite) _shell.RefreshResume();
                        if (field.Pending == confirmed)
                            _shell.SayOnHome(favorite ? confirmed ? "已收藏" : "已取消收藏"
                                : confirmed ? "已标记为已看" : "已标记为未看");
                    }, () => { if (Current()) ShowButtons(); });
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (Current()) _shell.SayOnHome("操作失败：" + EngineTrialSession.Describe(e));
            }
        }

        private async void Download(PlayerSource o)
        {
            if (_downloadDialog || !CanDownload) return;
            _downloadDialog = true;
            try
            {
                System.IO.Directory.CreateDirectory(EnginePlaces.DownloadDir);
                DownloadSelection? selection = null;
                if (Engine.DownloadOf(o, EnginePlaces.DownloadDir) is null)
                {
                    selection = await ChooseDownload(o.Source);
                    if (selection is null || !CanDownload) return;
                    if (selection is { Primary: null, Secondary: null, Danmaku: false }) selection = null;
                }
                switch (await Engine.ToggleDownload(o, EnginePlaces.DownloadDir, selection))
                {
                    case DownloadAction.OpenDownloads:
                        if (_open && _shell.TopDetail == this) _shell.SelectPage(ShellPage.Downloads);
                        return;
                    case DownloadAction.Paused: _shell.SayOnHome("已暂停下载"); break;
                    case DownloadAction.Resumed: _shell.SayOnHome("继续下载"); break;
                    case DownloadAction.Started: _shell.SayOnHome("已开始下载，可在「下载」页查看进度"); break;
                    case DownloadAction.VideoOnly: _shell.SayOnHome("视频已加入下载，附件保存失败"); break;
                }
            }
            catch (Exception e) { _shell.SayOnHome("下载失败：" + EngineTrialSession.Describe(e)); }
            finally { _downloadDialog = false; }
            ShowButtons();
        }

        private void ShowEpisodes(int season, int episode, IReadOnlyList<TmdbEpisode> list)
        {
            var seasons = AllSeasons;
            var shown = $"{season}: {string.Join(", ", seasons)}";
            if (shown != _drawnSeasons)
            {
                _drawnSeasons = shown;
                View.Seasons(seasons, season, number =>
                {
                    (_season, _episode) = (number, null);
                    ShowBelow();
                });
            }
            if (list.Count == 0)
            {
                var waiting = !_tmdbKnown || !EpisodesKnown || _seasons.TryGetValue(season, out var asked) && asked is null;
                _drawnEpisodes = null;
                View.Episodes(null, waiting ? "正在加载剧集…" : "没有找到这一季的剧集信息");
                return;
            }
            var library = _copies.SelectMany(c => (_episodes.GetValueOrDefault(Key(c)) ?? []).Select(e => new ServerItem(c.ServerId, e)))
                .Where(e => (e.Item.SeasonNumber ?? 1) == season && e.Item.EpisodeNumber is not null)
                .DistinctBy(e => e.Item.EpisodeNumber).ToDictionary(e => e.Item.EpisodeNumber!.Value);
            // A server that did not answer is not a missing episode.
            var sure = EpisodesKnown && _copies.Count > 0 && _copies.All(c => _episodes.GetValueOrDefault(Key(c)) is not null);
            var today = DateTime.Today;
            var row = new MediaRow(seasons.Count == 1 ? seasons[0].Name : "", MediaCardShape.Landscape, list.Select(e =>
            {
                var have = library.GetValueOrDefault(e.Number);
                DateTime? aired = DateTime.TryParseExact(e.AirDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
                var upcoming = aired > today;
                var status = string.Join(" · ", new[] { upcoming ? "未播出" : "", have is not null ? "已入库" : sure && !upcoming ? "无资源" : "" }.Where(s => s.Length > 0));
                var on = e.Number == episode;
                return new MediaCard($"{season}/{e.Number}", $"{e.Number}. {e.Name}", () =>
                {
                    if (on && Chosen(Options) is { } play) { Play(play); return; }
                    (_season, _episode) = (season, e.Number);
                    ShowBelow();
                })
                {
                    Subtitle = string.Join(" · ", new[]
                    {
                        aired is { } date ? $"{(upcoming ? "预计播出 " : "")}{date:yyyy-MM-dd}" : have is null || _tmdb is not null ? "播出日期待定" : "",
                        e.RuntimeMinutes is > 0 and var minutes ? $"{minutes} 分钟" : "",
                    }.Where(s => s.Length > 0)),
                    Tag = status.Length > 0 ? status : on ? "已选择" : null, Chosen = on,
                    Progress = have?.Item.UserData is { Played: true } ? 1
                        : have?.Item is { RuntimeMs: > 0 and var length, UserData.PositionMs: > 0 and var at } ? (double)at / length : null,
                    Picture = () => Still(have, e.StillPath),
                };
            }).ToList());
            var drawn = row.Title + string.Join("\n", row.Cards.Select(c => $"{c.Key} {c.Title} {c.Subtitle} {c.Tag} {c.Chosen} {c.Progress} {library.ContainsKey(int.Parse(c.Key.Split('/')[1]))}"));
            if (drawn == _drawnEpisodes) return;
            _drawnEpisodes = drawn;
            View.Episodes(row, show: $"{season}/{episode}", latest: library.Keys.Select(n => (int?)n).Max());
        }

        private string? _drawnEpisodes, _drawnSeasons, _drawnSources;

        private async Task<MediaArt?> Still(ServerItem? have, string? path) =>
            (have is null ? null : await _shell.ServerArt(have.ServerId, have.Item, 800))
            ?? (path is { Length: > 0 } ? await _shell.TmdbArt(path, "w500", 800) : null);

        private void ShowSelection()
        {
            if (!_open) return;
            var options = Options;
            ShowSources(options);
            ShowButtons(options);
        }

        private void RetryMissing()
        {
            if (!_open || Loading) return;
            foreach (var key in _missingSources) _asked.Remove(key);
            _missingSources.Clear();
            foreach (var copy in MissingSeries().ToArray()) AskEpisodes(copy);
            if (_lookup.Failed.Count > 0)
            {
                _copiesKnown = false;
                _ = Run(() => LoadCopies(Task.CompletedTask));
            }
            ShowBelow();
        }

        private IEnumerable<ServerItem> MissingSeries() => _copies.Where(c => c.Item.Kind == ItemKind.Series &&
            _episodes.TryGetValue(Key(c), out var rows) && rows is null);

        private void ShowSources(IReadOnlyList<PlayerSource> options)
        {
            if (!_open) return;
            var missed = Loading ? 0 : _lookup.Failed.Concat(_missingSources.Select(k => k.Server))
                .Concat(MissingSeries().Select(c => c.ServerId)).Distinct().Count();
            var empty = options.Count == 0 && !Loading ? missed > 0 ? $"重试未响应的服务器（{missed}）" : EmptyMessage() : null;
            var chosen = Chosen(options);
            var drawn = $"{Loading} {missed} {empty} {_target} {chosen?.VersionKey}\n{string.Join("\n", options.Select(o => o.VersionKey))}";
            if (drawn == _drawnSources) return;
            _drawnSources = drawn;
            View.Sources(options, chosen, Loading, _series ? _target : IsEpisode ? PlayerRules.EpisodeCode(Item!) : null, empty, o =>
            {
                _chosen = o.VersionKey;
                ShowSelection();
            }, o => Play(o, manual: true), missed, RetryMissing);

            string EmptyMessage()
            {
                if (Engine.LastServer() is null) return "还没有添加服务器";
                if (!_series) return "暂未找到播放资源";
                if (_copies.Count == 0) return "暂未找到资源";
                var place = Place();
                return $"暂未找到第 {place.Season} 季第 {place.Episode} 集的播放资源";
            }
        }

        private void ShowMore(TmdbDetail t) => View.More(
            new MediaRow("演职员", MediaCardShape.Person, t.Cast.Select(_shell.PersonCard).ToList()),
            new MediaRow("相似推荐", MediaCardShape.Poster, t.Recommendations.Select(_shell.TitleCard).ToList()));

        /// <summary>For the CI pictures.</summary>
        public string Describe => $"{(_home is null ? "tmdb" : "library")} title, tmdb {_tmdb is not null}, logo {_logo is not null}, copies {_copies.Count}, versions {_options.Count}, loading {Loading}, ratings {_ratings.Count}, cast {_tmdb?.Cast.Length ?? 0}, similar {_tmdb?.Recommendations.Length ?? 0}"
            + (_series ? $", seasons {AllSeasons.Count}, at {_target}, episodes {Place().List.Count}" : "");
    }
}
#endif
