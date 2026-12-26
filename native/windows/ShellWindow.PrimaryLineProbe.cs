using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private Button PrimaryLineProbeButton(ProviderDraft draft, DraftLine saved, TextBox name, TextBox address,
        ToggleSwitch tls, TextBlock hint, ContentDialog dialog, Func<bool> isCurrent)
    {
        var button = new Button { Content = "检测已保存线路", FontFamily = BodyFont };
        AutomationProperties.SetAutomationId(button, "DraftLineProbe");
        string normalHint = hint.Text, lastHint = "";
        bool closed = false, stale = false;
        CancellationTokenSource? active = null;
        bool Matches()
        {
            bool https = saved.Address.StartsWith("https://", StringComparison.Ordinal);
            return !closed && !stale && isCurrent() && name.Text == saved.Name && tls.IsOn == https &&
                address.Text == saved.Address[(https ? 8 : 7)..];
        }
        void Update() => button.IsEnabled = active is null && Matches();
        void Invalidate()
        {
            var old = active; active = null;
            old?.Cancel();
            if (lastHint.Length != 0 && hint.Text == lastHint) hint.Text = normalHint;
            lastHint = "";
            Update();
        }
        void Show(string msg) { hint.Text = lastHint = msg; }
        void RetireSavedSnapshot(string msg)
        {
            // A different persisted line was actually observed. Matching text
            // again does not make this editor authoritative after an A→B→A edit.
            stale = true;
            lastHint = "";
            hint.Text = msg;
        }
        name.TextChanged += (_, _) => Invalidate(); address.TextChanged += (_, _) => Invalidate();
        tls.Toggled += (_, _) => Invalidate();
        dialog.PrimaryButtonClick += (_, _) => Invalidate();
        dialog.SecondaryButtonClick += (_, _) => Invalidate();
        dialog.Closing += (_, _) => Invalidate();
        dialog.Closed += (_, _) => { closed = true; Invalidate(); };
        button.Click += async (_, _) =>
        {
            if (active is not null || !Matches()) return;
            using var attempt = new CancellationTokenSource();
            active = attempt; Update();
            bool Current() => ReferenceEquals(active, attempt) && !attempt.IsCancellationRequested && Matches();
            try
            {
                Show("正在匿名检测已保存的线路…");
                var before = await Task.Run(() => _providerDrafts.ReadLine(draft));
                if (!Current()) return;
                if (before != saved) { RetireSavedSnapshot("线路已更改，请取消并重新打开。未检测。"); return; }
                var result = await NativePublicProbe.CheckAsync(draft.Provider, saved, attempt.Token);
                if (!Current()) return;
                var after = await Task.Run(() => _providerDrafts.ReadLine(draft));
                if (!Current()) return;
                if (after != saved) { RetireSavedSnapshot("线路已更改，已丢弃检测结果。请取消并重新打开。"); return; }
                Show(result switch
                {
                    NativePublicProbe.Outcome.Identified => $"已识别 {ProviderName(draft.Provider)} 服务。尚未登录。",
                    NativePublicProbe.Outcome.AnonymousDenied => "服务器拒绝匿名检测。尚未登录。",
                    NativePublicProbe.Outcome.Redirect => "服务器要求重定向，未跟随。请核对线路地址。",
                    NativePublicProbe.Outcome.WrongProvider => "服务类型与草稿不符。尚未登录。",
                    NativePublicProbe.Outcome.Unrecognized => "服务器响应无法识别。尚未登录。",
                    NativePublicProbe.Outcome.Timeout => "匿名检测超时。尚未登录。",
                    NativePublicProbe.Outcome.TlsFailed => "HTTPS 安全连接失败。请检查证书和地址。",
                    NativePublicProbe.Outcome.MissingCore => "无法载入原生线路组件。未检测。",
                    NativePublicProbe.Outcome.BadRoute => "线路地址无效。未检测。",
                    NativePublicProbe.Outcome.Cancelled => "已取消检测。",
                    _ => "线路当前无法访问。尚未登录。",
                });
            }
            catch (Exception e) when (DraftFailure(e))
            { if (Current()) Show("无法核对已保存的线路，未采用检测结果。"); }
            finally { if (ReferenceEquals(active, attempt)) { active = null; Update(); } }
        };
        Update(); return button;
    }
}
