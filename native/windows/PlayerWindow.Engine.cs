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
/// side is passed in as callbacks: progress reports every 10 s and on close, and a
/// transcoded address to fall back to once when Windows can't decode the original.
/// </summary>
internal sealed record ServerStream(
    Uri Url, string Title, long StartMs,
    Func<long, bool, Task> Progress,
    Func<long, Task> Stopped,
    Func<long, Task<Uri?>>? Transcode)
{
    /// <summary>External subtitles Windows can show (SRT / WebVTT / TTML), in the captions menu.</summary>
    public IReadOnlyList<Uri> Subtitles { get; init; } = [];
    /// <summary>片头片尾 for a known length (asked once the length is known).</summary>
    public Func<long, Task<IReadOnlyList<ServerSkip>>>? Segments { get; init; }
    public Func<Task<(uniffi.viora_engine.DanmakuComment[] Comments, long ShiftMs)?>>? Danmaku { get; init; }
}

internal sealed record ServerSkip(long StartMs, long EndMs, string Label);

public sealed partial class PlayerWindow
{
    private ServerStream? _server;
    private bool _serverTranscoded;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _serverReporter;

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
        Start(() =>
        {
            var media = MediaSource.CreateFromUri(stream.Url);
            foreach (var subtitle in stream.Subtitles) media.ExternalTimedTextSources.Add(TimedTextSource.CreateFromUri(subtitle));
            return media;
        }, null, stream.StartMs, video: null, localSubtitles: true);
        _server = stream;
        _serverTranscoded = transcoded;
        PlayerTitle.Text = stream.Title;
        var reporter = _serverReporter ??= DispatcherQueue.CreateTimer();
        reporter.Interval = TimeSpan.FromSeconds(10);
        reporter.Tick -= ReportServerProgress;
        reporter.Tick += ReportServerProgress;
        reporter.Start();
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
        });
        ShowServerSkip(null);
        Video.Focus(FocusState.Programmatic);
    }

    private void ReportServerProgress(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_server is not { } stream || _player is not { } player) return;
        try
        {
            var session = player.PlaybackSession;
            if (session.PlaybackState is not (MediaPlaybackState.Playing or MediaPlaybackState.Paused)) return;
            _ = stream.Progress((long)session.Position.TotalMilliseconds, session.PlaybackState == MediaPlaybackState.Paused);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Log("serverProgress", "failed", $"0x{ex.HResult:X8}"); }
    }

    /// <summary>Called from Stop with the player still attached: the server hears where playback ended.</summary>
    private void ServerStopped(MediaPlayer? player, bool ended)
    {
        if (_server is not { } stream) return;
        _server = null;
        _serverReporter?.Stop();
        _serverWatch?.Stop();
        ShowServerSkip(null);
        if (_serverDanmaku is { } layer) { layer.Clock = null; layer.Comments = []; }
        long position = 0;
        if (player is not null)
            Release("serverPosition", () => position = (long)(ended ? player.PlaybackSession.NaturalDuration : player.PlaybackSession.Position).TotalMilliseconds);
        _ = stream.Stopped(position);
    }

    /// <summary>Windows can't decode the original: once, ask the server for a transcoded stream and go on from there.</summary>
    private bool TryServerTranscode()
    {
        if (_server is not { Transcode: { } transcode } stream || _serverTranscoded) return false;
        long at = 0;
        if (_player is { } player) Release("serverFailurePosition", () => at = (long)player.PlaybackSession.Position.TotalMilliseconds);
        at = Math.Max(at, stream.StartMs);
        Status.Text = "这个片源 Windows 解不了，正在改用服务器转码…";
        _ = Switch();
        return true;

        async Task Switch()
        {
            Uri? url = null;
            try { url = await transcode(at); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Log("serverTranscode", "failed", ex.GetType().Name); }
            if (_closed) return;
            if (url is null) { Stop(); Status.Text = "这个片源 Windows 解不了，服务器也没法转码。"; return; }
            OpenServerStream(stream with { Url = url, StartMs = at }, transcoded: true);
        }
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
