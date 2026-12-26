#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Client = Viora.WinUI.ProviderDiscovery.HttpsProvider;

namespace Viora.WinUI;

// One synthetic catalog, mounted in the normal Debug Library or the existing detached smoke host.
internal sealed partial class HttpsFixtureCatalog : IDisposable
{
    private const string FixtureSignInExpired = "合成会话已失效。请重新验证模拟服务并登录。";
    private readonly Window _host;
    private readonly HttpsFixtureLaunch _launch;
    private readonly X509Certificate2 _root;
    private readonly Client _client;
    private readonly StackPanel _main = new() { Padding = new Thickness(16), Spacing = 10 };
    private readonly StackPanel _rows = new() { Spacing = 8 };
    private readonly StackPanel _versions = new() { Spacing = 8 };
    private readonly TextBlock _status = new() { Text = "正在加载合成片库…" };
    private readonly List<Button> _viewButtons = [], _itemButtons = [];
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _pending;
    private Client.Account? _account;
    private IReadOnlyList<Client.CatalogView>? _views;
    private Client.CatalogVersion? _version;
    private PlayerWindow? _player;
    private HttpsFixtureSource? _source;
    private Button? _versionButton;
    private Image? _previewArtwork;
    private string _previewArtworkStage = "NotRequested";
    private TaskCompletionSource? _frame;
    private bool _closed;
    private int _metadataRequests;
    private int _discoveries, _logins;
    private Client.Probe? _probe;
    internal ScrollViewer Surface { get; }
    internal Button VerifyService { get; } = new() { Content = "验证模拟服务" };
    private readonly Button _login = new() { Content = "确认使用合成账号登录", IsEnabled = false };
    internal Button ExitLibrary { get; } = new() { Content = "返回本地片库" };

    internal HttpsFixtureCatalog(Window host, HttpsFixtureLaunch launch, X509Certificate2 root, Action? exitLibrary = null)
    {
        if (launch.InShell != (exitLibrary is not null)) throw new InvalidOperationException("Wrong synthetic catalog host.");
        _host = host;
        _launch = launch;
        _root = root;
        _client = new Client(launch.Base, launch.Provider, launch.Port, root);
        _main.Children.Add(new TextBlock { Text = "测试片库 · 只读", FontSize = 24 });
        if (exitLibrary is not null)
        {
            _status.Text = "仅使用合成账号和本机测试服务。";
            _main.Children.Add(ExitLibrary);
            _main.Children.Add(VerifyService);
            _main.Children.Add(_login);
            ExitLibrary.Click += (_, _) => exitLibrary();
            VerifyService.Click += async (_, _) => await VerifySyntheticAsync();
            _login.Click += async (_, _) => await ConfirmSyntheticAsync();
        }
        _main.Children.Add(_status);
        _main.Children.Add(_rows);
        _main.Children.Add(_versions);
        _main.PreviewKeyDown += (_, e) =>
        {
            if (_launch.ResumeCase is not null && _resumeItem is not null && _player is null &&
                e.Key is Windows.System.VirtualKey.Escape or Windows.System.VirtualKey.Back)
            {
                e.Handled = true;
                ReturnToResumeItem();
            }
        };
        Surface = new ScrollViewer { Content = _main };
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _probe = null;
        _playingDetail = null;
        _lifetime.Cancel();
        _source?.Dispose();
        try { _player?.Close(); }
        finally
        {
            _pending?.Dispose();
            _lifetime.Dispose();
            _client.Dispose();
            _root.Dispose();
        }
    }

    // The existing detached smoke/resume host owns its test actions; Shell never auto-logs in.
    internal async Task LoadDetachedAsync()
    {
        if (_closed || _launch.InShell) return;
        var probe = await _client.DiscoverAsync(_lifetime.Token);
        if (_closed) return;
        var account = _account = await _client.LoginAsync(probe, _lifetime.Token);
        if (_closed) return;
        _views = await _client.ListCatalogViewsAsync(account, _lifetime.Token);
        if (!_closed) ShowViews();
    }

