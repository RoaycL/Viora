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
    private Grid? _legacyHost;
    private LegacyDetailSurface? _legacyDetail;
    private Button? _legacyBack;
    private TextBlock? _legacyStatus;
    private bool UseLegacyDetail => !_launch.InShell && _launch.Smoke && _launch.ResumeCase is null &&
        Environment.GetEnvironmentVariable("VIORA_DEBUG_DETAIL_HTTPS") == "1";
    private TaskCompletionSource? _frame;
    private bool _closed;
    private int _metadataRequests;
    private int _discoveries, _logins;
    private Client.Probe? _probe;
    internal ScrollViewer Surface { get; }

    internal UIElement DetachedSurface()
    {
        if (!UseLegacyDetail) return Surface;
        if (_legacyHost is { } existing) return existing;
        var root = _legacyHost = new Grid();
        root.Children.Add(Surface);
        return root;
    }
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
                item.Click += (_, _) => OfferVersion(account, entry, item);
                _itemButtons.Add(item);
                _rows.Children.Add(item);
            }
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

    private void OfferVersion(Client.Account account, Client.CatalogEntry entry, Button selected)
    {
        if (_closed || _player is not null) return;
        Begin();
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
            if (UseLegacyDetail)
            {
                RateSmokeInput.RequireHostedProcess();
                PresentLegacyDetail(account, entry, selected, choice);
            }
            else _versions.Children.Add(choice);
            _status.Text = "选择标准版本才会打开播放器。";
            FocusLater(choice);
        }
        catch (Client.Failure error)
        {
            _status.Text = error.Code == Client.Reason.UnsupportedSource ? "此影片没有合成样片。" : "影片已过期，请重新打开片库。";
        }
    }

    private async Task PlayAsync(Client.Account account, Client.CatalogVersion version, Button selected, Button choice,
        bool? continueChoice = null)
    {
        if (_closed || _player is not null || !ReferenceEquals(_version, version) || !choice.IsEnabled) return;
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
        _status.Text = "正在验证确切版本…";
        try
        {
            _metadataRequests++;
            var receipt = await _client.OpenCatalogPlaybackAsync(account, version, token);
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
            if (!IsActive(token) || !ReferenceEquals(_version, version))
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
            var frame = _launch.Smoke && resume is null ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            var player = new PlayerWindow(static () => SeekPreference.Default * 1000L) { CatalogSmokeFrame = frame };
            var lease = _source = new HttpsFixtureSource(_client, account, media);
            _frame = frame;
            _player = player;
            player.Closed += (_, _) =>
            {
                lease.Dispose();
                if (!ReferenceEquals(_player, player)) return;
                _player = null;
                _source = null;
                if (_closed) return;
                ClearVersion(account);
                _status.Text = "已返回所选影片。";
                _host.Activate();
                FocusLater(selected);
            };
            player.Activate();
            try { player.PlayHttpsFixture(lease, resume); }
            catch
            {
                lease.Dispose();
                player.Close();
                throw;
            }
        }
        catch (OperationCanceledException) when (!IsActive(token)) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (IsActive(token))
            {
                string message = error is Client.Failure failure
                    ? $"无法打开测试版本（{failure.Code}）。" : "无法打开测试播放器。";
                if (continueChoice.HasValue)
                    RejectResume(account, selected, error is Client.Failure f ? f.Code.ToString() : "launch", message);
                else
                {
                    _status.Text = message;
                    if (_legacyStatus is { } feedback) feedback.Text = message;
                    choice.IsEnabled = true;
                }
            }
            _frame?.TrySetException(new InvalidOperationException("The fixture player did not open."));
        }
    }

    private void ClearVersion(Client.Account account)
    {
        if (_version is { } version) _client.DismissCatalogVersion(account, version);
        _version = null;
        _versionButton = null;
        _resumeItem = _continueChoice = _startChoice = null;
        _versions.Children.Clear();
        if (_legacyDetail is { } shown)
        {
            _legacyBack = null;
            _legacyStatus = null;
            _legacyDetail = null;
            _legacyHost?.Children.Remove(shown);
            Surface.Visibility = Visibility.Visible;
            Surface.UpdateLayout();
        }
    }

    private void PresentLegacyDetail(Client.Account account, Client.CatalogEntry entry, Button selected, Button choice)
    {
        var info = new StackPanel { Spacing = 9 };
        info.Children.Add(new TextBlock
        {
            Text = entry.Label, FontSize = 40, TextWrapping = TextWrapping.Wrap,
        });
        info.Children.Add(new TextBlock
        {
            Text = "合成 HTTPS 片库", FontSize = 15, TextWrapping = TextWrapping.Wrap,
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var back = _legacyBack = new Button { Content = "返回此影片所在片库" };
        var feedback = _legacyStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        actions.Children.Add(choice);
        actions.Children.Add(back);
        var below = new Border { Child = feedback, Padding = new Thickness(68, 0, 68, 0) };
        var detail = _legacyDetail = new LegacyDetailSurface(null,
            new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 27, 39, 59)),
            info, actions, below);
        back.Click += (_, _) => ReturnToCatalog();
        detail.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Escape) return;
            e.Handled = ReturnToCatalog();
        };
        var root = _legacyHost ?? throw new InvalidOperationException("Detached detail root is not mounted.");
        root.Children.Add(detail);
        Surface.Visibility = Visibility.Collapsed;

        bool ReturnToCatalog()
        {
            if (_closed || _player is not null || !ReferenceEquals(_legacyDetail, detail)) return false;
            Begin();
            ClearVersion(account);
            _status.Text = "已返回所选影片。";
            FocusLater(selected);
            return true;
        }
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
        if (_launch.InShell)
        {
            await Until("owned synthetic verification control", () => VerifyService.IsLoaded && VerifyService.IsEnabled);
            if (_discoveries != 0 || _logins != 0 || _login.IsEnabled || _probe is not null || _account is not null)
                throw new InvalidOperationException("Opening the Library card contacted the fixture.");
            Click(VerifyService);
            await Until("explicit fixture login action", () => _login.IsLoaded && _login.IsEnabled);
            if (_discoveries != 1 || _logins != 0 || _probe is null || _account is not null)
                throw new InvalidOperationException("Synthetic login occurred before explicit confirmation.");
            Click(_login);
        }
        await Until("fixture catalog window", () => Hwnd(_host) != IntPtr.Zero && _host.AppWindow.IsVisible &&
            _main.XamlRoot is { IsHostVisible: true } && _viewButtons.Count == 1 && _viewButtons[0].IsLoaded);
        if (_launch.InShell && (_discoveries != 1 || _logins != 1 || _probe is not null))
            throw new InvalidOperationException("Synthetic login did not consume one current discovery.");
        Click(_viewButtons[0]);
        await Until("complete fixture catalog", () => _itemButtons.Count == 3 && _itemButtons.All(button => button.IsLoaded));
        if (_itemButtons[0].Content as string != "夜航" || _itemButtons[2].Content as string != "夜航")
            throw new InvalidOperationException("Expected two distinct rows with the same title.");
        Click(_itemButtons[0]);
        await Until("same-title decoy rejection", () => _status.Text == "此影片没有合成样片。");
        if (_versionButton is not null || _player is not null || _metadataRequests != 0)
            throw new InvalidOperationException("A same-title decoy was allowed to open.");
        var selected = _itemButtons[2];
        Click(selected);
        await Until("explicit version offer", () => _versionButton is { IsLoaded: true });
        if (_player is not null || _metadataRequests != 0) throw new InvalidOperationException("Browsing started playback.");
        if (UseLegacyDetail)
        {
            if (_legacyDetail is not { IsLoaded: true } || _legacyBack is not { IsLoaded: true } back)
                throw new InvalidOperationException("The native detail route did not replace the detached HTTPS catalog surface.");
            Click(back);
            await Until("detail Back restores exact source card", () => _versionButton is null &&
                Surface.Visibility == Visibility.Visible && _main.XamlRoot is { } root &&
                ReferenceEquals(FocusManager.GetFocusedElement(root), selected));
            if (_metadataRequests != 0 || _player is not null)
                throw new InvalidOperationException("Leaving detail contacted playback.");
            Click(selected);
            await Until("reopen native detail", () => _versionButton is { IsLoaded: true } &&
                _legacyDetail is { IsLoaded: true });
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
        if (UseLegacyDetail)
            Console.WriteLine("VIORA_WINUI_LEGACY_DETAIL_CATALOG: selected exact title, returned focus, and decoded the verified sample.");
    }
}
#endif
