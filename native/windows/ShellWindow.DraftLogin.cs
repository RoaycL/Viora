using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    // Owned by one mounted Library. Navigation, shutdown, editing a different
    // source or changing its configuration revokes the local session handle.
    private sealed partial class DraftAccountPage(ProviderDraftStore store) : IDisposable
    {
        private readonly NativeSavedAccount accounts = new(store);
        private readonly CancellationTokenSource lifetime = new();
        private ProviderDraft? owner;
        private DraftLine? line;
        private NativeSavedAccount.Handle? account;
        private bool closed;
        internal Action? Changed;
        internal bool HasAccount => !closed && account is not null;
        internal bool Signed(ProviderDraft d) => !closed && owner==d && account is not null;
        internal void Select(ProviderDraft? d) { if(owner is not null && owner!=d) Forget(); }
        internal void Forget()
        {
            accounts.Forget(); owner=null; line=null; account=null; Changed?.Invoke();
        }
        internal async Task Revalidate()
        {
            if(closed || account is not { } a || owner is not { } d || line is not { } l) return;
            if(!await Task.Run(()=>accounts.IsCurrent(a,d,l)) && ReferenceEquals(a,account)) Forget();
        }
        public void Dispose()
        {
            if(closed)return;
            closed=true; Changed=null; owner=null; line=null; account=null;
            lifetime.Cancel(); accounts.Dispose(); lifetime.Dispose();
        }
        internal async Task<string?> LoginOrLogout(ProviderDraft draft,XamlRoot root,Func<bool> mounted)
        {
            if(closed || !mounted())return null;
            if(Signed(draft)){Forget();return "已退出本页登录，未向服务器请求撤销令牌。";}
            DraftLine? saved;
            try {saved=await Task.Run(()=>store.ReadLine(draft));}
            catch(Exception e) when(DraftFailure(e)){return "无法核对已保存的线路，未登录。";}
            if(closed || !mounted())return null;
            if(saved is null || !saved.Address.StartsWith("https://",StringComparison.Ordinal))
                return "请先配置并保存 HTTPS 主线路再登录。HTTP 线路仅支持匿名检测，不会发送账号或密码。";
            var user=new TextBox {Header="用户名",MaxLength=256,FontFamily=BodyFont};
            var pass=new PasswordBox {Header="密码",MaxLength=1024,FontFamily=BodyFont,PasswordRevealMode=PasswordRevealMode.Hidden};
            AutomationProperties.SetAutomationId(user,"ServerLoginUser");AutomationProperties.SetAutomationId(pass,"ServerLoginPassword");
            var fields=new Grid{ColumnSpacing=12};
            fields.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
            fields.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
            fields.Children.Add(user);Grid.SetColumn(pass,1);fields.Children.Add(pass);
            var feedback=new TextBlock{Text="账号和密码不会保存。退出本页或切换服务器会结束本次登录。",FontFamily=BodyFont,Foreground=Secondary,TextWrapping=TextWrapping.Wrap};
            AutomationProperties.SetLiveSetting(feedback,AutomationLiveSetting.Polite);
            var at=new TextBlock{Text=$"{ProviderName(draft.Provider)} · {draft.Label}\n{saved.Name}：{saved.Address}",FontFamily=BodyFont,TextWrapping=TextWrapping.Wrap};
            AutomationProperties.SetAutomationId(at,"ServerLoginSource");
            var body=new StackPanel{Spacing=12};body.Children.Add(at);body.Children.Add(fields);body.Children.Add(feedback);
            var dialog=new ContentDialog{Title="登录媒体服务器",XamlRoot=root,FontFamily=BodyFont,
                Content=new ScrollViewer{Content=body,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Auto},
                PrimaryButtonText="连接并登录",CloseButtonText="取消",DefaultButton=ContentDialogButton.None,IsPrimaryButtonEnabled=false};
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            bool busy=false,acknowledged=false,closing=false,terminal=false;
            bool Current()=>!closed && !closing && !stop.IsCancellationRequested && mounted();
            void Refresh(){dialog.IsPrimaryButtonEnabled=Current() && !terminal && !busy && !string.IsNullOrWhiteSpace(user.Text);}
            void StopStaleLogin()
            {
                // The immutable saved line cannot be repaired in this form. Never
                // invite a second credential submission against that obsolete snapshot.
                if(!Current() || terminal)return;
                terminal=true;accounts.Forget();user.Text="";pass.Password="";
                dialog.IsPrimaryButtonEnabled=false;dialog.PrimaryButtonText="";
                dialog.CloseButtonText="关闭";dialog.DefaultButton=ContentDialogButton.Close;
                var terminalNote=new TextBlock{Text="无法核对已保存的线路或本机身份，登录已停止。请关闭后重新打开服务器。",
                    FontFamily=BodyFont,Foreground=Secondary,TextWrapping=TextWrapping.Wrap};
                AutomationProperties.SetLiveSetting(terminalNote,AutomationLiveSetting.Polite);
                dialog.Content=terminalNote;
                // After replacement, the stock Close button is the sole focusable action.
                dialog.DispatcherQueue.TryEnqueue(()=>{
                    if(Current() && terminal && Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(dialog) is Control close)
                        close.Focus(FocusState.Programmatic);
                });
            }
            user.TextChanged+=(_,_)=>Refresh();
            dialog.Opened+=(_,_)=>user.Focus(FocusState.Programmatic);
            dialog.Closing+=(_,_)=>{
                closing=true;pass.Password="";user.Text="";
                if(!acknowledged)stop.Cancel();
            };
            // Caller can abandon the dialog immediately; the asynchronous TLS/HTTP
            // completion can no longer display status or publish a new identity.
            dialog.PrimaryButtonClick+=async (_,args)=>{
                args.Cancel=true;
                if(!Current() || terminal || busy || string.IsNullOrWhiteSpace(user.Text))return;
                busy=true;Refresh();user.IsEnabled=false;pass.IsEnabled=false;
                string username=user.Text;
                char[] password=pass.Password.ToCharArray();pass.Password="";
                try {
                    feedback.Text="正在连接…";
                    var operation=accounts.SignInAsync(draft,saved,username,password,stop.Token);
                    Array.Clear(password); // SignInAsync owns its encoded request before its first await.
                    var authenticated=await operation;
                    if(!Current())return;
                    if(!await Task.Run(()=>accounts.IsCurrent(authenticated,draft,saved))) {
                        StopStaleLogin();
                        return;
                    }
                    if(!Current())return;
                    owner=draft;line=saved;account=authenticated;acknowledged=true;Changed?.Invoke();dialog.Hide();
                } catch(NativeSavedAccount.Failure ex) {
                    if(ex.Code==NativeSavedAccount.Reason.Changed) { StopStaleLogin(); return; }
                    if(Current())feedback.Text=ex.Code switch {
                        NativeSavedAccount.Reason.Rejected=>"服务器拒绝登录。请核对账号和密码后重试。",
                        NativeSavedAccount.Reason.Untrusted=>"HTTPS 安全连接失败。请检查证书和地址，未登录。",
                        NativeSavedAccount.Reason.Redirect=>"服务器要求重定向，未跟随。请核对线路地址。",
                        NativeSavedAccount.Reason.Timeout=>"登录超时。可重新输入密码后再试。",
                        NativeSavedAccount.Reason.InvalidReply=>"服务器未返回可核验的登录信息，未登录。",
                        NativeSavedAccount.Reason.InvalidInput=>"账号或密码格式无效，未登录。",
                        NativeSavedAccount.Reason.HttpsRequired=>"仅 HTTPS 线路支持登录。",
                        NativeSavedAccount.Reason.Cancelled=>"已取消登录。",
                        NativeSavedAccount.Reason.MissingCore=>"原生线路组件不可用，未登录。",
                        _=>"线路当前不可用，未登录。"
                    };
                } finally {
                    Array.Clear(password);
                    if(Current() && !acknowledged && !terminal) {
                        busy=false;user.IsEnabled=true;pass.IsEnabled=true;Refresh();
                        pass.Focus(FocusState.Programmatic);
                    }
                }
            };
            using var retire=lifetime.Token.Register(()=>{if(!closing)dialog.Hide();});
            try { await dialog.ShowAsync(); }
            finally { closing=true; stop.Cancel(); pass.Password="";user.Text="";if(!acknowledged)Forget(); }
            if(terminal && mounted() && !closed)return "登录已停止。重新打开服务器可核对当前线路。";
            return acknowledged && mounted() && !closed ? "已登录本页会话。离开资源库会退出；不会保存账号或密码。" : null;
        }
    }
}
