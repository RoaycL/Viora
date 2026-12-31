#if VIORA_ENGINE
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using uniffi.viora_engine;
using Viora.WinUI.EngineTrial;
using Viora.WinUI.Mpv;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private sealed partial class CalendarPage(ShellWindow shell) : EngineListPage
    {
        private readonly CancellationTokenSource _stop = new();
        private DateOnly _week = CalendarEpisode.Monday(DateOnly.FromDateTime(DateTime.Today));
        private CalendarFilter _view;
        private CalendarResult _calendar = new([], 0, 0);
        private CalendarEpisode[] _shown = [];
        private CalendarCopy[] _plan = [];
        private Button _mark = null!, _update = null!;
        private StackPanel _tabs = null!, _body = null!;
        private TextBlock _note = null!, _summary = null!;
        private Wall? _wall;
        private bool _busy;

        public override void Start()
        {
            Unloaded += (_, _) => _stop.Cancel();
            _update = SmallChip("更新剧集", false, () => _ = Read(true), PlayerIcons.Refresh);
            _mark = SmallChip("批量已看", false, () => _ = Mark(), PlayerIcons.Check);
            (var head, _note) = Header("追更日历", "读取中…", 20, 24, _update, _mark);
            Set(Section("head"), Placed("head", head, [("refresh", _update), ("mark", _mark)]));
            _tabs = Section("tabs");
            _summary = Words("", 18, PlayerUi.TextTertiary, wrap: true);
            AddMargin(_summary, 18, 24);
            Column.Children.Add(_summary);
            _body = Section("wall");
            _body.Children.Add(Waiting(MediaCardShape.Landscape, 2));
            _ = Read(false);
        }

        private void SetBusy(bool value)
        {
            _busy = value;
            _update.IsEnabled = !value;
            _mark.IsEnabled = !value && _plan.Length > 0;
        }

        private async Task Read(bool refresh)
        {
            if (_busy) return;
            SetBusy(true);
            if (refresh) _note.Text = "正在更新收藏、观看记录和剧集…";
            try
            {
                var next = await shell.Engine.TrackingCalendar(refresh, _stop.Token);
                if (!shell.Showing(this) || _stop.IsCancellationRequested) return;
                _calendar = next;
                _note.Text = $"{next.Series} 部剧集" + (next.Missed == 0 ? "" : $" · {next.Missed} 项未更新");
                Draw();
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (!shell.Showing(this)) return;
                _note.Text = "无法更新剧集";
                if (_wall is null) Set(_body, Failure("wall", EngineTrialSession.Describe(e), () => _ = Read(refresh)));
                else shell.SayOnHome(EngineTrialSession.Describe(e));
            }
            finally { if (shell.Showing(this)) SetBusy(false); }
        }

        private void Draw()
        {
            void Switch(CalendarFilter view) { _view = view; Draw(); }
            void Shift(int n)
            {
                _week = n == 0 ? CalendarEpisode.Monday(DateOnly.FromDateTime(DateTime.Today)) : _week.AddDays(n);
                if (_view is not (CalendarFilter.Air or CalendarFilter.Added)) _view = CalendarFilter.Added;
                Draw();
            }
            Button Tab(string label, CalendarFilter view) => SmallChip(label, _view == view, () => Switch(view));
            Set(_tabs, Buttons("tabs", [
                ("added", Tab("本周入库", CalendarFilter.Added)),
                ("air", Tab("本周播出", CalendarFilter.Air)),
                ("pending", Tab("全部待看", CalendarFilter.Pending)),
                ("unknown", Tab("日期待定", CalendarFilter.Unknown)),
                ("prev", SmallChip("上一周", false, () => Shift(-7))),
                ("today", SmallChip("回到本周", false, () => Shift(0))),
                ("next", SmallChip("下一周", false, () => Shift(7))),
            ]));
            _shown = CalendarEpisode.Select(_calendar.Rows, _view, _week);
            _plan = CalendarEpisode.MarkPlan(_shown, _view == CalendarFilter.Added ? _week : null);
            var range = _view is CalendarFilter.Added or CalendarFilter.Air ? $"{_week:yyyy-MM-dd} 至 {_week.AddDays(6):yyyy-MM-dd} · " : "";
            _summary.Text = $"{range}{_shown.Length} 集 · 来自收藏和观看记录，入库按本地时间计算，播出按来源日期显示";
            SetBusy(_busy);
            if (_shown.Length == 0)
            {
                _wall = null;
                RemoveRow("wall", _body);
                var hint = _view == CalendarFilter.Pending
                    ? "点击「更新剧集」查看最近入库的分集"
                    : "可切换到「全部待看」，或点击「更新剧集」补充本机没有的记录";
                _body.Children.Add(Hint(PlayerIcons.History, "暂无符合条件的剧集", hint, 72));
                return;
            }
            _wall ??= NewWall(_body, "wall", MediaCardShape.Landscape);
            var shown = _shown;
            _wall.Show(shown.Length, i => Card(shown[i]), i => Key(shown[i]));
        }

        private static string Key(CalendarEpisode row) => $"{row.Show.Key}/{row.Code}";
        private static string Day(DateOnly? day) => day?.ToString("yyyy-MM-dd") ?? "待定";

        private MediaCard Card(CalendarEpisode row)
        {
            var copy = _view == CalendarFilter.Added
                ? row.Copies.First(c => c.Added?.DayNumber - _week.DayNumber is >= 0 and < 7)
                : row.Copies.FirstOrDefault();
            var target = copy is null ? new ServerItem(row.Show.Server, row.Show.Parent!) : new ServerItem(copy.Show.Server, copy.Item);
            var status = row.State(DateOnly.FromDateTime(DateTime.Today));
            var source = copy is null ? $"TMDB 排期 · {row.Show.Label}" : copy.Show.Label + (row.Copies.Length > 1 ? $" 等 {row.Copies.Length} 个来源" : "");
            void Open()
            {
                if (row.Copies.Length < 2 || _wall?.AtKey(Key(row)) is not { } anchor) { shell.OpenOn(target); return; }
                OpenMenu(row.Title, () => row.Copies.Select(c => PlayerMenuItem.Option(
                    $"{c.Show.Label} · 入库 {Day(c.Added)} · {(c.Item.UserData?.Played == true ? "已看" : "待看")}",
                    false, () => shell.OpenOn(new ServerItem(c.Show.Server, c.Item)))).ToArray(), anchor, width: 520);
            }
            return new MediaCard(Key(row), row.Title, Open)
            {
                Tag = status, Caption = source,
                Subtitle = "播出 " + Day(row.Air) + (copy is null ? "" : $" · 入库 {Day(copy.Added)}"),
                Picture = () => shell.WideArt(target),
                Play = copy is null || row.Disputed ? null : () => shell.PlayOn(target),
            };
        }

        private async Task Mark()
        {
            if (_busy) return;
            var plan = _plan;
            if (plan.Length == 0) return;
            var batch = plan.Take(50).ToArray();
            var prompt = (plan.Length > batch.Length ? $"共 {plan.Length} 条，本次只处理以下 {batch.Length} 条。\n\n" : "") +
                string.Join("\n", batch.Select(c => $"{c.Show.Name} · S{c.Item.SeasonNumber:00}E{c.Item.EpisodeNumber:00} · {c.Item.Name} · {c.Show.Label}"));
            if (!await Ask("确认标记已看", prompt, "标记已看", PlayerIcons.Check) || !shell.Showing(this)) return;
            SetBusy(true);
            try
            {
                var count = await shell.Engine.MarkCalendar(batch, _stop.Token);
                if (shell.Showing(this)) shell.SayOnHome($"已标记 {count} 条" + (count == batch.Length ? "" : $"，{batch.Length - count} 条未确认，请更新剧集"));
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (shell.Showing(this)) shell.SayOnHome("部分状态未确认，请更新剧集。" + EngineTrialSession.Describe(e));
            }
            finally
            {
                if (shell.Showing(this))
                {
                    SetBusy(false);
                    await Read(false);
                }
            }
        }
    }
}
#endif
