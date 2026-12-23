using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
#if DEBUG
using System.Threading;
#endif
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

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

    private readonly KeyboardSeek _preview = new();
    private readonly Func<long> _getSeekStepMs;
    private readonly Func<SubtitleChoice>? _getSubtitleChoice;
    private readonly Action<LocalHistory.Video?>? _remember;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _seekTimer;

    public PlayerWindow() : this(static () => SeekPreference.Default * 1000L) { }

    internal PlayerWindow(Func<long> getSeekStepMs, Action<LocalHistory.Video?>? remember = null,
        Func<SubtitleChoice>? getSubtitleChoice = null)
    {
        _getSeekStepMs = getSeekStepMs;
        _getSubtitleChoice = getSubtitleChoice;
        _remember = remember;
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.XamlInitializeEnter);
#endif
        InitializeComponent();
        InitializePlayerChrome();
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.XamlInitializeReturn);
#endif
        try { SeekPosition.CheckAbi(); }
        catch (Exception failure) when (failure is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            OpenButton.IsEnabled = false;
            Status.Text = "无法加载 Viora Rust 播放核心。请重新解压完整安装包。";
            Log("initialize_core", "failed", failure.GetType().Name);
        }
        // The full-window presenter can put the video outside the root Grid's key route.
        // Handled events are ignored if both elements see the same press.
        Video.PreviewKeyDown += OnPreviewKeyDown;
        // Only the decoded picture owns this gesture. Header, timeline, dialogs and the
        // optional Windows transport keep their own input and never bubble through Video.
        Video.IsDoubleTapEnabled = true;
        Video.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, e) =>
        {
            if (!CanUsePictureInput) return;
            e.Handled = true;
            HandleWindowKey(VirtualKey.F, repeat: false);
        }), true);
        Video.PointerWheelChanged += OnPictureWheel;
        // A direct transport-bar drag wins over an uncommitted keyboard preview.
        Video.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, _) => CancelPreview()), true);
    }

    private bool CanUsePictureInput => HasLocalOverlay && !_useSystemTransport && !Video.IsFullWindow &&
        !_closed && !_asking && _openChromeMenus == 0 && OpenButton.IsEnabled && _progress is { Started: true };

    private void OnPictureWheel(object sender, PointerRoutedEventArgs e)
    {
        if (!CanUsePictureInput || _player is not { } player) return;
        var point = e.GetCurrentPoint(Video);
        var wheel = point.Properties;
        if (point.PointerDeviceType != PointerDeviceType.Mouse || wheel.IsHorizontalMouseWheel || wheel.MouseWheelDelta == 0) return;
        e.Handled = true;
        try
        {
            // The legacy picture surface stepped once per delivered event, including fine wheel deltas.
            KeyboardVolume.Apply(player, wheel.MouseWheelDelta > 0 ? VirtualKey.Up : VirtualKey.Down, repeat: false);
            ShowPlayerChrome();
            RefreshBottomChrome();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ControlFailed("pictureWheelVolume", ex); }
    }

#if VIORA_CI_LOCAL_PLAYER_STAGES
    private bool _initialSurfaceLayoutTraced;
#endif

    private void OnSurfaceSizeChanged(object sender, SizeChangedEventArgs args)
    {
#if VIORA_CI_LOCAL_PLAYER_STAGES
        bool initialLayout = !_initialSurfaceLayoutTraced;
        _initialSurfaceLayoutTraced = true;
        if (initialLayout) LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.FirstSurfaceLayoutEnter);
#endif
        if (_chromeReady) LayoutPlayerChrome(args.NewSize.Width);
#if VIORA_CI_LOCAL_PLAYER_STAGES
        if (initialLayout) LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.FirstSurfaceLayoutReturn);
