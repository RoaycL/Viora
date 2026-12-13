using System;
using System.Diagnostics;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.System;

namespace Viora.WinUI;

public sealed partial class PlayerWindow : Window
{
    private MediaPlayer? _player;
    private MediaSource? _source;
    private bool _closed;
    private int _request;
    private Guid _session;
    private bool _seeking;
    private Action? _unhook;
    private readonly Stopwatch _elapsed = new();

    public PlayerWindow() => InitializeComponent();

    private async void OpenFile(object sender, RoutedEventArgs args)
    {
        if (!OpenButton.IsEnabled || _closed) return;
        OpenButton.IsEnabled = false;
        int request = ++_request;
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id)
            {
                FileTypeFilter = { ".mp4", ".m4v", ".mkv", ".mov", ".webm", ".avi", ".wmv", ".ts" }
            };
            var result = await picker.PickSingleFileAsync();
            if (result is null || request != _request) return;

            // Do not replace the playing file on picker cancellation or a failed lookup.
            var file = await StorageFile.GetFileFromPathAsync(result.Path);
            if (request == _request) await ChooseStart(file, request);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (request != _request) return;
            string reason = ex switch
            {
                UnauthorizedAccessException => "没有读取权限，请选择有权访问的文件。",
                FileNotFoundException => "文件已移动或删除，请重新选择。",
                _ => "无法打开文件，请检查文件是否可读及 Windows 媒体组件是否可用。"
            };
            Status.Text = $"{reason} (0x{ex.HResult:X8})";
        }
        finally
        {
            if (!_closed) OpenButton.IsEnabled = true;
        }
    }

    private void Start(StorageFile file, LocalBookmark? bookmark, long startMs)
    {
        Stop();
        _progress = new PlaybackProgress(startMs);
        _session = _progress.Id;
        _seeking = false;
        _bookmark = bookmark;
        _elapsed.Restart();
        try
        {
            _source = MediaSource.CreateFromStorageFile(file);
            _player = new MediaPlayer();
            Bind(_player, _progress);
            Video.SetMediaPlayer(_player);
            Video.Visibility = Visibility.Visible;
            Hint.Visibility = Visibility.Collapsed;
            CloseButton.IsEnabled = true;
            Status.Text = "正在打开视频…";
            Log("open", "started");
            _player.Source = _source;
            Video.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            Log("open", "failed", $"0x{ex.HResult:X8}");
            Stop();
            throw;
        }
    }

    private void Bind(MediaPlayer player, PlaybackProgress state)
    {
        // Capture the generation at registration, not delivery. A queued callback can outlive
        // both the native player and a later open of the very same file.
        var queue = DispatcherQueue;
        var session = player.PlaybackSession;
        bool opened = false;
        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(15);
        void Dispatch(Action action) => queue.TryEnqueue(() =>
        {
            if (_closed || state.Closed || state != _progress) return;
            try { action(); }
            catch (Exception ex)
            {
                Log("callback", "failed", $"0x{ex.HResult:X8}");
                Stop();
                Status.Text = $"播放操作失败，请重新打开视频。 (0x{ex.HResult:X8})";
            }
        });

        void Opened(MediaPlayer sender, object args) => Dispatch(() =>
        {
            if (opened) return;
            opened = true;
            Log("mediaOpened", "ok"); // Not proof of a rendered frame.
            if (state.PositionMs > 0)
            {
                long target = PlaybackProgress.ResumePosition(state.PositionMs,
                    session.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond, session.CanSeek);
                if (target > 0) session.Position = TimeSpan.FromMilliseconds(target);
                else
                {
                    _bookmark = null;
                    Notice("该视频无法跳到原进度，已从头播放，本次不覆盖记录。");
                }
            }
            player.Play();
            Status.Text = "K 暂停 / 继续    J、L 快退 / 快进 10 秒    Esc 退出播放";
        });

        void Changed(MediaPlaybackSession sender, object args) => Dispatch(() =>
        {
            if (!opened) return;
            if (session.PlaybackState == MediaPlaybackState.Playing)
            {
                if (!state.Started)
                {
                    state.Playing();
                    if (state.PositionMs == 0) Save(state, 0); // Confirmed restart, not picker intent.
                }
                timer.Start();
            }
            else if (session.PlaybackState == MediaPlaybackState.Paused)
            {
                timer.Stop();
                Checkpoint();
            }
        });

        void Sought(MediaPlaybackSession sender, object args) => Dispatch(() => _seeking = false);

        void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args) =>
            Dispatch(() => OnFailed(args.Error, args.ExtendedErrorCode?.HResult));
        void Ended(MediaPlayer sender, object args) => Dispatch(() =>
        {
            Stop(ended: true);
            Status.Text = "播放完毕。按 Ctrl + O 重新选择视频。";
        });
        void Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) =>
            Dispatch(Checkpoint);

        _unhook = () =>
        {
            Release("timer", timer.Stop);
            Release("unsubscribeTick", () => timer.Tick -= Tick);
            Release("unsubscribeOpened", () => player.MediaOpened -= Opened);
            Release("unsubscribeFailed", () => player.MediaFailed -= Failed);
            Release("unsubscribeEnded", () => player.MediaEnded -= Ended);
            Release("unsubscribeSeek", () => session.SeekCompleted -= Sought);
            Release("unsubscribeState", () => session.PlaybackStateChanged -= Changed);
        };
        player.MediaOpened += Opened;
        player.MediaFailed += Failed;
        player.MediaEnded += Ended;
        session.PlaybackStateChanged += Changed;
        session.SeekCompleted += Sought;
        timer.Tick += Tick;
    }

    private void OnFailed(MediaPlayerError error, int? code)
    {
        string reason = error switch
        {
            MediaPlayerError.SourceNotSupported => "系统不支持此格式或文件已损坏，请换用 H.264 / AAC 的 MP4。",
            MediaPlayerError.DecodingError => "解码失败，请检查系统解码器或换一个片源。",
            MediaPlayerError.NetworkError => "无法读取远程文件，请先复制到本机。",
            _ => "播放中断，请检查文件和 Windows 媒体组件。"
        };
        string detail = code is int hr ? $"{error}:0x{hr:X8}" : error.ToString();
        Log("playback", "failed", detail);
        Stop();
        Status.Text = $"{reason} ({detail})";
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_asking) return;
        if (e.Key == VirtualKey.Escape && (_player != null || !OpenButton.IsEnabled))
        {
            e.Handled = true;
            if (Video.IsFullWindow) Video.IsFullWindow = false;
            else CloseFile(sender, e);
            return;
        }
        if (_player is not { } player || e.Key is not (VirtualKey.K or VirtualKey.J or VirtualKey.L)) return;
        e.Handled = true;
        if (e.KeyStatus.WasKeyDown) return;
        try
        {
            var session = player.PlaybackSession;
            if (e.Key == VirtualKey.K)
            {
                if (session.PlaybackState == MediaPlaybackState.Playing) player.Pause();
                else player.Play();
            }
            else if (session.CanSeek && session.NaturalDuration > TimeSpan.Zero)
            {
                var nextMs = SeekPosition.TargetMs(session.Position.Ticks / TimeSpan.TicksPerMillisecond,
                    e.Key == VirtualKey.J ? -10_000 : 10_000,
                    session.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond);
                session.Position = TimeSpan.FromMilliseconds(nextMs);
                if (_progress is { Started: true } state)
                {
                    _seeking = true;
                    state.Seek(nextMs);
                    Save(state, nextMs);
                }
            }
            else Status.Text = "当前片源暂不支持跳转。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log("control", "failed", $"0x{ex.HResult:X8}");
            Status.Text = $"操作失败，请稍后重试或重新打开视频。 (0x{ex.HResult:X8})";
        }
    }

    private void CloseFile(object sender, RoutedEventArgs args)
    {
        ++_request;
        Stop();
        Status.Text = "已关闭。按 Ctrl + O 重新选择视频。";
        OpenButton.Focus(FocusState.Programmatic);
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        ++_request;
        Stop();
        Release("drainBookmarks", () => _writes.GetAwaiter().GetResult());
    }

    private void Stop(bool ended = false)
    {
        var player = _player;
        if (_progress is { } state)
        {
            Sample();
            long? duration = null;
            if (ended && player != null)
                Release("duration", () => duration = player.PlaybackSession.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond);
            if (state.Finish(duration) is long position)
                Release("saveBookmark", () => Save(state, ended ? 0 : position));
        }
        _progress = null;
        _bookmark = null;
        _unhook?.Invoke();
        _unhook = null;
        var source = _source;
        _player = null;
        _source = null;
        if (player is not null)
        {
            // A failed decoder or a closing window must not prevent subsequent releases.
            Release("pause", () => { if (player.PlaybackSession.CanPause) player.Pause(); });
            Release("clearSource", () => player.Source = null);
            Release("detach", () => Video.SetMediaPlayer(null));
            Release("disposePlayer", player.Dispose);
        }
        if (source is not null) Release("disposeSource", source.Dispose);
        if (!_closed)
        {
            Release("resetView", () =>
            {
                Video.Visibility = Visibility.Collapsed;
                Hint.Visibility = Visibility.Visible;
                CloseButton.IsEnabled = false;
            });
        }
    }

    private void Release(string stage, Action action)
    {
        try { action(); }
        catch (Exception ex) { Log(stage, "failed", $"0x{ex.HResult:X8}"); }
    }

    private void Log(string stage, string outcome, string code = "none") =>
        Debug.WriteLine($"Viora local playback: session={_session:D} stage={stage} elapsedMs={_elapsed.ElapsedMilliseconds} outcome={outcome} code={code} engine=windows-media");
}
