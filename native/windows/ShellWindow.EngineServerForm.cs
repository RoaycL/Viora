#if VIORA_ENGINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

// 添加 / 编辑服务器, as a page of the main window (lib/features/library/server_edit_page.dart).
internal sealed partial class ShellWindow
{
    private void EditServer(string? id)
    {
        if (_enginePage is not LibraryPage) ShowEngineLibrary();
        Go(new ServerFormPage(this, id), deeper: true);
    }

    private sealed class ServerFormPage(ShellWindow shell, string? id) : EngineListPage()
    {
        private sealed record LineBoxes(EngineForm.Field Name, EngineForm.Field Url);

        private readonly List<LineBoxes> _lines = [];
        private readonly StackPanel _fields = new();
        private StackPanel? _kinds, _lineRows, _plex, _error, _buttons;
        private EngineForm.Field? _user, _password, _name, _agent;
        private EngineForm.Toggle? _https, _proxied, _adult;
        private TextBlock? _ports, _errorText;
        private ServerDraft _draft = null!;
        private ServerKind _kind;
        private string? _code;
        private bool _busy;
        /// <summary>Each request for a code is one more; what an older one brings is dropped.</summary>
        private int _pin;

        private bool Editing => id is not null;

        public override void Start()
        {
            _draft = shell.Engine.Draft(id);
            _kind = _draft.Kind;
            Column.Children.Add(Header(Editing ? "编辑服务器" : "添加服务器", "", 20, 32).View);
            // This page has a plain backdrop. The brighter video overlay obscures the field outlines.
            var panel = new Border
            {
                CornerRadius = new CornerRadius(24), Padding = new Thickness(44), Child = _fields,
                Background = PlayerUi.Brush(ShellLayout.Glass), BackgroundSizing = BackgroundSizing.OuterBorderEdge,
                BorderBrush = PlayerUi.Brush(ShellLayout.GlassBorder), BorderThickness = new Thickness(1),
            };
            AddMargin(panel);
            Column.Children.Add(panel);

            _kinds = Part("kinds");
            _lineRows = new StackPanel { Spacing = 16, Margin = new Thickness(0, 28, 0, 12) };
            _fields.Children.Add(_lineRows);
            var more = Part("more");
            _ports = Words("", 18, Muted, wrap: true);
            var add = Pill("添加备用线路", PlayerIcons.Add, () => { AddLine("", ""); DrawLines(); _lines[^1].Name.Input.Focus(shell._keyboard ? FocusState.Keyboard : FocusState.Programmatic); });
            var row = new Grid { ColumnSpacing = 20 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            SetColumn(_ports, 1);
            row.Children.Add(add);
            row.Children.Add(_ports);
            _https = new EngineForm.Toggle("使用 HTTPS", _draft.Https, _ => Explain());
            Set(more, Placed("more", row, [("add", add)]));
            Switch("https", _https, 16);

            _user = new EngineForm.Field("用户名", _draft.Username);
            _password = new EngineForm.Field("密码", _draft.Password, secret: true);
            Pair("account", _user, _password);
            _plex = Part("plex");
            _name = new EngineForm.Field("显示名称（可留空，自动读取服务器名）", _draft.Name);
            _agent = new EngineForm.Field("UA（留空使用全局设置；填了登录、浏览、播放都用它）", _draft.UserAgent);
            Pair("names", _name, _agent);
            _proxied = new EngineForm.Toggle("线路走反向代理", _draft.Proxied, _ => { });
            Switch("proxied", _proxied, 28);
            _adult = new EngineForm.Toggle("成人内容（R18）", _draft.Adult, _ => { });
            Switch("adult", _adult, 12);
            _error = new StackPanel { Margin = new Thickness(0, 32, 0, 0) };
            _errorText = Words("", 22, Bad, wrap: true);
            _errorText.IsTextSelectionEnabled = false;
            _error.Children.Add(_errorText);
            _errorText.Visibility = Visibility.Collapsed;
            _fields.Children.Add(_error);
            _buttons = Part("save");

            foreach (var (name, url) in _draft.Lines) AddLine(name, url);
            if (_lines.Count == 0) AddLine("", "");
            DrawKinds();
            DrawLines();
            DrawPlex();
            DrawButtons();
            Explain();
            FirstLine = Editing ? "account" : "line0";
        }

        // The panel is one child of the page, so its lines are kept here rather than by Section.
        private readonly List<string> _order = [];

        private StackPanel Part(string line, double top = 0)
        {
            var place = new StackPanel { Margin = new Thickness(0, top, 0, 0) };
            _fields.Children.Add(place);
            _order.Add(line);
            return place;
        }

        private new void Set(StackPanel place, Line line)
        {
            Put(line, place);
            // The address lines come after the server types, however many there are.
            Order(_order.SelectMany(o => o == "kinds" ? Enumerable.Range(0, 64).Select(i => $"line{i}").Prepend(o) : [o]).ToArray());
        }

        private void Switch(string line, EngineForm.Toggle toggle, double top) => Set(Part(line, top), Placed(line, toggle.View, [("switch", toggle.View)]));

        private void Pair(string line, EngineForm.Field a, EngineForm.Field b)
        {
            var row = new Grid { ColumnSpacing = 24 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition());
            SetColumn(b.View, 1);
            row.Children.Add(a.View);
            row.Children.Add(b.View);
            Set(Part(line, 24), Placed(line, row, a.Stops.Concat(b.Stops).Select((s, i) => ($"{i}", s))));
            a.Entered = () => b.Input.Focus(FocusState.Keyboard);
            b.Entered = () => Navigate(Windows.System.VirtualKey.Down);
        }

        private void DrawKinds()
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            var stops = new List<(string, Control)>();
            foreach (var kind in new[] { ServerKind.Emby, ServerKind.Jellyfin, ServerKind.Plex, ServerKind.Fnos })
            {
                var chip = EngineForm.Choice(KindNames[kind], kind == _kind, () =>
                {
                    if (Editing || kind == _kind) return;
                    _kind = kind;
                    // A code still waited for must not fill in another server's form.
                    if (kind != ServerKind.Plex) { _pin++; _code = null; }
                    DrawKinds();
                    DrawPlex();
                    Explain();
                }, KindLogo(kind, 64));
                chip.IsEnabled = !Editing || kind == _kind;
                chip.Opacity = chip.IsEnabled ? 1 : .4;
                row.Children.Add(chip);
                stops.Add(($"{kind}", chip));
            }
            var label = Words("服务器类型", 20, PlayerUi.TextTertiary);
            Set(_kinds!, Placed("kinds", new StackPanel { Spacing = 12, Children = { label, row } }, stops, toTop: true));
        }

