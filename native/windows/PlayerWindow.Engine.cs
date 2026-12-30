#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using Viora.WinUI.EngineTrial;
using Microsoft.UI.Xaml;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace Viora.WinUI;

/// <summary>
/// A media-server title in this player (the stable app's player chrome). The engine
/// recorder survives a decoder fallback or a change of subtitle.
/// </summary>
internal sealed record ServerStream(
    Uri Url, string Title, long StartMs,
    EngineTrialSession.PlaybackRecorder Recorder,
    Func<long, Task<ServerStream?>> Replay,
    Func<long, Task<Uri?>>? Transcode)
{
    public Action? Activate { get; init; }
    /// <summary>External subtitles Windows can show (SRT / WebVTT / TTML), in the captions menu.</summary>
    public IReadOnlyList<Uri> Subtitles { get; init; } = [];
    /// <summary>片头片尾 for a known length (asked once the length is known).</summary>
    public Func<long, Task<IReadOnlyList<ServerSkip>>>? Segments { get; init; }
    public Func<Task<(uniffi.viora_engine.DanmakuComment[] Comments, long ShiftMs)?>>? Danmaku { get; init; }
    /// <summary>在线字幕 (OpenSubtitles / 射手网) for this title: the 字幕 menu offers a search.</summary>
    public Func<Task<ServerOnlineSubtitles>>? OnlineSubtitles { get; init; }
    /// <summary>The title and controls shared by downloaded and streamed files.</summary>
    public PlayerContext? Context { get; init; }
}

/// <summary>The title behind a stream: its versions, episodes, danmaku and 片头片尾.</summary>
internal sealed record PlayerContext(uniffi.viora_engine.MediaItem Item, string ServerId, uniffi.viora_engine.MediaSource Source)
{
    public required TrialPlayback Playback { get; init; }
    public string VersionKey => PlayerSource.KeyFor(ServerId, Item, Source);
    public IReadOnlyList<PlayerSource> Sources { get; init; } = [];
    /// <summary>What the open detail page lists for this version (every server): null when no page lists it.</summary>
    public Func<string, (IReadOnlyList<PlayerSource> Known, Task<IReadOnlyList<PlayerSource>>? All)?>? Listed { get; init; }
    /// <summary>Resolve the target without changing playback or the active server.</summary>
    public required Func<PlayerSource, Task<ServerStream?>> PrepareSource { get; init; }
    public required Func<uniffi.viora_engine.MediaItem, Task<ServerStream?>> PrepareEpisode { get; init; }
    public required Func<uniffi.viora_engine.MediaItem, Task<string?>> Picture { get; init; }
    public required Func<Task<(uniffi.viora_engine.DanmakuTrack Track, long ShiftMs)?>> Danmaku { get; init; }
    public required Func<long, Task<uniffi.viora_engine.SkipSegment[]>> Segments { get; init; }
    public required Func<uniffi.viora_engine.SubtitleLanguage, Task<ServerOnlineSubtitles>> Subtitles { get; init; }
    /// <summary>The timeline's pictures, when the server has them.</summary>
    public Func<Task<uniffi.viora_engine.Previews?>>? Previews { get; init; }
    public Func<Task<uniffi.viora_engine.Chapter[]>>? Chapters { get; init; }
    public string UserAgent { get; init; } = "";
}

internal sealed record ServerSkip(long StartMs, long EndMs, string Label);

/// <summary>What an online search found: one line per subtitle, sources that failed, and the picked one as a
/// file or an address (null: the server has it, but lists it only the next time).</summary>
internal sealed record ServerOnlineSubtitles(IReadOnlyList<string> Labels, IReadOnlyList<string> Errors, Func<int, Task<string?>> Download)
{
    /// <summary>The server's plugins may not be used with this account.</summary>
    public bool Denied { get; init; }
}

public sealed partial class PlayerWindow
{
    private ServerStream? _server;
    private bool _serverTranscoded;

    private Button? _serverSkip;
    private DanmakuLayer? _serverDanmaku;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _serverWatch;
    private IReadOnlyList<ServerSkip>? _serverSegments;
    private bool _serverSegmentsAsked;
    private ServerSkip? _serverInside;
    private readonly HashSet<ServerSkip> _serverDismissed = [];

