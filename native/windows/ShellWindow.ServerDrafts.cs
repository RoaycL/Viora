using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private readonly ProviderDraftStore _providerDrafts;
    private bool _draftDialogOpen;
    private Action? _retireDraftAccountPage;

    // Only for normal Library entry; the explicit Home → Add Server route keeps its own handoff.
    private Button? _fullLibraryDraft;

    private Button AddServerDrafts(Grid header, Action<int?> showDraftCount, bool openHomeDraft)
    {
        var section = new StackPanel { Spacing = 8 };
        var add = new Button
        {
            Content = "添加服务器", FontFamily = BodyFont,
            IsEnabled = false, AllowFocusWhenDisabled = true,
        };
        var status = new TextBlock
        {
            Text = "正在读取服务器草稿…", Foreground = Secondary,
            FontFamily = BodyFont, TextWrapping = TextWrapping.Wrap,
        };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var items = new StackPanel { Spacing = 4 };
        AutomationProperties.SetName(add, "添加服务器");
        Grid.SetColumn(add, 1);
        header.Children.Add(add);
        section.Children.Add(status);
        var scroll = new ScrollViewer
        {
            Content = items, MaxHeight = 128,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        section.Children.Add(scroll);
        _view.Children.Add(section);

        bool IsCurrent() => !_exiting && IsDescendant(section, _view);
        _retireDraftAccountPage?.Invoke();
        var accountPage = new DraftAccountPage(_providerDrafts);
        void Paint(Button b, ProviderDraft d)
        {
            string state = accountPage.Signed(d) ? "已登录（本页）" : "未连接";
            string facts = $"  ·  {ProviderName(d.Provider)}  ·  {state}";
            if (b.Content is DraftRowContent content) content.SetFacts(facts);
            else b.Content = new DraftRowContent(d.Label, facts);
            AutomationProperties.SetName(b, $"编辑服务器草稿：{d.Label}{facts}");
        }
        var browse = new Button { Content = "查看媒体库", FontFamily = BodyFont, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(browse, "AccountBrowseLibraries");
        section.Children.Insert(1, browse);
        HomeDraftMount? handoff = null;
        browse.Click += async (_, _) =>
        {
            if (_draftDialogOpen || !IsCurrent() || _root.XamlRoot is not { } root) return;
            _draftDialogOpen = true;
            try
            {
                var ended = await accountPage.ShowLibraries(root, IsCurrent);
                if (!IsCurrent()) return;
                if (ended is not null)
                    await Load(ended.DraftId, ended.Feedback);
                else if (accountPage.HasAccount) browse.Focus(FocusState.Programmatic);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            { if (IsCurrent()) status.Text = "无法打开媒体库窗口，请关闭其他弹窗后重试。"; }
            finally { _draftDialogOpen = false; }
        };
        accountPage.Changed = () =>
        {
            if (!IsCurrent()) return;
            browse.Visibility = accountPage.HasAccount ? Visibility.Visible : Visibility.Collapsed;
            foreach (var child in items.Children) if (child is Button b && b.Tag is ProviderDraft d) Paint(b, d);
        };
        _retireDraftAccountPage = () => { _retireDraftAccountPage = null; accountPage.Dispose(); };
        if (openHomeDraft)
            handoff = WatchHomeDraftMount(add, section, IsCurrent, () => Edit(null, add, homeOrigin: true));

        async Task Load(Guid? select = null, string? feedback = null, bool orderSaved = false)
        {
            add.IsEnabled = false;
            try
            {
                var drafts = await Task.Run(_providerDrafts.Read);
                await accountPage.Revalidate();
                if (!IsCurrent()) return;
                _fullLibraryDraft = null;
                items.Children.Clear();
                showDraftCount(drafts.Count);
                const string full = "服务器草稿已达上限。仍可编辑已保存的草稿。";
                status.Text = drafts.Count >= ProviderDraftStore.Capacity
                    ? (feedback is null ? full : feedback + " " + full)
                    : feedback ?? (accountPage.HasAccount ? "已登录本页会话，可查看媒体库。" : "草稿仅保存在本机，不连接服务器。");
                add.IsEnabled = drafts.Count < ProviderDraftStore.Capacity;
                Button? selected = null;
                for (int i = 0; i < drafts.Count; i++)
                {
                    var draft = drafts[i];
                    var button = new Button
                    {
                        Tag = draft,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        FontFamily = BodyFont,
                    };
                    Paint(button, draft);
                    button.Click += async (_, _) => await Edit(draft, button);
                    var menu = new MenuFlyout();
                    var edit = new MenuFlyoutItem { Text = "编辑", FontFamily = BodyFont };
                    edit.Click += async (_, _) => await Edit(draft, button);
                    menu.Items.Add(edit);
                    void AddMove(string label, ProviderDraft adjacent, int step)
                    {
                        var move = new MenuFlyoutItem { Text = label, FontFamily = BodyFont };
                        move.Click += async (_, _) =>
                        {
                            if (_draftDialogOpen || !IsCurrent() || !items.Children.Contains(button)) return;
                            _draftDialogOpen = true;
                            try
                            {
                                bool saved = false;
                                try { await Task.Run(() => _providerDrafts.MoveAdjacent(draft, adjacent, step)); saved = true; }
                                catch (Exception error) when (DraftFailure(error)) { }
                                if (IsCurrent()) await Load(draft.Id, saved ? "已调整草稿顺序。" :
                                    "未调整顺序。草稿可能已变更，或文件暂时无法写入。", orderSaved: saved);
                            }
                            finally { _draftDialogOpen = false; }
                        };
                        menu.Items.Add(move);
                    }
                    if (i > 0) AddMove("向前移动", drafts[i - 1], -1);
                    if (i + 1 < drafts.Count) AddMove("向后移动", drafts[i + 1], 1);
                    button.ContextFlyout = menu;
                    items.Children.Add(button);
                    if (draft.Id == select) selected = button;
                }
                var focusState = FocusState.Programmatic;
                if (!openHomeDraft && drafts.Count == ProviderDraftStore.Capacity && items.Children[0] is Button first)
                {
                    _fullLibraryDraft = first;
                    // A delayed read may finish after entry. Do not redirect from the
                    // rail, another content control, or a dialog the user has opened.
                    if (selected is null && !_draftDialogOpen && add.FocusState is FocusState.Keyboard or FocusState.Programmatic)
                    {
                        focusState = add.FocusState; // Preserve the keyboard focus outline.
                        selected = first;
                    }
                }
                // A source may have been removed in another window. Never focus a disabled Add.
                if (select.HasValue && selected is null)
                    selected = add.IsEnabled ? add : (items.Children.Count > 0 ? items.Children[0] as Button : null);
                if (selected is not null && !selected.Focus(focusState))
                {
                    var root = _root.XamlRoot;
                    var before = root is null ? null : Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root);
                    void FocusWhenLoaded(object sender, RoutedEventArgs _)
                    {
                        selected.Loaded -= FocusWhenLoaded;
                        if (IsCurrent() && root is not null &&
                            ReferenceEquals(before, Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root)))
                            selected.Focus(focusState);
                    }
                    selected.Loaded += FocusWhenLoaded;
                }
                handoff?.ReadFinished(add.IsEnabled);
            }
            catch (Exception error) when (DraftFailure(error))
            {
                handoff?.Retire();
                if (!IsCurrent()) return;
                _fullLibraryDraft = null;
                items.Children.Clear();
                showDraftCount(null);
                status.Text = orderSaved ? "草稿顺序已保存，但无法重新读取。请重新进入资源库。" :
                    "无法读取服务器草稿，未修改原文件。请检查应用数据目录后重新进入资源库。";
            }
        }

        async Task Edit(ProviderDraft? prior, Button origin, bool homeOrigin = false)
        {
            if (_draftDialogOpen || !IsCurrent() || _root.XamlRoot is not { } root) return;
            _draftDialogOpen = true;
            accountPage.Select(prior);
            try
            {
                var name = new TextBox
                {
                    Header = "显示名称", Text = prior?.Label ?? "", MaxLength = 256,
                    PlaceholderText = "例如：客厅媒体库",
                };
                AutomationProperties.SetAutomationId(name, "DraftDisplayName");
                var kind = new ComboBox
                {
                    Header = "服务器类型", HorizontalAlignment = HorizontalAlignment.Stretch,
                    IsEnabled = prior is null,
                };
                foreach (var provider in Enum.GetValues<DraftProvider>()) kind.Items.Add(ProviderName(provider));
                kind.SelectedIndex = (int)(prior?.Provider ?? DraftProvider.Emby) - 1;
                var hint = new TextBlock
                {
                    Text = "这里只保存服务器类型和显示名称。请勿把账号、密码或令牌写入名称。",
                    FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap,
                };
                AutomationProperties.SetLiveSetting(hint, AutomationLiveSetting.Polite);
                var body = new StackPanel { Spacing = 12 };
                body.Children.Add(kind);
                body.Children.Add(name);
                body.Children.Add(hint);
                var dialog = new ContentDialog
                {
                    XamlRoot = root, FontFamily = BodyFont, Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
                    Title = prior is null ? "添加服务器" : "编辑服务器",
                    PrimaryButtonText = "保存草稿", CloseButtonText = "取消",
                    SecondaryButtonText = prior is null ? "" : "删除草稿…",
                    DefaultButton = homeOrigin ? ContentDialogButton.Close : ContentDialogButton.Primary,
                };
                bool saving = false;
                bool openLine = false, openAccount = false;
                ProviderDraft? saved = null;
                // Editing a primary line is a separate action on an existing row.
                // Never discard a pending name edit or write half of a two-file change.
                if (prior is { Provider: DraftProvider.Emby or DraftProvider.Jellyfin })
                {
                    var line = new Button { Content = "配置主线路", FontFamily = BodyFont };
                    AutomationProperties.SetAutomationId(line, "DraftPrimaryLineOpen");
                    body.Children.Add(line);
                    var login = new Button { Content = accountPage.Signed(prior) ? "退出本页登录" : "连接并登录", FontFamily = BodyFont };
                    AutomationProperties.SetAutomationId(login, "DraftAccountOpen");
                    body.Children.Add(login);
                    name.TextChanged += (_, _) => login.IsEnabled = line.IsEnabled = name.Text == prior.Label;
                    login.Click += (_, _) =>
                    {
                        if (saving || name.Text != prior.Label) return;
                        openAccount = true; dialog.Hide();
                    };
                    line.Click += (_, _) =>
                    {
                        if (saving || name.Text != prior.Label) return;
                        openLine = true;
                        dialog.Hide();
                    };
                }
                // Starting on the type selector is non-mutating. On Home
                // the dialog's default action is Close, never Save.
                dialog.Opened += (_, _) => (prior is null ? (Control)kind : name).Focus(FocusState.Programmatic);
                dialog.Closing += (_, args) => { if (saving) args.Cancel = true; };
                dialog.PrimaryButtonClick += async (_, args) =>
                {
                    var deferral = args.GetDeferral();
                    saving = true;
                    dialog.IsPrimaryButtonEnabled = false;
                    dialog.IsSecondaryButtonEnabled = false;
                    try
                    {
                        var provider = (DraftProvider)(kind.SelectedIndex + 1);
                        string label = name.Text;
                        saved = await Task.Run(() => _providerDrafts.Save(prior, provider, label));
                    }
                    catch (ArgumentException)
                    {
                        args.Cancel = true;
                        hint.Text = "请输入有效的显示名称（最多 256 个 UTF-8 字节），并选择服务器类型。";
                        name.Focus(FocusState.Programmatic);
                    }
                    catch (Exception error) when (DraftFailure(error))
                    {
                        args.Cancel = true;
                        hint.Text = "草稿未保存。请检查保存空间和权限；若草稿已在另一窗口编辑，请取消后重新进入资源库。";
                    }
                    finally
                    {
                        saving = false;
                        dialog.IsPrimaryButtonEnabled = true;
                        dialog.IsSecondaryButtonEnabled = prior is not null;
                        deferral.Complete();
                    }
                };
                var result = await dialog.ShowAsync();
                if (IsCurrent())
                {
                    if (openAccount && prior is not null)
                    {
                        string? feedback = await accountPage.LoginOrLogout(prior, root, IsCurrent);
                        if (!IsCurrent()) return;
                        if (feedback is not null) await Load(prior.Id, feedback);
                        else origin.Focus(FocusState.Programmatic);
                    }
                    else if (openLine && prior is not null)
                    {
                        accountPage.Forget();
                        string? feedback = await EditPrimaryLine(prior, root, IsCurrent);
                        if (!IsCurrent()) return;
                        if (feedback is not null) await Load(prior.Id, feedback);
                        else origin.Focus(FocusState.Programmatic);
                    }
                    else if (saved is not null) { accountPage.Forget(); await Load(saved.Id, "草稿已保存。尚未连接服务器。"); }
                    else if (result == ContentDialogResult.Secondary && prior is not null)
                    {
                        accountPage.Forget();
                        await ConfirmRemoval(prior, origin, root);
                    }
                    else origin.Focus(FocusState.Programmatic);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                if (IsCurrent()) status.Text = "无法打开服务器草稿编辑窗口，请关闭其他弹窗后重试。";
            }
            finally { _draftDialogOpen = false; }
        }

        async Task ConfirmRemoval(ProviderDraft draft, Button origin, XamlRoot root)
        {
            DraftLine? expected;
            try { expected = await Task.Run(() => _providerDrafts.ReadRemovalLine(draft)); }
            catch (Exception e) when (DraftFailure(e))
            {
                if (IsCurrent()) { status.Text = "未删除草稿。无法验证这条草稿或线路，请重新进入资源库。"; origin.Focus(FocusState.Programmatic); }
                return;
            }
            if (!IsCurrent()) return;
            var confirm = new ContentDialog
            {
                XamlRoot = root, FontFamily = BodyFont, Title = "删除服务器草稿？",
                Content = expected is null ? "仅删除这条本机草稿，不会改动服务器或其他设备。"
                    : $"将删除本机草稿「{draft.Label}」及其主线路「{expected.Name}」。不会改动服务器或其他设备。",
                PrimaryButtonText = "删除", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary || !IsCurrent())
            {
                if (IsCurrent()) origin.Focus(FocusState.Programmatic);
                return;
            }
            Action? retry;
            try { retry = await Task.Run(() => _providerDrafts.Remove(draft, expected)); }
            catch (Exception e) when (DraftFailure(e))
            {
                if (!IsCurrent()) return;
                await Load();
                if (IsCurrent()) { status.Text = "未删除草稿。记录可能已更改，或应用无法写入。"; add.Focus(FocusState.Programmatic); }
                return;
            }
            if (!IsCurrent()) return;
            const string retained = "草稿已删除，本机主线路文件未清除。";
            string result = "草稿已删除。";
            if (retry is not null)
            {
                result = retained;
                var partial = new ContentDialog
                {
                    XamlRoot = root, FontFamily = BodyFont, Title = "主线路文件未清除",
                    Content = retained + "可重试清除本次删除对应的线路，不会清理其他文件。",
                    PrimaryButtonText = "重试清除", CloseButtonText = "关闭",
                    DefaultButton = ContentDialogButton.Close,
                };
                // The first part has already committed. Never say that the draft
                // deletion failed, even if the retry UI cannot be reopened.
                try
                {
                    if (await partial.ShowAsync() == ContentDialogResult.Primary && IsCurrent())
                    {
                        await Task.Run(retry);
                        result = "草稿已删除，主线路已清除。";
                    }
                }
                catch (Exception e) when (DraftFailure(e) || e is InvalidOperationException or System.Runtime.InteropServices.COMException)
                { result = retained; }
            }
            if (!IsCurrent()) return;
            await Load(feedback: result);
            if (IsCurrent()) add.Focus(FocusState.Programmatic);
        }

        add.Click += async (_, _) =>
        {
            handoff?.Retire();
            await Edit(null, add);
        };
        _ = Load();
        return add;
    }

    // Measure the fixed facts first, but keep them immediately after a short name.
    private sealed class DraftRowContent : Panel
    {
        private readonly TextBlock _name;
        private readonly TextBlock _facts;

        public DraftRowContent(string name, string facts)
        {
            IsHitTestVisible = false;
            _name = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis };
            _facts = new TextBlock { Text = facts, TextTrimming = TextTrimming.CharacterEllipsis };
            Children.Add(_name);
            Children.Add(_facts);
        }

        public void SetFacts(string value) { if (_facts.Text != value) _facts.Text = value; }

        protected override Size MeasureOverride(Size available)
        {
            _facts.Measure(available);
            _name.Measure(new Size(Math.Max(0, available.Width - _facts.DesiredSize.Width), available.Height));
            return new Size(_name.DesiredSize.Width + _facts.DesiredSize.Width,
                Math.Max(_name.DesiredSize.Height, _facts.DesiredSize.Height));
        }

        protected override Size ArrangeOverride(Size final)
        {
            double facts = Math.Min(final.Width, _facts.DesiredSize.Width);
            double name = Math.Min(final.Width - facts, _name.DesiredSize.Width);
            _name.Arrange(new Rect(0, 0, name, final.Height));
            _facts.Arrange(new Rect(name, 0, facts, final.Height));
            return final;
        }
    }

    private static bool DraftFailure(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    private static string ProviderName(DraftProvider provider) => provider switch
    {
        DraftProvider.Emby => "Emby",
        DraftProvider.Jellyfin => "Jellyfin",
        DraftProvider.Plex => "Plex",
        DraftProvider.FnOs => "飞牛影视",
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };
}
