using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private async Task<string?> EditPrimaryLine(ProviderDraft draft, XamlRoot root, Func<bool> isCurrent)
    {
        DraftLine? existing;
        try { existing = await Task.Run(() => _providerDrafts.ReadLine(draft)); }
        catch (Exception error) when (DraftFailure(error))
        { return "无法读取该草稿的线路。未改动原文件；请重新进入资源库。"; }
        if (!isCurrent()) return null;

        var name = new TextBox { Header = "主线路名称", PlaceholderText = "主线路", Text = existing?.Name ?? "", MaxLength = 128 };
        var address = new TextBox { Header = "服务器地址", PlaceholderText = "192.168.1.10:8096", MaxLength = DraftAddress.MaxLength };
        var tls = new ToggleSwitch { Header = "使用 HTTPS", IsOn = existing?.Address.StartsWith("https://", StringComparison.Ordinal) == true };
        if (existing is not null) address.Text = existing.Address[(tls.IsOn ? 8 : 7)..];
        AutomationProperties.SetAutomationId(name, "DraftLineName");
        AutomationProperties.SetAutomationId(address, "DraftLineAddress");
        AutomationProperties.SetAutomationId(tls, "DraftLineHttps");
        address.TextChanged += (_, _) =>
        {
            string text = address.Text;
            bool https = text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            if (!https && !text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return;
            tls.IsOn = https;
            address.Text = text[(https ? 8 : 7)..];
            address.SelectionStart = address.Text.Length;
        };
        var hint = new TextBlock { Text = "保存不会连接服务器。可手动匿名检测已保存的线路，不会登录。HTTP 仅支持内网 IPv4、回环地址或 localhost。", FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(hint, AutomationLiveSetting.Polite);
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(name); body.Children.Add(address); body.Children.Add(tls); body.Children.Add(hint);
        var dialog = new ContentDialog
        {
            XamlRoot = root, FontFamily = BodyFont, Title = "配置主线路",
            Content = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "保存线路", SecondaryButtonText = existing is null ? "" : "清除线路",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close,
        };
        if (existing is not null) body.Children.Add(PrimaryLineProbeButton(draft, existing, name, address, tls, hint, dialog, isCurrent));
        bool writing = false;
        string? feedback = null;
        dialog.Opened += (_, _) => address.Focus(FocusState.Programmatic);
        dialog.Closing += (_, args) => { if (writing) args.Cancel = true; };
        async Task Save(ContentDialogButtonClickEventArgs args, bool clear)
        {
            if (writing) { args.Cancel = true; return; }
            var deferral = args.GetDeferral();
            writing = true;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.IsSecondaryButtonEnabled = false;
            try
            {
                var desired = clear ? null : new DraftLine(name.Text, (tls.IsOn ? "https://" : "http://") + address.Text.Trim());
                await Task.Run(() => _providerDrafts.SaveLine(draft, existing, desired));
                feedback = clear ? "主线路已清除。尚未连接服务器。" : "主线路已保存。尚未连接服务器。";
            }
            catch (InvalidServerAddress)
            {
                args.Cancel = true; hint.Text = "地址无效。HTTP 请输入内网 IPv4 或 localhost；域名可使用 HTTPS。请勿含账号、查询参数或片段。";
                address.Focus(FocusState.Programmatic);
            }
            catch (ArgumentException)
            {
                args.Cancel = true; hint.Text = "线路名称最多 128 个 UTF-8 字节，不能包含控制字符。";
                name.Focus(FocusState.Programmatic);
            }
            catch (Exception error) when (DraftFailure(error))
            {
                args.Cancel = true; hint.Text = "线路未保存。草稿可能已更改，或文件无法写入；请取消并重新打开。";
            }
            finally
            {
                writing = false;
                dialog.IsPrimaryButtonEnabled = true;
                dialog.IsSecondaryButtonEnabled = existing is not null;
                deferral.Complete();
            }
        }
        dialog.PrimaryButtonClick += async (_, e) => await Save(e, false);
        dialog.SecondaryButtonClick += async (_, e) => await Save(e, true);
        await dialog.ShowAsync();
        return feedback;
    }
}
