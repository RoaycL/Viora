#if DEBUG
using System;
using System.Threading.Tasks;
using Windows.Media.Playback;

namespace Viora.WinUI;

public sealed partial class PlayerWindow
{
    private ProviderDiscovery.FixturePlayback? _sampleStopTicket;
    private bool _sampleStopAuthorized;
    internal Task<ProviderPreview.StopObservation?>? CatalogStopReport { get; private set; }

    private void ReportSampleClose()
    {
        if (!_sampleStopAuthorized || _seeking || _sampleStopTicket is not { } ticket ||
            _progress is not { Started: true } progress || _player is not { } player) return;
        _sampleStopTicket = null; // Consume the ticket before accessing media or starting the asynchronous request.
        try
        {
            var session = player.PlaybackSession;
            long positionTicks = session.Position.Ticks;
            long duration = session.NaturalDuration.Ticks / TimeSpan.TicksPerMillisecond;
            // Do not interpret an invalid position or a teardown zero as a deliberate rewind.
            if (ProviderPreview.StopPosition(positionTicks, duration, progress.PositionMs, session.CanSeek) is long position)
                CatalogStopReport = SendSampleStopAsync(ticket, position);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log("providerStopPosition", "unavailable", error.GetType().Name);
        }
    }

    private async Task<ProviderPreview.StopObservation?> SendSampleStopAsync(
        ProviderDiscovery.FixturePlayback ticket, long position)
    {
        try
        {
            var outcome = await ProviderPreview.ReportStopAsync(ticket, position).ConfigureAwait(false);
            Log("providerStop", outcome.Response.ToString(), outcome.MatchingReadback ? "matchingReadback" : "none");
            return outcome;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log("providerStop", "unavailable", error.GetType().Name);
            return null;
        }
    }

    internal bool CatalogSmokeIsPlaying => _progress is { Started: true };
    internal bool CatalogSmokeHasSource => _player is not null;
    internal void CatalogSmokeCloseFile() => CloseFile(this, new Microsoft.UI.Xaml.RoutedEventArgs());

    internal async Task<long> CatalogSmokeSeekForCloseAsync(long targetMs)
    {
        var player = _player ?? throw new InvalidOperationException("Sample player was not active.");
        var session = player.PlaybackSession;
        player.Pause();
        var completion = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Sought(MediaPlaybackSession sender, object _)
        {
            long actual = sender.Position.Ticks / TimeSpan.TicksPerMillisecond;
            if (Math.Abs(actual - targetMs) <= 15) completion.TrySetResult(actual);
        }
        session.SeekCompleted += Sought;
        try
        {
            session.Position = TimeSpan.FromMilliseconds(targetMs);
            long actual = await completion.Task.WaitAsync(TimeSpan.FromSeconds(3));
            _progress!.Seek(actual);
            return actual;
        }
        finally { session.SeekCompleted -= Sought; }
    }
}
#endif
