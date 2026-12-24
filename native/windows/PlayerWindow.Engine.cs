#if VIORA_ENGINE
using System;
using System.Threading.Tasks;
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
    Func<long, Task<Uri?>>? Transcode);

public sealed partial class PlayerWindow
{
    private ServerStream? _server;
    private bool _serverTranscoded;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _serverReporter;

    internal void OpenServerStream(ServerStream stream, bool transcoded = false)
    {
        if (transcoded) _server = null; // the same title goes on: no stop report in between
        else ServerStopped(_player, false);
        Start(() => MediaSource.CreateFromUri(stream.Url), null, stream.StartMs, video: null, localSubtitles: true);
        _server = stream;
        _serverTranscoded = transcoded;
        PlayerTitle.Text = stream.Title;
        var reporter = _serverReporter ??= DispatcherQueue.CreateTimer();
        reporter.Interval = TimeSpan.FromSeconds(10);
        reporter.Tick -= ReportServerProgress;
        reporter.Tick += ReportServerProgress;
        reporter.Start();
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
