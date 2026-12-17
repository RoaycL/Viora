using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Phase = Viora.WinUI.NativeHttpsFixtureCoordinator.Phase;
using Reason = Viora.WinUI.NativeHttpsSession.Reason;

namespace Viora.WinUI;

// No entry point in App, Shell, settings, or the existing decoder fixture.
internal sealed class NativeHttpsFixtureWindow : Window
{
    private readonly NativeHttpsFixtureCoordinator _flow;
    private readonly Button _verify = new() { Content = "验证模拟服务" };
    private readonly Button _login = new() { Content = "确认使用合成账号登录", IsEnabled = false };
    private readonly TextBlock _address = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _rows = new() { Spacing = 3 };
    private bool _closed;
    private bool _aborted;

    internal NativeHttpsFixtureWindow(NativeHttpsFixtureCoordinator ownedFlow)
    {
        _flow = ownedFlow;
        Title = "Viora · 合成 HTTPS 片库验证";
        var panel = new StackPanel { Padding = new Thickness(20), Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = "仅限测试。不使用真实账号，不修改收藏或播放进度。", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(_address);
        panel.Children.Add(_verify);
        panel.Children.Add(_login);
        panel.Children.Add(_status);
        panel.Children.Add(_rows);
        var close = new Button { Content = "关闭验证" };
        panel.Children.Add(close);
        AutomationProperties.SetAutomationId(_verify, "NativeHttpsVerify");
        AutomationProperties.SetAutomationId(_login, "NativeHttpsFixtureLogin");
        AutomationProperties.SetAutomationId(_address, "NativeHttpsCanonicalAddress");
        AutomationProperties.SetAutomationId(_status, "NativeHttpsFixtureState");
        AutomationProperties.SetAutomationId(_rows, "NativeHttpsFixtureRows");
        AutomationProperties.SetAutomationId(close, "NativeHttpsFixtureClose");
        _verify.Click += async (_, _) => await RunAsync(_flow.VerifyAsync);
        _login.Click += async (_, _) => await RunAsync(_flow.LoginAndReadAsync);
        close.Click += (_, _) => Close();
        panel.PreviewKeyDown += (_, evt) =>
        {
            if (evt.Key != Windows.System.VirtualKey.Escape) return;
            evt.Handled = true;
            Close();
        };
        Closed += (_, _) => { _closed = true; _flow.Dispose(); };
        Content = new ScrollViewer { Content = panel };
        Render();
    }

    private async Task RunAsync(Func<Task> operation)
    {
        if (_closed || _aborted) return;
        try
        {
            Task pending = operation();
            Render();
            await pending;
            Render();
        }
        catch (Exception)
        {
            if (_closed) return;
            _aborted = true;
            _flow.Dispose();
            _verify.IsEnabled = _login.IsEnabled = false;
            _rows.Children.Clear();
            _status.Text = "验证已结束。";
        }
    }

    private void Render()
    {
        if (_closed || _flow.SnapshotForRender() is not { } state) return;
        _verify.IsEnabled = !_aborted && (state.Stage is Phase.Ready or Phase.Failed);
        _login.IsEnabled = !_aborted && state.Stage == Phase.Verified;
        _address.Text = state.Stage is Phase.Verified or Phase.Loading or Phase.Page or Phase.NoView
            ? $"{_flow.Provider} · {_flow.EffectiveBase}"
            : _flow.Provider.ToString();
        _status.Text = state.Stage switch
        {
            Phase.Ready => "先验证本机模拟服务。",
            Phase.Verifying => "正在检查 HTTPS 和服务身份…",
            Phase.Verified => "已验证。确认后才发送合成登录信息。",
            Phase.Loading => "正在读取首个片库的第一页…",
            Phase.NoView => "模拟账号没有受支持的片库。",
            Phase.Page => state.HasMore ? $"仅显示第一页：{state.Rows!.Count} / {state.Total}" : $"第一页：{state.Total} 项",
            Phase.Failed when state.Error == Reason.Untrusted => "无法验证 HTTPS 证书；未绕过系统校验。",
            Phase.Failed => "验证或读取失败。重新验证后才可再次确认。",
            _ => "验证已结束。",
        };
        _rows.Children.Clear();
        if (state.Stage != Phase.Page) return;
        _rows.Children.Add(new TextBlock { Text = state.ViewTitle!, FontSize = 18, TextWrapping = TextWrapping.Wrap });
        foreach (var row in state.Rows!)
            _rows.Children.Add(new TextBlock { Text = row.Title, TextWrapping = TextWrapping.Wrap });
    }
}
