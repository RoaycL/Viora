#if DEBUG
using System;
using Windows.Media.Playback;

namespace Viora.WinUI;

public sealed partial class PlayerWindow
{
    private HttpsFixtureResume? _httpsResume;
    private Action? _detachHttpsResumeFrame;

    private void BeginHttpsResume(HttpsFixtureResume run, MediaPlayer player, Action<Action> dispatch)
    {
        var session = player.PlaybackSession;
        long actualDuration = session.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond;
        long target = run.Choose(actualDuration, session.CanSeek);
        if (target < 0)
        {
            Status.Text = "测试进度不能用于当前样片。请返回并选择从头播放。";
            run.Report(-1, null);
            return; // Remain paused; never fix an invalid observation by seeking to zero.
        }
        if (target == 0)
        {
            PlayHttpsResume(run, player, dispatch, 0);
            return;
        }
        run.Latch(target);
        Status.Text = "正在确认续播位置…";
        session.Position = TimeSpan.FromMilliseconds(target);
    }

    private void ObserveHttpsSeek(HttpsFixtureResume run, MediaPlayer player, MediaPlaybackSession session,
        Action<Action> dispatch)
    {
        long target = run.Pending;
        if (target <= 0) return;
        long actual;
        try { actual = session.Position.Ticks / TimeSpan.TicksPerMillisecond; }
        catch (Exception e) when (e is not OutOfMemoryException) { return; }
        dispatch(() =>
        {
            if (run.Accept(target, actual))
                PlayHttpsResume(run, player, dispatch, actual);
        });
    }

    private void PlayHttpsResume(HttpsFixtureResume run, MediaPlayer player, Action<Action> dispatch, long actual)
    {
        if (!run.Owns() || run.Ready) return;
        // Register after the native seek was witnessed (or after explicit zero).
        // Paused preroll never supplies this observation.
        void Frame(MediaPlayer sender, object _)
        {
            long at;
            try
            {
                var playback = sender.PlaybackSession;
                if (playback.PlaybackState != MediaPlaybackState.Playing) return;
                at = playback.Position.Ticks / TimeSpan.TicksPerMillisecond;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return; }
            if (at < 0 || at < actual - HttpsFixtureResume.TargetToleranceMs || at > actual + 1000) return;
            dispatch(() =>
            {
                if (!run.Owns()) return;
                run.Report(actual, at);
                _detachHttpsResumeFrame?.Invoke();
                _detachHttpsResumeFrame = null;
            });
        }
        player.VideoFrameAvailable += Frame;
        _detachHttpsResumeFrame = () => player.VideoFrameAvailable -= Frame;
        run.ReadyToPlay();
        Video.AreTransportControlsEnabled = true;
        Status.Text = actual > 0 ? "测试续播位置已确认。" : "从头播放测试样片。";
        player.Play();
    }
}
#endif