        private void AddLine(string name, string url)
        {
            var i = _lines.Count;
            var boxes = new LineBoxes(new EngineForm.Field("", name), new EngineForm.Field("", url));
            boxes.Name.Entered = () => boxes.Url.Input.Focus(FocusState.Keyboard);
            boxes.Url.Entered = () => Navigate(Windows.System.VirtualKey.Down);
            boxes.Url.Changed = () =>
            {
                // An address pasted with its protocol sets the switch.
                if (_https is { } https && ServerDraft.SchemeIn(boxes.Url.Text) is { } secure && secure != https.On) https.On = secure;
                Explain();
            };
            _lines.Add(boxes);
        }

        private void DrawLines()
        {
            for (var i = 0; i < 64; i++) if (i >= _lines.Count) { if (i < _lineRows!.Children.Count) RemoveRow($"line{i}", (StackPanel)_lineRows.Children[i]); }
            // A box can stand in one place only: all rows come apart before they are put together again.
            foreach (var place in _lineRows!.Children.OfType<StackPanel>()) foreach (var old in place.Children.OfType<Grid>()) old.Children.Clear();
            while (_lineRows.Children.Count > _lines.Count) _lineRows.Children.RemoveAt(_lineRows.Children.Count - 1);
            for (var i = 0; i < _lines.Count; i++)
            {
                var (name, url) = _lines[i];
                name.Label = i == 0 ? "主线路名称" : "备用线路名称";
                name.Hint = i == 0 ? "主线路" : $"线路 {i + 1}";
                url.Label = i == 0 ? "服务器地址" : "备用线路地址";
                var row = new Grid { ColumnSpacing = 20 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                SetColumn(url.View, 1);
                row.Children.Add(name.View);
                row.Children.Add(url.View);
                List<(string Key, Control Target)> stops = [("name", name.Input), ("url", url.Input)];
                if (i > 0)
                {
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var mine = _lines[i];
                    var remove = Round("删除这条线路", PlayerIcons.Close, () => { _lines.Remove(mine); DrawLines(); Explain(); });
                    remove.VerticalAlignment = VerticalAlignment.Bottom;
                    SetColumn(remove, 2);
                    row.Children.Add(remove);
                    stops.Add(("remove", remove));
                }
                if (i >= _lineRows.Children.Count) _lineRows.Children.Add(new StackPanel());
                var line = Placed($"line{i}", row, stops);
                if (i == 0 && !Editing) line.Remembered = "url";
                Set((StackPanel)_lineRows.Children[i], line);
            }
            Explain();
        }

        /// <summary>The words that follow what is chosen.</summary>
        private void Explain()
        {
            if (_https is null || _proxied is null || _user is null || _password is null) return;
            var secure = _https.On;
            foreach (var line in _lines)
                line.Url.Hint = _kind switch
                {
                    ServerKind.Plex => secure ? "plex.example.com:443" : "192.168.1.10:32400",
                    ServerKind.Fnos => secure ? "nas.example.com:5667" : "192.168.1.10:5666",
                    _ => secure ? "emby.example.com:8920" : "192.168.1.10:8096",
                };
            _ports!.Text = _kind switch
            {
                ServerKind.Plex => "填 Plex 服务器自己的地址（默认端口 32400）",
                ServerKind.Fnos => "填飞牛 NAS 的地址（默认 HTTP 5666 / HTTPS 5667），和网页端打开飞牛影视的地址一样，不用加 /v",
                _ => "Emby 会自动补 /emby 路径；端口按地址里写的（Emby 默认 HTTP 8096 / HTTPS 8920）",
            };
            _https.Note = secure ? "所有线路使用 https://（外网域名、反代通常用这个）" : "所有线路使用 http://（内网地址通常用这个）";
            _user.Label = _kind switch { ServerKind.Plex => "Plex 账号（邮箱或用户名）", ServerKind.Fnos => "飞牛账号", _ => "用户名" };
            _password.Helper = _kind == ServerKind.Plex ? "开了两步验证：密码后面直接接上 6 位验证码。账号留空时这里填 X-Plex-Token"
                : Editing && !shell.Engine.HasPassword(id!) ? "这台服务器没有保存的密码（添加时没填，或者是从别处导入的）；有密码的话填上再保存" : null;
            _proxied.Note = Draft().HasLan ? "内网地址（如 192.168.x.x）会自动直连，不经过反向代理；需要先在「设置 → 接口与网络」填写完整地址" : "需要先在「设置 → 接口与网络」填写完整地址";
        }

        private ServerDraft Draft() => new(id, _kind, _name?.Text ?? "", _lines.Select(l => (l.Name.Text, l.Url.Text)).ToList(), _https!.On,
            _user!.Text, _password!.Text, _agent?.Text ?? "", _proxied!.On, _adult?.On ?? false);

        private void DrawButtons()
        {
            var save = Pill(_busy ? "正在连接…" : Editing ? "保存并重新连接" : "连接并登录", _busy ? PlayerIcons.HourglassTop : PlayerIcons.Login, _busy ? null : () => _ = Save(), large: true);
            var cancel = Pill("取消", null, () => shell.EngineBack());
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 40, Children = { save, cancel } };
            Set(_buttons!, Placed("save", row, [("save", save), ("cancel", cancel)]));
        }