    private async Task VerifySyntheticAsync()
    {
        if (_closed || !_launch.InShell || !VerifyService.IsEnabled || _account is not null) return;
        VerifyService.IsEnabled = false;
        _login.IsEnabled = false;
        _probe = null;
        var token = Begin();
        _status.Text = "正在验证本机模拟服务…";
        try
        {
            ++_discoveries;
            var probe = await _client.DiscoverAsync(token);
            if (!IsActive(token)) return;
            if (probe.ServerId != "fixture-server-tv") throw new Client.Failure(Client.Reason.InvalidResponse);
            _probe = probe;
            _status.Text = "模拟服务已验证，确认后才发送合成登录信息。";
            _login.IsEnabled = true;
            FocusLater(_login);
        }
        catch (OperationCanceledException) when (!IsActive(token)) { }
        catch (Client.Failure failure)
        {
            if (IsActive(token))
            {
                _status.Text = $"模拟服务验证失败（{failure.Code}）。";
                VerifyService.IsEnabled = true;
            }
        }
    }

    private async Task ConfirmSyntheticAsync()
    {
        if (_closed || !_launch.InShell || !_login.IsEnabled || _probe is not { } probe) return;
        _probe = null;
        _login.IsEnabled = false;
        var token = Begin();
        _status.Text = "正在读取只读模拟片库…";
        try
        {
            ++_logins;
            var account = await _client.LoginAsync(probe, token);
            if (!IsActive(token)) return;
            if (account.ServerId != "fixture-server-tv" || account.UserId != "fixture-user-tv")
                throw new Client.Failure(Client.Reason.InvalidResponse);
            var views = await _client.ListCatalogViewsAsync(account, token);
            if (!IsActive(token)) return;
            _account = account;
            _views = views;
            _main.Children.Remove(VerifyService);
            _main.Children.Remove(_login);
            ShowViews();
        }
        catch (OperationCanceledException) when (!IsActive(token)) { }
        catch (Client.Failure failure)
        {
            if (IsActive(token))
            {
                _status.Text = $"模拟登录或片库读取失败（{failure.Code}）。请重新验证。";
                VerifyService.IsEnabled = true;
                FocusLater(VerifyService);
            }
        }
    }

    private void ShowViews()
    {
        if (_views is null || _closed) return;
        _showFixtureHome = null;
        _rows.Children.Clear();
        _versions.Children.Clear();
        _viewButtons.Clear();
        _itemButtons.Clear();
        foreach (var view in _views)
        {
            var button = new Button { Content = view.Label };
            AutomationProperties.SetAutomationId(button, $"HttpsView-{_viewButtons.Count}");
            button.Click += async (_, _) => await OpenViewAsync(view);
            _viewButtons.Add(button);
            _rows.Children.Add(button);
        }
        _status.Text = _viewButtons.Count == 0 ? "没有片库。" : "选择合成片库。";
        FocusLater(_viewButtons.FirstOrDefault());
    }

    private CancellationToken Begin()
    {
        _pending?.Cancel();
        _pending?.Dispose();
        _pending = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        return _pending.Token;
    }

    private bool IsActive(CancellationToken token) => !_closed && !token.IsCancellationRequested && _pending?.Token == token;