#endif
    }

    private async void OpenFile(object sender, RoutedEventArgs args) => await ChooseFileAsync();

    private async void OpenFileAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        // The application shortcut remains active while the visual chrome is hidden;
        // a scoped synthetic player still cannot open an ordinary local file.
        if (_closed || _openChromeMenus != 0 || !OpenButton.IsEnabled || OpenButton.Visibility != Visibility.Visible) return;
        args.Handled = true;
        await ChooseFileAsync();
    }

    internal Task OpenFromShellAsync(string? selectedPath, LocalHistory.Video? replay)
    {
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.DispatchEnter);
#endif
        return ShellLocalOpen.DispatchAsync(
            canChoose: !_closed && OpenButton.IsEnabled,
            hasMedia: _player is not null || _source is not null,
            explicitSelection: selectedPath is not null || replay is not null,
            choose: () => ChooseFileAsync(selectedPath, replay));
    }

    internal async Task ChooseFileAsync(string? selectedPath = null, LocalHistory.Video? replay = null)
    {
#if DEBUG
        if (_httpsFixtureWindow) return;
#endif
#if VIORA_CI_LOCAL_PLAYER_STAGES
        LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.ChooseFileEnter);
#endif
        if (!OpenButton.IsEnabled || _closed) return;
        CancelPreview();
        OpenButton.IsEnabled = false;
        ArmVisibleBottomRefresh();
        int request = ++_request;
        try
        {
            if (replay is not null) selectedPath = replay.FilePath;
            if (selectedPath is null)
            {
                var picker = new FileOpenPicker(AppWindow.Id);
                foreach (string suffix in LocalVideoLibrary.Extensions) picker.FileTypeFilter.Add(suffix);
                selectedPath = (await picker.PickSingleFileAsync())?.Path;
            }
            if (selectedPath is null || request != _request) return;

            // Do not replace the playing file on picker cancellation or a failed lookup.
#if VIORA_CI_LOCAL_PLAYER_STAGES
            LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.StorageFileEnter);
#endif
            var file = await StorageFile.GetFileFromPathAsync(selectedPath);
#if VIORA_CI_LOCAL_PLAYER_STAGES
            LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.StorageFileReturn);
#endif
            if (request == _request) await ChooseStart(file, request, replay);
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
#if VIORA_CI_LOCAL_PLAYER_STAGES
            LocalPlayerCrashStages.Mark(LocalPlayerCrashStages.Stage.ChooseFileFailure);
#endif
            Status.Text = $"{reason} (0x{ex.HResult:X8})";
        }
        finally
        {
            if (!_closed) OpenButton.IsEnabled = true;
        }
    }