        private void Fail(string? text)
        {
            _errorText!.Text = text ?? "";
            _errorText.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
            _errorText.Margin = new Thickness(0, 0, 0, text is null ? 0 : 20);
        }

        private async Task Save()
        {
            if (_busy) return;
            _busy = true;
            Fail(null);
            DrawButtons();
            try
            {
                var saved = await shell.Engine.SaveServer(Draft());
                shell.SayOnHome($"已保存「{EngineTrialSession.NameOf(saved)}」");
                _ = shell.Reindex(saved.Id, full: true);
                if (shell.Showing(this)) shell.EngineBack();
            }
            catch (Exception e) when (e is not OutOfMemoryException) { Fail(EngineTrialSession.Describe(e)); }
            _busy = false;
            if (shell.Showing(this)) DrawButtons();
        }

        // ---- plex.tv/link ----

        private void DrawPlex()
        {
            if (_kind != ServerKind.Plex)
            {
                RemoveRow("plex", _plex!);
                _plex!.Margin = new Thickness(0);
                return;
            }
            _plex!.Margin = new Thickness(0, 20, 0, 0);
            var link = Pill(_code is null ? "用 plex.tv/link 授权登录" : "重新获取授权码", PlayerIcons.Link, () => _ = Authorize());
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 28, Children = { link } };
            if (_code is { } code)
            {
                var big = Words(code, 48, 0xFFE5A00D, bold: true);
                big.CharacterSpacing = 125;
                row.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { Words("在手机或电脑上打开 plex.tv/link，输入", 22), big } });
            }
            Set(_plex, Placed("plex", row, [("link", link)]));
        }

        private async Task Authorize()
        {
            var turn = ++_pin;
            Fail(null);
            _code = null;
            DrawPlex();
            bool Wanted() => turn == _pin && shell.Showing(this) && !shell._exiting;
            try
            {
                var pin = await shell.Engine.PlexPin();
                if (!Wanted()) return;
                _code = pin.Code;
                DrawPlex();
                for (var until = DateTime.UtcNow.AddMinutes(10); DateTime.UtcNow < until;)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2));
                    if (!Wanted()) return;
                    if (await shell.Engine.PlexToken(pin.Id) is not { Length: > 0 } token) continue;
                    if (!Wanted()) return;
                    _code = null;
                    _user!.Text = "";
                    _password!.Text = token;
                    DrawPlex();
                    shell.SayOnHome("plex.tv 授权成功");
                    if (_lines.Any(l => l.Url.Text.Trim().Length > 0)) await Save();
                    return;
                }
                _code = null;
                DrawPlex();
            }
            catch (EngineException e)
            {
                if (!Wanted()) return;
                _code = null;
                DrawPlex();
                Fail(EngineTrialSession.Describe(e));
            }
        }
    }
}
#endif