    private async Task OpenViewAsync(Client.CatalogView view)
    {
        if (_closed || _player is not null || _account is not { } account) return;
        var token = Begin();
        _showFixtureHome = null;
        _rows.Children.Clear();
        _itemButtons.Clear();
        ClearVersion(account);
        _status.Text = "正在读取完整片库…";
        try
        {
            var entries = await _client.ListCatalogItemsAsync(account, view, token);
            if (!IsActive(token)) return;
            foreach (var entry in entries)
            {
                var item = new Button { Content = entry.Label };
                AutomationProperties.SetAutomationId(item, $"HttpsItem-{_itemButtons.Count}");
                item.Click += async (_, _) => await OfferVersionAsync(account, entry, item);
                _itemButtons.Add(item);
                _rows.Children.Add(item);
            }
            OfferFixtureHome(account, entries);
            _status.Text = entries.Count == 0 ? "片库为空。" : "选择影片，再选择要播放的版本。";
            FocusLater(_itemButtons.FirstOrDefault());
        }
        catch (OperationCanceledException) when (!IsActive(token)) { }
        catch (Client.Failure failure)
        {
            if (IsActive(token)) _status.Text = $"片库读取失败（{failure.Code}）。";
        }
        if (IsActive(token))
        {
            var back = new Button { Content = "返回片库" };
            back.Click += (_, _) => { if (_player is null) { Begin(); ClearVersion(account); ShowViews(); } };
            _rows.Children.Add(back);
        }
    }

    private async Task OfferVersionAsync(Client.Account account, Client.CatalogEntry entry, Button selected)
    {
        if (_closed || _player is not null) return;
        var token = Begin();
        ClearVersion(account);
        try
        {
            var version = _version = _client.OfferCatalogVersion(account, entry);
            var choice = _versionButton = new Button { Content = version.Label };
            AutomationProperties.SetAutomationId(choice, "HttpsVersion");
            if (_launch.ResumeCase is null)
                choice.Click += async (_, _) => await PlayAsync(account, version, selected, choice);
            else
                choice.Click += (_, _) => ShowResumeChoices(account, version, selected);
            _versions.Children.Add(choice);
            _status.Text = "选择标准版本才会打开播放器。";
            FocusLater(choice);
            if (_launch.InShell && entry.HasBackdrop)
                await ShowFixtureBackdropAsync(account, entry, version, token);
        }
        catch (Client.Failure error)
        {
            if (!IsActive(token)) return;
            if (error.Code is Client.Reason.Unauthorized or Client.Reason.Stale &&
                TryRestoreSyntheticSignIn(account, token)) return;
            _status.Text = error.Code == Client.Reason.UnsupportedSource ? "此影片没有合成样片。" : "影片已过期，请重新打开片库。";
        }
    }

