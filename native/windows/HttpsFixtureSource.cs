#if DEBUG
using System;
using Windows.Media.Core;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;

namespace Viora.WinUI;

// A one-use handoff to the native player. Dispose revokes the root and every
// WinRT clone before detach/close; no bytes are published from a stale receipt.
internal sealed class HttpsFixtureSource : IDisposable
{
    private HttpsMediaCursorGroup? _group;
    private WinRangeStream? _stream;
    private bool _opened;

    internal HttpsFixtureSource(Client client, Client.Account account, Client.PlaybackReceipt receipt)
    {
        _group = new HttpsMediaCursorGroup(Client.FixtureMediaSize,
            (first, last, cancel) => client.ReadMediaRangeAsync(account, receipt, first, last, cancel),
            (cancel, publish) => client.PublishMediaBytes(account, receipt, cancel, publish));
    }

    // Both source creation and owner disposal are performed on the WinUI dispatcher.
    // Native threads can call the cursor views; their cancellation lives in the group.
    internal MediaSource Open()
    {
        ObjectDisposedException.ThrowIf(_group is null, this);
        if (_opened) throw new InvalidOperationException("The test media source was already consumed.");
        _opened = true;
        _stream = new WinRangeStream(_group.Open());
        return MediaSource.CreateFromStream(_stream, "video/mp4");
    }

    public void Dispose()
    {
        var group = _group;
        var stream = _stream;
        _group = null;
        _stream = null;
        try { group?.Dispose(); }
        finally { stream?.Dispose(); }
    }
}
#endif