#if DEBUG
    private Windows.Storage.Streams.IRandomAccessStream? _sampleStream;
    private HttpsFixtureSource? _httpsFixtureSource;
    private bool _httpsFixtureWindow;

    internal void PlayHttpsFixture(HttpsFixtureSource source, HttpsFixtureResume? resume = null)
    {
        if (_closed || _player is not null || _httpsFixtureWindow)
            throw new InvalidOperationException("Expected a new synthetic player window.");
        _httpsFixtureWindow = true;
        Title = "Viora · 合成样片";
        OpenButton.Visibility = Visibility.Collapsed;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CloseButton, "返回片库");
        ToolTipService.SetToolTip(CloseButton, "返回片库");
        // No bookmark, local history, chooser access or Stop ticket.
        Start(() =>
        {
            _httpsFixtureSource = source;
            _httpsResume = resume;
            return source.Open();
        }, bookmark: null, startMs: 0);
    }
    private long _sampleResumeTicks;
    private bool _searchSample;
    private const string SampleResumeUnavailable = "无法确认测试服务器进度，已从头播放；不会写入进度。";
    internal System.Threading.Tasks.TaskCompletionSource? CatalogSmokeFrame { get; set; }
    internal System.Threading.Tasks.TaskCompletionSource<long>? CatalogSmokeResume { get; set; }
    internal string CatalogSmokeResumeStatus { get; private set; } = "not requested";
    internal bool CatalogSmokeResumeWarning => ResumeNotice.Visibility == Visibility.Visible &&
        ResumeNotice.Text == SampleResumeUnavailable;
    internal bool CatalogSmokeRangeWarning => ResumeNotice.Visibility == Visibility.Visible &&
        ResumeNotice.Text != SampleResumeUnavailable;

    internal void PlayCatalogSample(ProviderPreview.Sample sample, bool fromSearch = false)
    {
        if (_closed || !OpenButton.IsEnabled) return;
        if (_player is not null)
        {
            Status.Text = "请先关闭当前视频，再播放测试样片。";
            return;
        }
        try
        {
            if (Environment.GetEnvironmentVariable("VIORA_DEBUG_CATALOG") != "1" || !CatalogPreview.IsFixtureClip(sample.Bytes))
                throw new InvalidDataException("Expected a verified debug sample.");
            ResumeNotice.Visibility = Visibility.Collapsed;
            Start(() =>
            {
                _sampleResumeTicks = sample.ResumeTicks;
                _searchSample = fromSearch;
                _sampleStopTicket = sample.Ticket;
                _sampleStream = new MemoryStream(sample.Bytes, writable: false).AsRandomAccessStream();
                return MediaSource.CreateFromStream(_sampleStream, "video/mp4");
            }, bookmark: null, startMs: 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log("openSample", "failed", $"0x{ex.HResult:X8}");
            Status.Text = $"无法打开测试样片，请检查调试构建及测试开关。 (0x{ex.HResult:X8})";
        }
    }
#endif

    private void Start(Func<MediaSource> createSource, LocalBookmark? bookmark, long startMs,
        LocalHistory.Video? video = null, bool localSubtitles = false)
    {
        Stop();
        // Read the latest saved value only for an accepted source, not on
        // window creation, picker cancellation, or a resume dialog dismissal.
        _preview.BeginSource(_getSeekStepMs());
        _progress = new PlaybackProgress(startMs);
        _session = _progress.Id;
        _seeking = false;
        _bookmark = bookmark;
        _elapsed.Restart();
        try
        {
            _source = createSource();
            _player = new MediaPlayer();
#if DEBUG
            if (_httpsResume is not null)
            {
                _player.AutoPlay = false;
                _player.IsMuted = true;
                _player.IsVideoFrameServerEnabled = true;
                Video.AreTransportControlsEnabled = false;
            }
            else if (CatalogSmokeFrame is { } frame && (_sampleStream is not null || _httpsFixtureSource is not null))
            {
                // Decode a frame from the actual app player. Frame-server mode does NOT paint MediaPlayerElement.
                _player.IsMuted = true;
                _player.IsVideoFrameServerEnabled = true;
                // The 500 ms Debug History clip must be alive when the test
                // continues after the decoded-frame and resume callbacks. Do
                // not loop ordinary media, Home local playback, or Search.
                if (_sampleStream is not null && CatalogSmokeResume is not null)
                    _player.IsLoopingEnabled = true;
                _player.VideoFrameAvailable += (_, _) => frame.TrySetResult();
                _player.MediaFailed += (_, args) =>
                    frame.TrySetException(new InvalidOperationException($"Debug app sample failed: {args.Error}."));
            }
#endif
            var choice = localSubtitles && _getSubtitleChoice != null ? _getSubtitleChoice() : SubtitleChoice.Auto;
            // A bare MediaSource has no selectable AudioTracks list. Keep one item per
            // accepted local file, even under Auto; only explicit choices touch captions.
            var item = localSubtitles ? new MediaPlaybackItem(_source) : null;
            _localRateOwner = item;
            Bind(_player, _progress, video, choice == SubtitleChoice.Auto ? null : item, choice);
            Video.IsTabStop = localSubtitles; // WinUI skips the surface by default.
            Video.SetMediaPlayer(_player);
            ConfigureBottomChrome();
            Video.Visibility = Visibility.Visible;
            Hint.Visibility = Visibility.Collapsed;
            SetPlayerChromeTitle(video);
            CloseButton.IsEnabled = true;
            Status.Text = "正在打开视频…";
            Log("open", "started");
            _player.Source = item is null ? _source : item;
            Video.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            Log("open", "failed", $"0x{ex.HResult:X8}");
            Stop();
            throw;
        }
    }

    private void Bind(MediaPlayer player, PlaybackProgress state, LocalHistory.Video? video,
        MediaPlaybackItem? item, SubtitleChoice choice)
    {
        // Capture the generation at registration, not delivery. A queued callback can outlive
        // both the native player and a later open of the very same file.
        var queue = DispatcherQueue;
        var session = player.PlaybackSession;
        bool opened = false;
#if DEBUG
        var httpsResume = _httpsResume;
        var resumeSmoke = _sampleStream is not null ? CatalogSmokeResume : null;
        long requestedSampleResumeMs = 0;
        long? firstSampleSeekMs = null;
        int sampleSeekCallbacks = 0;
        if (resumeSmoke is not null) CatalogSmokeResumeStatus = "waiting for MediaOpened";
#endif
        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(15);
        var seekTimer = _seekTimer = queue.CreateTimer();
        seekTimer.IsRepeating = false;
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

        // Proof-only candidate scope: ordinary accepted, fully opened local MPEG-4.
        // A path extension alone never arms observers; verify the live player again after attaching.
        bool eligibleFile = video is not null && !video.FilePath.StartsWith(@"\\", StringComparison.Ordinal)
            && string.Equals(Path.GetExtension(video.FilePath), ".mp4", StringComparison.OrdinalIgnoreCase);
        bool observePause = false, noQuietMode = false, pauseSeen = false;
        int observationQueued = 0;
        void OnPauseProperty(object sender, object args)
        {
            if (!System.Threading.Volatile.Read(ref observePause) ||
                System.Threading.Interlocked.Exchange(ref observationQueued, 1) != 0) return;
            if (!queue.TryEnqueue(() =>
            {
                System.Threading.Interlocked.Exchange(ref observationQueued, 0);
                if (!observePause || _closed || state.Closed || !ReferenceEquals(_progress, state) || !ReferenceEquals(_player, player)) return;
                ArmVisibleBottomRefresh();
            })) System.Threading.Interlocked.Exchange(ref observationQueued, 0);
        }
        void EndObservation()
        {
            if (!observePause) return;
            System.Threading.Volatile.Write(ref observePause, false);
            Release("removePauseVolume", () => player.VolumeChanged -= OnPauseProperty);
            Release("removePauseMute", () => player.IsMutedChanged -= OnPauseProperty);
            Release("removePauseRate", () => session.PlaybackRateChanged -= OnPauseProperty);
            Release("removePauseDuration", () => session.NaturalDurationChanged -= OnPauseProperty);
            Release("removePauseRanges", () => session.SeekableRangesChanged -= OnPauseProperty);
            Release("removePausePosition", () => session.PositionChanged -= OnPauseProperty);
        }
        bool Quiet() => eligibleFile && !noQuietMode && pauseSeen && opened && !state.Closed && state.Started &&
            ReferenceEquals(player, _player) && ReferenceEquals(state, _progress) && HasLocalOverlay &&
            !_closed && !_asking && OpenButton.IsEnabled && _openChromeMenus == 0 && !_useSystemTransport &&
            !Video.IsFullWindow && PlayerBottom.Visibility == Visibility.Visible &&
            !_timelinePointerDown && _pendingTimelineOwner is null && !_seeking &&
            _seekTimer?.IsRunning != true && _timelineCommit?.IsRunning != true &&
            SeekPreview.Visibility != Visibility.Visible && session.PlaybackState == MediaPlaybackState.Paused &&
            session.NaturalDuration.Ticks > 0 && session.CanSeek;
        void SleepBottomIfQuiet()
        {
            try
            {
                if (!Quiet()) { EndObservation(); return; }
                if (!observePause)
                {
                    System.Threading.Volatile.Write(ref observePause, true); // teardown also covers an exception part-way through subscription
                    player.VolumeChanged += OnPauseProperty;
                    player.IsMutedChanged += OnPauseProperty;
                    session.PlaybackRateChanged += OnPauseProperty;
                    session.NaturalDurationChanged += OnPauseProperty;
                    session.SeekableRangesChanged += OnPauseProperty;
                    session.PositionChanged += OnPauseProperty;
                    RefreshBottomChrome(); // take the final snapshot AFTER all subscriptions
                    if (_bottomRefresh?.IsRunning != true || !Quiet()) { EndObservation(); return; }
                }
                _bottomRefresh?.Stop();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                noQuietMode = true;
                EndObservation();
                Log("pauseOverlayObserve", "pollingFallback", $"0x{ex.HResult:X8}");
            }
        }
        _afterBottomRefresh = SleepBottomIfQuiet;
        _subtitleDefaults = item == null ? null : new SubtitleDefaults(item, choice);
        void ApplySubtitles()
        {
            if (!opened || _subtitleDefaults == null) return;
            try { _subtitleDefaults.Apply(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _subtitleDefaults = null;
                Log("defaultSubtitle", "failed", $"0x{error.HResult:X8}");
                Notice("默认字幕设置未能应用，请在播放器中手动切换。");
            }
        }
        void TracksChanged(MediaPlaybackItem sender, Windows.Foundation.Collections.IVectorChangedEventArgs args) =>
            Dispatch(ApplySubtitles);

        void Opened(MediaPlayer sender, object args) => Dispatch(() =>
        {
            if (opened) return;
            opened = true;
            Log("mediaOpened", "ok"); // Not proof of a rendered frame.
#if DEBUG
            if (httpsResume is not null)
            {
                BeginHttpsResume(httpsResume, player, Dispatch);
                return;
            }
            if (_sampleStream is not null)
            {
                long duration = session.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond;
                bool canSeek = session.CanSeek;
                long target = SeekPosition.ProviderResumeMs(_sampleResumeTicks, duration, canSeek);
                if (resumeSmoke is not null)
                    CatalogSmokeResumeStatus = $"target={target}ms duration={duration}ms canSeek={canSeek} callbacks=0";
                if (target > 0)
                {
                    Volatile.Write(ref requestedSampleResumeMs, target);
                    session.Position = TimeSpan.FromMilliseconds(target);
                }
                else
                {
                    _sampleStopAuthorized = target == 0;
                    if (target < 0) Notice(_sampleResumeTicks < 0 ? SampleResumeUnavailable :
                        "测试服务器进度不适用于当前样片，已从头播放；不会写入进度。");
                    resumeSmoke?.TrySetResult(target);
                }
            }
            else
#endif
            if (state.PositionMs > 0)
            {
                long target = SeekPosition.LocalResumeMs(state.PositionMs,
                    session.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond, session.CanSeek);
                if (target > 0) session.Position = TimeSpan.FromMilliseconds(target);
                else
                {
                    _bookmark = null;
                    Notice("该视频无法跳到原进度，已从头播放，本次不覆盖记录。");
                }
            }
            ApplySubtitles();
#if DEBUG
            // The short fixture can advance beyond the accepted seek margin in a
            // single UI queue turn. For this isolated probe, start its clock only
            // after observing the actual positive resume seek.
            if (resumeSmoke is null || requestedSampleResumeMs <= 0)
#endif
                player.Play();
            Status.Text = PlayerChrome.PlayingShortcutHint;
        });

        void Changed(MediaPlaybackSession sender, object args) => Dispatch(() =>
        {
            if (!opened) return;
            pauseSeen = session.PlaybackState == MediaPlaybackState.Paused;
            if (!pauseSeen) EndObservation();
            ArmVisibleBottomRefresh();
            if (session.PlaybackState == MediaPlaybackState.Playing)
            {
                if (state.Playing())
                {
                    if (state.PositionMs == 0) Save(state, 0); // Confirmed restart, not picker intent.
                    _remember?.Invoke(video);
                }
                timer.Start();
            }
            else if (session.PlaybackState == MediaPlaybackState.Paused)
            {
                timer.Stop();
                Checkpoint();
            }
        });

        void Sought(MediaPlaybackSession sender, object args)
        {
#if DEBUG
            if (httpsResume is not null && !httpsResume.Ready)
            {
                ObserveHttpsSeek(httpsResume, player, sender, Dispatch);
                return;
            }
            long targetAtCallback = Volatile.Read(ref requestedSampleResumeMs);
            long callbackMs = _elapsed.ElapsedMilliseconds;
            long actual = -1;
            Exception? readError = null;
            if (targetAtCallback > 0)
            {
                try { actual = sender.Position.Ticks / TimeSpan.TicksPerMillisecond; }
                catch (Exception error) when (error is not OutOfMemoryException) { readError = error; }
            }
#endif
            Dispatch(() =>
            {
                _seeking = false;
                ArmVisibleBottomRefresh();
#if DEBUG
                if (targetAtCallback <= 0 || targetAtCallback != requestedSampleResumeMs) return;
                if (readError is not null)
                {
                    CatalogSmokeResumeStatus = $"target={targetAtCallback}ms callback position read failed 0x{readError.HResult:X8}";
                    resumeSmoke?.TrySetException(new InvalidOperationException(CatalogSmokeResumeStatus, readError));
                    return;
                }

                if (resumeSmoke is not null)
                {
                    sampleSeekCallbacks++;
                    firstSampleSeekMs ??= actual;
                    CatalogSmokeResumeStatus = $"target={targetAtCallback}ms callbacks={sampleSeekCallbacks} " +
                        $"first={firstSampleSeekMs}ms last={actual}ms queue={_elapsed.ElapsedMilliseconds - callbackMs}ms";
                }
                // Ignore decoder preroll. Use the native event snapshot, not the clock
                // after queue delivery, and never authorize a different/closed generation.
                if (actual < 0 || Math.Abs(actual - targetAtCallback) > 50) return;
                _sampleStopAuthorized = true;
                Volatile.Write(ref requestedSampleResumeMs, 0);
                if (resumeSmoke is not null)
                {
                    resumeSmoke.TrySetResult(actual);
                    player.Play();
                }
#endif
            });
        }

        void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args) =>
            Dispatch(() => OnFailed(args.Error, args.ExtendedErrorCode?.HResult));
        void Ended(MediaPlayer sender, object args) => Dispatch(() =>
        {
#if DEBUG
            if (_searchSample && OpenButton.IsEnabled)
            {
                Stop(ended: true);
                Close();
                return;
            }
#endif
            Stop(ended: true);
#if DEBUG
            if (_httpsFixtureWindow) { Status.Text = "测试样片已播放完毕。按 Esc 返回片库。"; return; }
#endif
            Status.Text = "播放完毕。按 Ctrl + O 重新选择视频。";
        });
        void Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) =>
            Dispatch(Checkpoint);

        void CommitSeek(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) =>
            Dispatch(() =>
            {
                // Dispatch checks the session identity before accessing the new player's preview.
                long? target = _preview.TakeDue(_elapsed.ElapsedMilliseconds, out int wait);
                if (wait > 0) { ArmSeek(wait); return; }
                if (target is not long ms) return;
                SeekPreview.Visibility = Visibility.Collapsed;
                try
                {
                    long duration = session.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond;
                    if (!session.CanSeek || duration <= 0)
                    {
                        Status.Text = "当前片源暂不支持跳转。";
                        return;
                    }
                    ms = SeekPosition.TargetMs(ms, 0, duration);
                    session.Position = TimeSpan.FromTicks(ms * TimeSpan.TicksPerMillisecond);
                    _seeking = true;
                    state.Seek(ms);
                    Save(state, ms);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { ControlFailed("seek", ex); }
            });

        seekTimer.Tick += CommitSeek;
        _unhook = () =>
        {
            _afterBottomRefresh = null;
            EndObservation();
            Release("seekTimer", seekTimer.Stop);
            Release("unsubscribeCommit", () => seekTimer.Tick -= CommitSeek);
            Release("timer", timer.Stop);
            Release("unsubscribeTick", () => timer.Tick -= Tick);
            if (item != null) Release("unsubscribeSubtitles", () => item.TimedMetadataTracksChanged -= TracksChanged);
            Release("unsubscribeOpened", () => player.MediaOpened -= Opened);
            Release("unsubscribeFailed", () => player.MediaFailed -= Failed);
            Release("unsubscribeEnded", () => player.MediaEnded -= Ended);
            Release("unsubscribeSeek", () => session.SeekCompleted -= Sought);
            Release("unsubscribeState", () => session.PlaybackStateChanged -= Changed);
        };
        if (item != null) item.TimedMetadataTracksChanged += TracksChanged;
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

    private void ArmSeek(int ms)
    {
        if (_seekTimer is not { } timer) return;
        timer.Stop();
        timer.Interval = TimeSpan.FromMilliseconds(ms);
        timer.Start();
        ArmVisibleBottomRefresh();
    }

    private void CancelPreview()
    {
        _preview.Cancel();
        _seekTimer?.Stop();
        if (!_closed) SeekPreview.Visibility = Visibility.Collapsed;
    }

    private static bool Down(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void HandleWindowKey(VirtualKey key, bool repeat)
    {
        // Keep a held Escape from closing the file after it exits full-window mode.
        if (repeat) return;
        try
        {
            if (key == VirtualKey.F)
            {
                if (HasLocalOverlay)
                {
                    ChangeLocalFullscreen(!IsLocalFullscreen);
                    return;
                }
                Video.IsFullWindow = !Video.IsFullWindow;
                SyncSystemTransport();
            }
            else if (key is VirtualKey.Escape or VirtualKey.Back)
            {
                if (IsLocalFullscreen) ChangeLocalFullscreen(false);
                else if (Video.IsFullWindow)
                {
                    Video.IsFullWindow = false;
                    SyncSystemTransport();
                }
                else CloseCurrentFile();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ControlFailed("fullWindow", ex); }
    }

    private bool HandleAudioKey(bool repeat, bool modified)
    {
        if (modified || _asking || _closed || !OpenButton.IsEnabled || _progress is not { Started: true }
            || Video.XamlRoot is not { } root || !ReferenceEquals(FocusManager.GetFocusedElement(root), Video))
            return false;
        // WinUI can leave a passive tooltip visible after keyboard focus returns to the video.
        // Real menus, dialogs and unrecognized popups must still own keyboard input.
        foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
        {
            if (popup.Child is not ToolTip) return false;
        }
        try
        {
            if (_player?.Source is not MediaPlaybackItem item) return false;
            if (repeat) return true;
            var tracks = item.AudioTracks;
            int count = tracks.Count, current = tracks.SelectedIndex;
            // Always start from the live selection, including manual transport changes.
            for (int offset = 1; offset <= count; offset++)
            {
                int next = (current + offset) % count;
                if (next == current) break;
                var track = tracks[next];
                if (track.SupportInfo.DecoderStatus is not (MediaDecoderStatus.FullySupported or MediaDecoderStatus.Degraded))
                    continue;
                tracks.SelectedIndex = next;
                Status.Text = tracks.SelectedIndex == next
                    ? $"音轨：{next + 1}/{count} {track.Language}".TrimEnd()
                    : "音轨切换未生效，请在播放控件中重试。";
                return true;
            }
            Status.Text = "没有其他可用音轨。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ControlFailed("audioTrack", ex); }
        return true;
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Let the active XAML menu own Escape, arrows and Enter. The root
        // playback shortcuts must not close or seek the movie underneath it.
        if (_asking || _closed || e.Handled || _openChromeMenus != 0) return;
        bool repeat = e.KeyStatus.WasKeyDown;
        var key = e.Key;
        if ((key is VirtualKey.Escape or VirtualKey.Back) && (_player != null || !OpenButton.IsEnabled
#if DEBUG
            || _httpsFixtureWindow
#endif
            ))
        {
            e.Handled = true;
            HandleWindowKey(key, repeat);
            return;
        }

#if DEBUG
        if (_httpsResume is { Ready: false }) { e.Handled = true; return; }
#endif
        if (_player is not { } player || !OpenButton.IsEnabled) return;
        if (!repeat && key is (VirtualKey.Left or VirtualKey.Right or VirtualKey.Space or VirtualKey.Enter or
            VirtualKey.K or VirtualKey.J or VirtualKey.L or VirtualKey.F or VirtualKey.M))
            ShowPlayerChrome();
        bool arrow = key is VirtualKey.Left or VirtualKey.Right;
        if (Down(VirtualKey.Control))
        {
            if (arrow)
            {
                e.Handled = true; // Reserved for subtitle offset, never seek.
                if (!repeat) Status.Text = "本地预览暂不支持调整字幕时间。";
            }
            return; // Ctrl+O still belongs to the file picker.
        }
        if (Down(VirtualKey.Menu)) return;
        if (HandleLocalPlaybackRateKey(player, key, repeat))
        {
            e.Handled = true;
            return;
        }
        if (key == VirtualKey.A)
        {
            bool modified = Down(VirtualKey.Shift) || Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows);
            e.Handled = HandleAudioKey(repeat, modified);
            return;
        }
        if (key == VirtualKey.C)
        {
            bool modified = Down(VirtualKey.Shift) || Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows);
            e.Handled = HandleCaptionKey(repeat, modified);
            return;
        }
        if (key == VirtualKey.F)
        {
            if (Down(VirtualKey.Shift) || Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) return;
            e.Handled = true;
            HandleWindowKey(key, repeat);
            return;
        }
        if (key is VirtualKey.Up or VirtualKey.Down or VirtualKey.M)
        {
            if (key != VirtualKey.M && FocusManager.GetFocusedElement(Video.XamlRoot) is Slider) return;
            e.Handled = true;
            try { KeyboardVolume.Apply(player, key, repeat); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { ControlFailed("volume", ex); }
            return;
        }
        if (key is VirtualKey.Enter or VirtualKey.Space or VirtualKey.Left or VirtualKey.Right)
        {
            var focus = FocusManager.GetFocusedElement(Video.XamlRoot);
            if (focus is Slider || (!arrow && focus is ButtonBase)) return;
        }

        int digit = key switch
        {
            >= VirtualKey.Number0 and <= VirtualKey.Number9 => key - VirtualKey.Number0,
            >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 => key - VirtualKey.NumberPad0,
            _ => -1
        };
        if (key is not (VirtualKey.Enter or VirtualKey.Space or VirtualKey.K or VirtualKey.J or VirtualKey.L)
            && !arrow && digit < 0) return;
        e.Handled = true;
        try
        {
            var session = player.PlaybackSession;
            if (key is VirtualKey.Enter or VirtualKey.Space or VirtualKey.K)
            {
                if (repeat) return;
                if (session.PlaybackState == MediaPlaybackState.Playing) player.Pause();
                else player.Play();
                return;
            }
            if (repeat && digit >= 0) return;
            long duration = session.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond;
            if (_progress is not { Started: true } state || !session.CanSeek || duration <= 0)
            {
                CancelPreview();
                Status.Text = "当前片源暂不支持跳转。";
                return;
            }
            long now = _elapsed.ElapsedMilliseconds;
            long target = digit >= 0 ? _preview.Jump(duration, digit, now) :
                _preview.Step(_seeking ? state.PositionMs : session.Position.Ticks / TimeSpan.TicksPerMillisecond,
                    duration, key is VirtualKey.Left or VirtualKey.J ? -1 : 1,
                    arrow && Down(VirtualKey.Shift), repeat, now);
            SeekClock.Text = KeyboardSeek.Clock(target);
            SeekPreview.Visibility = Visibility.Visible;
            if (_seekTimer is not { IsRunning: true }) ArmSeek(KeyboardSeek.QuietMs);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ControlFailed("control", ex); }
    }

    private void ControlFailed(string stage, Exception ex)
    {
        CancelPreview();
        Log(stage, "failed", $"0x{ex.HResult:X8}");
        Status.Text = $"操作失败，请稍后重试或重新打开视频。 (0x{ex.HResult:X8})";
    }

    private void CloseFile(object sender, RoutedEventArgs args) => CloseCurrentFile();

    private void CloseCurrentFile()
    {
        ++_request;
#if DEBUG
        if (_httpsFixtureWindow) { Close(); return; }
        if (_searchSample && OpenButton.IsEnabled)
        {
            Close(); // Dedicated search player: OnClosed reports once and returns to the selected row.
            return;
        }
        ReportSampleClose();
#endif
        Stop();
        Status.Text = "已关闭。按 Ctrl + O 重新选择视频。";
        OpenButton.Focus(FocusState.Programmatic);
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        ++_request;
#if DEBUG
        if (!_httpsFixtureWindow) ReportSampleClose();
#endif
        Stop();
        Release("drainBookmarks", () => _writes.GetAwaiter().GetResult());
    }

    private void Stop(bool ended = false)
    {
        CancelPreview();
        _seekTimer = null;
#if DEBUG
        if (_detachHttpsResumeFrame is { } detach) Release("detachHttpsResumeFrame", detach);
        _detachHttpsResumeFrame = null;
        _httpsResume?.Observed.TrySetCanceled();
        _httpsResume = null;
        var media = _httpsFixtureSource;
        _httpsFixtureSource = null;
        if (media is not null) Release("revokeFixtureRange", media.Dispose);
#endif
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
        _subtitleDefaults = null;
        var source = _source;
        _player = null;
        _source = null;
        _localRateOwner = null;
        if (!_closed && _windowedPresenter is not null)
            Release("restoreWindowedPresenter", () => ChangeLocalFullscreen(false));
        ResetPlayerChrome();
        if (player is not null)
        {
            // A failed decoder or a closing window must not prevent subsequent releases.
            Release("pause", () => { if (player.PlaybackSession.CanPause) player.Pause(); });
            Release("clearSource", () => player.Source = null);
            if (!_closed) Release("leaveFullWindow", () => Video.IsFullWindow = false);
            Release("detach", () => Video.SetMediaPlayer(null));
            Release("disposePlayer", player.Dispose);
        }
        if (source is not null) Release("disposeSource", source.Dispose);
#if DEBUG
        var sample = _sampleStream;
        _searchSample = false;
        _sampleStream = null;
        _sampleStopTicket = null;
        _sampleStopAuthorized = false;
        if (sample is not null) Release("disposeSample", sample.Dispose);
#endif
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