    private async Task ShowFixtureBackdropAsync(Client.Account account, Client.CatalogEntry entry,
        Client.CatalogVersion version, CancellationToken token)
    {
        bool Current() => IsActive(token) && ReferenceEquals(_version, version) &&
            _client.OwnsCatalogEntry(account, entry);

        try
        {
            const Client.HomeArtworkRole role = Client.HomeArtworkRole.Backdrop;
            _previewArtworkStage = "Requesting";
            var bytes = await _client.ReadHomeArtworkAsync(account, entry, role, token);
            if (!Current()) return;
            _previewArtworkStage = bytes is null ? "NoImage" : "Decoding";
            if (bytes is null) return;
            var source = await HomeArtworkDecoder.DecodeAsync(bytes, role, token);
            if (!Current()) return;
            _previewArtworkStage = source is null ? "DecodeRejected" : "Decoded";
            if (source is null) return;

            var image = _previewArtwork = new Image
            {
                Width = 256, Height = 144, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
            };
            image.Source = source;
            _versions.Children.Add(image);
            _previewArtworkStage = "Mounted";
        }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Client.Failure failure)
        {
            if (!IsActive(token) || !ReferenceEquals(_version, version)) return;
            if (failure.Code == Client.Reason.Unauthorized && TryRestoreSyntheticSignIn(account, token)) return;
            // Optional image failures don't replace the currently selected
            // version's status. A retired account, unlike an absent image, must.
            _previewArtworkStage = failure.Code.ToString();
        }
    }

    private bool TryRestoreSyntheticSignIn(Client.Account account, CancellationToken token)
    {
        // The provider owns auth state. A late, cancelled, or per-image failure
        // must not make a currently authorized user sign in again.
        if (!_launch.InShell || _player is not null || !IsActive(token) ||
            !ReferenceEquals(_account, account) || _client.HasActiveAccount(account))
            return false;

        var recovery = Begin();
        _account = null;
        _views = null;
        _probe = null;
        _showFixtureHome = null;
        ClearVersion(account);
        _rows.Children.Clear();
        _itemButtons.Clear();
        _viewButtons.Clear();
        VerifyService.IsEnabled = true;
        _login.IsEnabled = false;
        if (!_main.Children.Contains(VerifyService))
            _main.Children.Insert(_main.Children.IndexOf(_status), VerifyService);
        if (!_main.Children.Contains(_login))
            _main.Children.Insert(_main.Children.IndexOf(_status), _login);
        _status.Text = FixtureSignInExpired;

        if (VerifyService.IsLoaded) FocusLater(VerifyService);
        else
        {
            void WhenLoaded(object sender, RoutedEventArgs args)
            {
                VerifyService.Loaded -= WhenLoaded;
                if (IsActive(recovery)) FocusLater(VerifyService);
            }
            VerifyService.Loaded += WhenLoaded;
        }
        return true;
    }

    private async Task PlayAsync(Client.Account account, Client.CatalogVersion version, Button selected, Button choice,
        bool? continueChoice = null, FixtureDetailPlay? detail = null)
    {
        if (_closed || _player is not null || !ReferenceEquals(_version, version) || !choice.IsEnabled ||
            (detail is not null && (!ReferenceEquals(_playingDetail, detail) || !detail.Attached()))) return;
        if (continueChoice.HasValue)
        {
            if (!ReferenceEquals(choice, continueChoice.Value ? _continueChoice : _startChoice)) return;
            _resumeRun = null;
            _resumeRejection = null;
            _continueChoice!.IsEnabled = false;
            _startChoice!.IsEnabled = false;
        }
        choice.IsEnabled = false;
        var token = Begin();
        TaskCompletionSource? attemptFrame = null;
        bool CurrentPlayback() => IsActive(token) && ReferenceEquals(_version, version) &&
            (detail is null || (ReferenceEquals(_playingDetail, detail) && detail.Attached() &&
                _client.OwnsCatalogEntry(account, version.Item)));
        void ReportLaunchFailure()
        {
            if (attemptFrame is not null && ReferenceEquals(_frame, attemptFrame) && CurrentPlayback())
                attemptFrame.TrySetException(new InvalidOperationException(detail is null
                    ? "The fixture player did not open." : "The fixture Detail player did not open."));
        }
        if (detail is null) _status.Text = "正在验证确切版本…";
        else detail.ShowStatus("正在验证测试版本…");
        try
        {
            _metadataRequests++;
            var receipt = await _client.OpenCatalogPlaybackAsync(account, version, token);
            if (detail is not null && !CurrentPlayback()) return;
            Client.ProgressObservation? observed = null;
            if (continueChoice == true)
            {
                if (!IsActive(token) || !ReferenceEquals(_version, version)) return;
                _progressRequests++;
                observed = await _client.ObserveProgressAsync(account, receipt, token);
                if (!IsActive(token) || !ReferenceEquals(_version, version)) return;
                if (observed.State == Client.ProgressState.Unavailable)
                {
                    RejectResume(account, selected, "unavailable", "续播进度不可用。请选择从头播放。");
                    return;
                }
            }
            var media = await _client.OpenMediaLeaseAsync(account, receipt, token);
            if (!CurrentPlayback())
            {
                _client.RetireMediaLease(account, media);
                return;
            }
            HttpsFixtureResume? resume = null;
            if (continueChoice.HasValue)
            {
                bool Owns() => _client.OwnsPlayback(account, receipt) &&
                    (observed is null || _client.OwnsProgress(account, receipt, observed));
                if (media.Size != HttpsFixtureResume.SampleBytes || !Owns())
                {
                    _client.RetireMediaLease(account, media);
                    RejectResume(account, selected, "timeline", "不能确认这是同一个测试样片。");
                    return;
                }
                resume = _resumeRun = new HttpsFixtureResume(observed?.Ticks, !continueChoice.Value, Owns);
            }
            PlayerWindow? candidate = null;
            HttpsFixtureSource? candidateLease = null;
            try
            {
                attemptFrame = _launch.Smoke && resume is null
                    ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                var player = candidate = new PlayerWindow(static () => SeekPreference.Default * 1000L)
                    { CatalogSmokeFrame = attemptFrame };
                var lease = candidateLease = new HttpsFixtureSource(_client, account, media);
                _source = lease;
                _frame = attemptFrame;
                _player = player;
                player.Closed += (_, _) =>
                {
                    if (!ReferenceEquals(_player, player)) return; // a failed launch owns its own cleanup
                    _player = null;
                    _source = null;
                    lease.Dispose();
                    if (_closed) return;
                    if (detail is not null)
                    {
                        ReturnFromHomeDetailPlay(account, version, detail, token);
                        return;
                    }
                    ClearVersion(account);
                    _status.Text = "已返回所选影片。";
                    _host.Activate();
                    FocusLater(selected);
                };
                detail?.ShowStatus(null);
                if (detail is not null && _launch.HomePlayLifecycleSmoke && _metadataRequests == 2)
                    throw new InvalidOperationException("Owned fixture injected an activation failure.");
                player.Activate();
                player.PlayHttpsFixture(lease, resume);
            }
            catch
            {
                // Do not interpret abandoning a failed launch as a successful
                // player return. Unpublish before Close so it cannot move focus.
                if (ReferenceEquals(_player, candidate)) _player = null;
                if (ReferenceEquals(_source, candidateLease)) _source = null;
                try
                {
                    if (candidateLease is { } owned) owned.Dispose();
                    else _client.RetireMediaLease(account, media);
                }
                finally { candidate?.Close(); }
                throw;
            }
        }
        catch (OperationCanceledException) when (!IsActive(token)) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ReportLaunchFailure();
            if (detail is not null)
            {
                if (IsActive(token) && detail.Attached())
                {
                    if (!_client.OwnsCatalogEntry(account, version.Item)) detail.Expire();
                    else
                    {
                        detail.ShowStatus(error is Client.Failure failure
                            ? $"无法打开测试版本（{failure.Code}）。" : "无法打开测试播放器。");
                        choice.IsEnabled = true;
                    }
                }
                return;
            }
            if (error is Client.Failure { Code: Client.Reason.Unauthorized or Client.Reason.Stale } &&
                TryRestoreSyntheticSignIn(account, token)) return;
            if (IsActive(token))
            {
                string message = error is Client.Failure failure
                    ? $"无法打开测试版本（{failure.Code}）。" : "无法打开测试播放器。";
                if (continueChoice.HasValue)
                    RejectResume(account, selected, error is Client.Failure f ? f.Code.ToString() : "launch", message);
                else
                {
                    _status.Text = message;
                    choice.IsEnabled = true;
                }
            }
        }
    }

    private void ClearVersion(Client.Account account)
    {
        if (_version is { } version) _client.DismissCatalogVersion(account, version);
        _version = null;
        _versionButton = null;
        _previewArtwork = null;
        _previewArtworkStage = "NotRequested";
        _resumeItem = _continueChoice = _startChoice = null;
        _versions.Children.Clear();
    }

    private void FocusLater(Button? control)
    {
        if (control is null) return;
        var token = _pending?.Token;
        _host.DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed && _player is null && control.IsLoaded && _pending?.Token == token)
                control.Focus(FocusState.Programmatic);
        });
    }

    private async Task VerifyFixtureBackdropPixelsAsync()
    {
        // SoftwareBitmapSource does not reliably signal ImageOpened. Sample
        // the actual XAML output, not its assigned source or fetched bytes.
        var wait = System.Diagnostics.Stopwatch.StartNew();
        var capture = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        string observation = "not laid out";
        while (!_closed && wait.Elapsed < TimeSpan.FromSeconds(6))
        {
            if (_previewArtwork is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } image)
            {
                await capture.RenderAsync(image, 32, 18);
                int width = capture.PixelWidth, height = capture.PixelHeight;
                if (width >= 4 && height >= 4)
                {
                    var pixels = await capture.GetPixelsAsync();
                    if (!ReferenceEquals(image, _previewArtwork)) break;
                    using var reader = Windows.Storage.Streams.DataReader.FromBuffer(pixels);
                    var bgra = new byte[checked((int)pixels.Length)];
                    reader.ReadBytes(bgra);
                    if (bgra.Length == checked(width * height * 4))
                    {
                        int left = ((height / 2) * width + width / 4) * 4;
                        int right = ((height / 2) * width + width * 3 / 4) * 4;
                        bool blue = bgra[left] > 145 && bgra[left + 1] < 130 && bgra[left + 2] < 65 && bgra[left + 3] > 245;
                        bool teal = bgra[right] < 150 && bgra[right + 1] > 145 && bgra[right + 2] < 65 && bgra[right + 3] > 245;
                        if (blue && teal) return;
                        observation = $"pixels {width}×{height}: blue={blue}, teal={teal}";
                    }
                }
            }
            await Task.Delay(60);
        }
        throw new TimeoutException($"Decoded HTTPS backdrop on selected shell item: {_previewArtworkStage}; {observation}.");
    }

    internal async Task VerifyAsync()
    {
        static void Click(Button element) =>
            ((IInvokeProvider)new ButtonAutomationPeer(element).GetPattern(PatternInterface.Invoke)).Invoke();
        var end = System.Diagnostics.Stopwatch.StartNew();
        async Task Until(string stage, Func<bool> ready)
        {
            while (!ready())
            {
                if (end.Elapsed > TimeSpan.FromSeconds(25)) throw new TimeoutException(stage);
                await Task.Delay(40);
            }
        }
        static IntPtr Hwnd(Window window) => WinRT.Interop.WindowNative.GetWindowHandle(window);
        async Task SignInShellAsync(int previousLogins)
        {
            await Until("owned synthetic verification control", () => VerifyService.IsLoaded && VerifyService.IsEnabled);
            if (_discoveries != previousLogins || _logins != previousLogins ||
                _login.IsEnabled || _probe is not null || _account is not null)
                throw new InvalidOperationException("An unconfirmed synthetic login contacted the fixture.");
            Click(VerifyService);
            await Until("explicit fixture login action", () => _login.IsLoaded && _login.IsEnabled);
            if (_discoveries != previousLogins + 1 || _logins != previousLogins || _probe is null || _account is not null)
                throw new InvalidOperationException("Synthetic login occurred before explicit confirmation.");
            Click(_login);
        }

        async Task OpenFixtureRowsAsync(int expectedLogins)
        {
            await Until("fixture catalog window", () => Hwnd(_host) != IntPtr.Zero && _host.AppWindow.IsVisible &&
                _main.XamlRoot is { IsHostVisible: true } && _viewButtons.Count == 1 && _viewButtons[0].IsLoaded);
            if (_launch.InShell && (_discoveries != expectedLogins || _logins != expectedLogins || _probe is not null))
                throw new InvalidOperationException("Synthetic login did not consume one current discovery.");
            Click(_viewButtons[0]);
            await Until("complete fixture catalog", () => _itemButtons.Count == 3 && _itemButtons.All(button => button.IsLoaded));
        }

        async Task<(Button Film, Client.Account Owner)> SelectFixtureFilmAsync()
        {
            if (_itemButtons[0].Content as string != "夜航" || _itemButtons[2].Content as string != "夜航")
                throw new InvalidOperationException("Expected two distinct rows with the same title.");
            Click(_itemButtons[0]);
            await Until("same-title decoy rejection", () => _status.Text == "此影片没有合成样片。");
            if (_versionButton is not null || _player is not null || _metadataRequests != 0)
                throw new InvalidOperationException("A same-title decoy was allowed to open.");
            var film = _itemButtons[2];
            var owner = _account ?? throw new InvalidOperationException("Expected an owned catalog selection.");
            Click(film);
            await Until("explicit version offer or relogin", () =>
                _versionButton is { IsLoaded: true } || _status.Text == FixtureSignInExpired);
            if (_player is not null || _metadataRequests != 0)
                throw new InvalidOperationException("Browsing started playback.");
            return (film, owner);
        }

        if (_launch.InShell) await SignInShellAsync(0);
        await OpenFixtureRowsAsync(1);
        if (_launch.HomeSmoke)
        {
            await VerifyFixtureHomeAsync();
            return;
        }

        var (selected, firstOwner) = await SelectFixtureFilmAsync();
        if (_launch.InShell)
        {
            await Until("shell artwork or explicit relogin", () =>
                _previewArtwork is { IsLoaded: true } || _status.Text == FixtureSignInExpired);
            if (_status.Text == FixtureSignInExpired)
            {
                // The exact 401 fixture leaves no playable button or stale
                // catalog state. Recovery starts only by explicit interaction.
                if (_account is not null || _views is not null || _versionButton is not null ||
                    _version is not null || _showFixtureHome is not null ||
                    _rows.Children.Count != 0 || _versions.Children.Count != 0 ||
                    _previewArtwork is not null || _metadataRequests != 0 || _player is not null)
                    throw new InvalidOperationException("Artwork denial left a stale playable selection.");
                await Until("keyboard focus on synthetic re-verification", () =>
                    VerifyService.IsLoaded && VerifyService.IsEnabled &&
                    ReferenceEquals(FocusManager.GetFocusedElement(_main.XamlRoot), VerifyService));
                await SignInShellAsync(1);
                await OpenFixtureRowsAsync(2);
                var (freshFilm, fresh) = await SelectFixtureFilmAsync();
                selected = freshFilm;
                if (ReferenceEquals(firstOwner, fresh) || !_client.HasActiveAccount(fresh) || _pending is null)
                    throw new InvalidOperationException("Explicit relogin did not produce a fresh owned account.");

                // Exercise the view transition guard for retired action tokens
                // independently from the transport's held stale-401 wire case.
                using var retired = new CancellationTokenSource();
                retired.Cancel();
                if (TryRestoreSyntheticSignIn(fresh, retired.Token) ||
                    TryRestoreSyntheticSignIn(firstOwner, _pending.Token) ||
                    TryRestoreSyntheticSignIn(fresh, _pending.Token) ||
                    _status.Text == FixtureSignInExpired)
                    throw new InvalidOperationException("A stale or non-invalidating artwork failure signed out the fresh account.");
                Console.WriteLine("viora_https_winui_artwork_relogin=passed");
            }
            await VerifyFixtureBackdropPixelsAsync();
            Console.WriteLine("viora_https_winui_artwork_loaded=passed");
        }
        Click(_versionButton!);
        if (_launch.ResumeCase is { } scenario)
        {
            await VerifyResumeChoiceAsync(scenario, selected);
            return;
        }
        await Until("distinct fixture player window", () => _player is { } player && Hwnd(player) != IntPtr.Zero &&
            Hwnd(player) != Hwnd(_host) && player.AppWindow.IsVisible && _frame is not null);
        var playing = _player!;
        await _frame!.Task.WaitAsync(TimeSpan.FromSeconds(15));
        playing.CatalogSmokeCloseFile();
        await Until("exact item focus after Back", () => _player is null &&
            ReferenceEquals(FocusManager.GetFocusedElement(_main.XamlRoot), selected));
        if (playing.CatalogStopReport is not null || _metadataRequests != 1)
            throw new InvalidOperationException("Unexpected fixture playback write or source request.");
    }
}
#endif
