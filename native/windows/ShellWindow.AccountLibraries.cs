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
    private sealed partial class DraftAccountPage
    {
        internal async Task<DraftLibraryExit?> ShowLibraries(XamlRoot root,Func<bool> mounted)
        {
            if(closed || !mounted() || owner is not { } sourceDraft || line is not { } sourceLine || account is not { } active)return null;
            DraftLibraryExit? ended=null;
            NativeSavedAccount.ViewVisit? visit=null;
            bool closing=false,reading=false;
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var note=new TextBlock{Text="正在读取媒体库…",FontFamily=BodyFont,Foreground=Secondary,TextWrapping=TextWrapping.Wrap};
            AutomationProperties.SetLiveSetting(note,AutomationLiveSetting.Polite);
            var rows=new StackPanel{Spacing=8};
            var body=new StackPanel{Spacing=12};body.Children.Add(note);body.Children.Add(rows);
            var dialog=new ContentDialog{Title=sourceDraft.Label+" · 媒体库",XamlRoot=root,FontFamily=BodyFont,
                Content=new ScrollViewer{Content=body,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Auto},
                PrimaryButtonText="刷新",CloseButtonText="关闭",DefaultButton=ContentDialogButton.Close};
            bool Visible()=>!closed && !closing && !stop.IsCancellationRequested && mounted();
            bool ReflectLoss(DraftLibraryExit lost)
            {
                // IsCurrent retired the original handle, or it was already gone.
                // Clear only its UI: an unconditional accounts.Forget() could
                // also end a newer sign-in that finished on the transport thread.
                if(closed || !mounted() || !lost.OwnsPresentation(account))return false;
                ended=lost;owner=null;line=null;account=null;Changed?.Invoke();
                return true;
            }
            async Task<bool> SessionEnded(NativeSavedAccount.Reason? reason=null)
            {
                var lost=await Task.Run(()=>DraftLibraryExit.Inspect(accounts,active,sourceDraft,sourceLine,reason));
                if(!Visible() || !ReferenceEquals(active,account))return true;
                if(lost is null)return false;
                if(ReflectLoss(lost)){rows.Children.Clear();note.Text=lost.Feedback;}
                return true;
            }
            async Task Read()
            {
                if(!Visible() || reading || !ReferenceEquals(active,account))return;
                reading=true;dialog.IsPrimaryButtonEnabled=false;rows.Children.Clear();note.Text="正在读取媒体库…";
                try {
                    visit??=accounts.OpenViews(active,sourceDraft,sourceLine);
                    var list=await accounts.ViewsAsync(visit,stop.Token);
                    if(!Visible() || !ReferenceEquals(active,account))return;
                    if(await SessionEnded())return;
                    if(!Visible() || !ReferenceEquals(active,account))return;
                    foreach(var entry in list){
                        if(!accounts.Owns(visit,entry)){rows.Children.Clear();note.Text="媒体库列表已更改，请重新读取。";return;}
                        // This stage reads library names; do not present unimplemented item navigation.
                        rows.Children.Add(new TextBlock{Text=entry.Name,Tag=entry,FontFamily=BodyFont,TextWrapping=TextWrapping.Wrap});
                    }
                    note.Text=list.Count==0?"没有可显示的影视媒体库。":$"共 {list.Count} 个影视媒体库";
                }catch(NativeSavedAccount.Failure ex){
                    if(!Visible() || !ReferenceEquals(active,account))return;
                    if(ex.Code is NativeSavedAccount.Reason.Rejected or NativeSavedAccount.Reason.Changed) {
                        if(await SessionEnded(ex.Code))return;
                        if(!Visible() || !ReferenceEquals(active,account))return;
                    }
                    note.Text=ex.Code switch {
                        NativeSavedAccount.Reason.Busy=>"另一个媒体库窗口尚未关闭，请先关闭该窗口。",
                        NativeSavedAccount.Reason.Rejected=>"服务器已拒绝本次读取。",
                        NativeSavedAccount.Reason.Changed=>"本次读取已结束，可刷新媒体库。",
                        NativeSavedAccount.Reason.Redirect=>"服务器要求重定向，未发送到其他地址。",
                        NativeSavedAccount.Reason.Untrusted=>"HTTPS 安全连接失败，未读取媒体库。",
                        NativeSavedAccount.Reason.Timeout=>"读取媒体库超时，可点击刷新重试。",
                        NativeSavedAccount.Reason.InvalidReply=>"媒体库响应不完整或不属于当前账号，未显示结果。",
                        _=>"无法读取媒体库，请稍后重试。"
                    };
                }finally{reading=false;if(Visible())dialog.IsPrimaryButtonEnabled=ReferenceEquals(active,account);}
            }
            dialog.Opened+=async (_,_)=>await Read();
            dialog.PrimaryButtonClick+=async (_,args)=>{args.Cancel=true;await Read();};
            dialog.Closing+=(_,_)=>{closing=true;stop.Cancel();rows.Children.Clear();if(visit is not null)accounts.LeaveViews(visit);};
            using var retire=lifetime.Token.Register(()=>{if(!closing)dialog.Hide();});
            try { await dialog.ShowAsync(); }
            finally { closing=true;stop.Cancel();rows.Children.Clear();if(visit is not null)accounts.LeaveViews(visit); }
            if(closed || !mounted())return null;
            if(ended is not null)return account is null ? ended : null;
            // Close can beat the UI continuation after a wire-level 401 has
            // retired this account. Do not trust the old button or signed-in text.
            if(!ReferenceEquals(active,account))return null;
            var missed=await Task.Run(()=>DraftLibraryExit.Inspect(accounts,active,sourceDraft,sourceLine));
            return missed is not null && ReflectLoss(missed) ? missed : null;
        }
    }
}