    internal void OpenServerStream(ServerStream stream, bool transcoded = false)
    {
        if (transcoded) _server = null; // the same title goes on: no stop report in between
        else ServerStopped(_player, false);
        try
        {
            Start(() =>
            {
                var media = MediaSource.CreateFromUri(stream.Url);
                foreach (var subtitle in stream.Subtitles) media.ExternalTimedTextSources.Add(TimedTextSource.CreateFromUri(subtitle));
                return media;
            }, null, stream.StartMs, video: null, localSubtitles: true);
        }
        catch
        {
            // Start tears down the decoder while the recorder is detached for a fallback.
            _server = stream;
            ServerStopped(null, false);
            throw;
        }
        _server = stream;
        _serverTranscoded = transcoded;
        PlayerTitle.Text = stream.Title;
        StartServerExtras(stream, transcoded);
    }

    /// <summary>The skip button (片头 / 片尾) and the danmaku layer, over the picture.</summary>
    private void StartServerExtras(ServerStream stream, bool transcoded)
    {
        if (_serverSkip is null)
        {
            _serverDanmaku = new DanmakuLayer { IsHitTestVisible = false };
            PlayerRoot.Children.Insert(PlayerRoot.Children.IndexOf(Video) + 1, _serverDanmaku);
            _serverSkip = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 48, 180), Padding = new Thickness(28, 12, 28, 12), FontSize = 20,
                CornerRadius = new CornerRadius(26), Visibility = Visibility.Collapsed,
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x14, 0x14, 0x14)),
            };
            _serverSkip.Click += (_, _) => SkipServerSegment();
            PlayerRoot.Children.Add(_serverSkip);
        }
        if (!transcoded)
        {
            _serverSegments = null;
            _serverSegmentsAsked = false;
            _serverDismissed.Clear();
            _serverDanmaku!.Comments = [];
            if (stream.Danmaku is { } danmaku) _ = LoadServerDanmaku(stream, danmaku);
        }
        var player = _player;
        _serverDanmaku!.Clock = () => _player is { } p && ReferenceEquals(p, player) ? (long)p.PlaybackSession.Position.TotalMilliseconds : null;
        var watch = _serverWatch ??= DispatcherQueue.CreateTimer();
        watch.Interval = TimeSpan.FromMilliseconds(500);
        watch.Tick -= WatchServerSegments;
        watch.Tick += WatchServerSegments;
        watch.Start();
    }

    private async Task LoadServerDanmaku(ServerStream stream, Func<Task<(uniffi.viora_engine.DanmakuComment[] Comments, long ShiftMs)?>> load)
    {
        try
        {
            if (await load() is not { } found || !ReferenceEquals(_server, stream) || _serverDanmaku is not { } layer) return;
            layer.ShiftMs = found.ShiftMs;
            layer.Comments = found.Comments;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Log("serverDanmaku", "failed", ex.GetType().Name); }
    }

    private void WatchServerSegments(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_server is not { } stream || _player is not { } player) { ShowServerSkip(null); return; }
        ShowWantedSubtitle();
        long at, duration;
        try
        {
            at = (long)player.PlaybackSession.Position.TotalMilliseconds;
            duration = (long)player.PlaybackSession.NaturalDuration.TotalMilliseconds;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return; }
        if (!_serverSegmentsAsked && duration > 0 && stream.Segments is { } segments)
        {
            _serverSegmentsAsked = true;
            _ = Ask();
            async Task Ask()
            {
                try
                {
                    var found = await segments(duration);
                    if (ReferenceEquals(_server, stream)) _serverSegments = found;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Log("serverSegments", "failed", ex.GetType().Name); }
            }
        }
        var inside = _serverSegments?.FirstOrDefault(s => at >= s.StartMs && at < s.EndMs && !_serverDismissed.Contains(s));
        if (ReferenceEquals(inside, _serverInside)) return;
        if (_serverInside is { } left) _serverDismissed.Add(left); // played through or left: don't offer it again
        ShowServerSkip(inside);
    }

    private void ShowServerSkip(ServerSkip? segment)
    {
        _serverInside = segment;
        if (_serverSkip is not { } button) return;
        button.Visibility = segment is null ? Visibility.Collapsed : Visibility.Visible;
        if (segment is not null) button.Content = segment.Label;
    }

    private void SkipServerSegment()
    {
        if (_serverInside is not { } segment || _player is not { } player) return;
        _serverDismissed.Add(segment);
        Release("serverSkip", () =>
        {
            var end = Math.Min(segment.EndMs, (long)player.PlaybackSession.NaturalDuration.TotalMilliseconds);
            player.PlaybackSession.Position = TimeSpan.FromMilliseconds(end);
            if (_progress is { } state) state.SeekTargetMs = end;
        });
        ShowServerSkip(null);
        Video.Focus(FocusState.Programmatic);
    }

    private void ReportServerProgress(long? confirmedMs = null)
    {
        if (_server is not { } stream || _player is not { } player || Seeking || _progress is not { Started: true }) return;
        try
        {
            var session = player.PlaybackSession;
            if (session.PlaybackState is not (MediaPlaybackState.Playing or MediaPlaybackState.Paused)) return;
            _ = stream.Recorder.Sample(confirmedMs ?? session.Position.Ticks / TimeSpan.TicksPerMillisecond, session.PlaybackState == MediaPlaybackState.Paused);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Log("serverProgress", "failed", $"0x{ex.HResult:X8}"); }
    }

    private void ServerStopped(MediaPlayer? player, bool ended)
    {
        if (_server is not { } stream) return;
        _server = null;
        _serverWatch?.Stop();
        ShowServerSkip(null);
        if (_serverDanmaku is { } layer) { layer.Clock = null; layer.Comments = []; }
        long? position = null, duration = null;
        if (player is not null && (ended || !Seeking && _progress is { Started: true }))
            Release("serverPosition", () =>
            {
                position = (ended ? player.PlaybackSession.NaturalDuration : player.PlaybackSession.Position).Ticks / TimeSpan.TicksPerMillisecond;
                duration = player.PlaybackSession.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond;
            });
        _ = stream.Recorder.Stop(position, ended, duration);
    }

    private long RecoveryPosition(ServerStream stream)
    {
        var at = stream.Recorder.LastPosition ?? stream.StartMs;
        if (!Seeking && _progress is { Started: true } && _player is { } player)
            Release("serverPosition", () =>
            {
                var actual = player.PlaybackSession.Position.Ticks / TimeSpan.TicksPerMillisecond;
                if (actual > 0) at = actual;
            });
        return at;
    }

    /// <summary>Windows can't decode the original: once, ask the server for a transcoded stream and go on from there.</summary>
    private bool TryServerTranscode()
    {
        if (_server is not { Transcode: { } transcode } stream || _serverTranscoded) return false;
        var at = RecoveryPosition(stream);
        Status.Text = "这个片源 Windows 解不了，正在改用服务器转码…";
        _ = Switch();
        return true;

        async Task Switch()
        {
            Uri? url = null;
            try { url = await transcode(at); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Log("serverTranscode", "failed", ex.GetType().Name); }
            if (_closed || !ReferenceEquals(_server, stream)) return;
            if (url is null) { Stop(); Status.Text = "这个片源 Windows 解不了，服务器也没法转码。"; return; }
            try { OpenServerStream(stream with { Url = url, StartMs = at }, transcoded: true); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log("serverTranscode", "failed", ex.GetType().Name);
                Stop();
                Status.Text = "服务器转码失败：" + EngineTrialSession.Describe(ex);
            }
        }
    }

    // ---- 在线字幕: search, pick one, then the same title goes on from the same spot with it shown. ----

    private Uri? _serverWantedSubtitle;
    private int _serverWantedTicks;

    private void AddOnlineSubtitleRow(IList<MenuFlyoutItemBase> rows)
    {
        if (_server is not { OnlineSubtitles: { } search } stream) return;
        if (rows.Count > 0) rows.Add(new MenuFlyoutSeparator());
        var row = new MenuFlyoutItem { Text = "在线搜索字幕…" };
        row.Click += (_, _) => _ = SearchOnlineSubtitles(stream, search);
        rows.Add(row);
    }

    private async Task SearchOnlineSubtitles(ServerStream stream, Func<Task<ServerOnlineSubtitles>> search)
    {
        bool Current() => !_closed && ReferenceEquals(_server, stream) && _player is not null;
        if (!Current() || _asking) return;
        Status.Text = "正在找字幕…";
        try
        {
            var found = await search();
            if (!Current()) return;
            if (found.Labels.Count == 0)
            {
                Status.Text = "没找到字幕" + (found.Errors.Count > 0 ? "（" + string.Join("；", found.Errors) + "）" : "");
                return;
            }
            Status.Text = "";
            var list = new ListView { ItemsSource = found.Labels.ToList(), SelectedIndex = 0, MaxHeight = 420 };
            var dialog = new ContentDialog
            {
                Title = "在线字幕", Content = list, PrimaryButtonText = "使用", CloseButtonText = "取消",
                RequestedTheme = ElementTheme.Dark,
            };
            if (await ShowPlayerDialog(dialog, "Player.SubtitleDialog") != ContentDialogResult.Primary ||
                !Current() || list.SelectedIndex < 0) return;
            Status.Text = "正在下载字幕…";
            var path = await found.Download(list.SelectedIndex);
            if (!Current()) return;
            if (path is null)
            {
                Status.Text = "字幕已下载到服务器，重新打开播放后可在字幕菜单里选择";
                return;
            }
            if (System.IO.Path.GetExtension(path).ToLowerInvariant() is ".ass" or ".ssa")
            {
                Status.Text = "这条是 ASS 特效字幕，Windows 系统播放器显示不了，换一条 SRT 的试试";
                return;
            }
            var at = RecoveryPosition(stream);
            var subtitle = new Uri(path);
            var transcoded = _serverTranscoded;
            // Same title, same spot: no stop report, danmaku and 片头片尾 stay (as after a transcode switch).
            OpenServerStream(stream with { StartMs = at, Subtitles = [.. stream.Subtitles, subtitle] }, transcoded: true);
            _serverTranscoded = transcoded;
            _serverWantedSubtitle = subtitle;
            _serverWantedTicks = 0;
            Status.Text = "";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log("onlineSubtitles", "failed", ex.GetType().Name);
            if (Current()) Status.Text = "字幕没下载成功：" + EngineTrialSession.Describe(ex);
        }
    }

    /// <summary>Tracks show up a moment after opening: turn the chosen online subtitle on (and keep it on for a few seconds over the default pick).</summary>
    private void ShowWantedSubtitle()
    {
        if (_serverWantedSubtitle is null || _localRateOwner is not { } item) return;
        if (++_serverWantedTicks > 20) { _serverWantedSubtitle = null; return; }
        try
        {
            var tracks = item.TimedMetadataTracks;
            int wanted = -1;
            for (int i = 0; i < tracks.Count; i++)
                if (tracks[i].TimedMetadataKind is TimedMetadataKind.Caption or TimedMetadataKind.Subtitle &&
                    item.Source.ExternalTimedMetadataTracks.Contains(tracks[i])) wanted = i;
            if (wanted < 0) return;
            for (int i = 0; i < tracks.Count; i++)
            {
                if (tracks[i].TimedMetadataKind is not (TimedMetadataKind.Caption or TimedMetadataKind.Subtitle)) continue;
                var mode = i == wanted ? TimedMetadataTrackPresentationMode.PlatformPresented : TimedMetadataTrackPresentationMode.ApplicationPresented;
                if (tracks.GetPresentationMode((uint)i) != mode) tracks.SetPresentationMode((uint)i, mode);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Log("onlineSubtitleShow", "failed", $"0x{ex.HResult:X8}"); _serverWantedSubtitle = null; }
    }

#if DEBUG
    internal UIElement ShotRoot => PlayerRoot;
    internal string ShotState => _player is { } p
        ? $"{p.PlaybackSession.PlaybackState} at {p.PlaybackSession.Position:mm\\:ss} of {p.PlaybackSession.NaturalDuration:mm\\:ss}; status '{Status.Text}'"
        : $"no player; status '{Status.Text}'";
#endif

    /// <summary>Esc / close on a server title: report and close the window (the shell page is behind it).</summary>
    private bool CloseServerStream()
    {
        if (_server is null) return false;
        Stop();
        Close();
        return true;
    }
}
#endif
