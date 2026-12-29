#if VIORA_ENGINE
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Viora.WinUI.EngineTrial;
using Windows.Media.Core;
using Windows.Media.Playback;
using PlaybackRequest = uniffi.viora_engine.PlaybackRequest;

namespace Viora.WinUI;

/// <summary>One silent, untracked preview. No player window, playback run or media commands.</summary>
internal sealed class HomeTrailerPlayer(Border layer) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly DispatcherQueue _queue = layer.DispatcherQueue;
    private MediaPlayerElement? _view;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private WinRangeStream? _stream;
    private HomeTrailerStream? _trailer;

    public async Task Play(Func<Task<PlaybackRequest?>> resolve)
    {
        var token = _stop.Token;
        var stage = "resolve";
        try
        {
            await Task.Delay(1700, token);
            token.ThrowIfCancellationRequested();
            if (await resolve().WaitAsync(TimeSpan.FromSeconds(6), token) is not { } request) return;
            token.ThrowIfCancellationRequested();
            stage = "open";
            var trailer = await HomeTrailerStream.Open(request, token);
            if (token.IsCancellationRequested) { trailer.Dispose(); return; }
            _trailer = trailer;
            _stream = new WinRangeStream(trailer.Cursor());
            _source = MediaSource.CreateFromStream(_stream, trailer.Mime);
            _player = new MediaPlayer();
            _player.CommandManager.IsEnabled = false;
            _player.AutoPlay = false;
            _player.IsMuted = true;
            _player.Volume = 0;
            _player.MediaEnded += Ended;
            _player.MediaFailed += Failed;
            _player.MediaOpened += Opened;
            _view = new MediaPlayerElement
            {
                AreTransportControlsEnabled = false, IsHitTestVisible = false, IsTabStop = false,
                Stretch = Stretch.UniformToFill, Opacity = 0,
            };
            _view.SetMediaPlayer(_player);
            layer.Child = _view;
            _player.Source = _source;
            _player.Play();
            await Task.Delay(TimeSpan.FromSeconds(15), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is not OutOfMemoryException) { Log(stage, e); }
        finally { Dispose(); }
    }

    private void Opened(MediaPlayer sender, object args) => _queue.TryEnqueue(() =>
    {
        if (!_stop.IsCancellationRequested && _view is not null) _view.Opacity = 1;
    });

    private void Ended(MediaPlayer sender, object args) => _queue.TryEnqueue(Dispose);

    private void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        var error = args.Error;
        _queue.TryEnqueue(() =>
        {
            if (_stop.IsCancellationRequested) return;
            AppLog.Write($"operation=homeTrailer stage=decode outcome=failed errorCode={error}");
            Dispose();
        });
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _stop.Dispose();
        if (_trailer is not null) Release(_trailer.Dispose);
        if (_view is not null) Release(() => { if (ReferenceEquals(layer.Child, _view)) layer.Child = null; });
        if (_player is { } player)
        {
            Release(() => player.MediaOpened -= Opened);
            Release(() => player.MediaFailed -= Failed);
            Release(() => player.MediaEnded -= Ended);
            Release(() => player.Source = null);
            if (_view is not null) Release(() => _view.SetMediaPlayer(null));
            Release(player.Dispose);
        }
        if (_source is not null) Release(_source.Dispose);
        if (_stream is not null) Release(_stream.Dispose);
    }

    private static void Release(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is not OutOfMemoryException) { Log("release", e); }
    }

    private static void Log(string stage, Exception e) =>
        AppLog.Write($"operation=homeTrailer stage={stage} outcome=failed errorCode={e.GetType().Name} hresult=0x{e.HResult:X8}");
}
#endif
