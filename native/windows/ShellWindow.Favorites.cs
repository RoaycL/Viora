#if DEBUG
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Viora.WinUI;

internal sealed partial class ShellWindow
{
    private CancellationTokenSource? _favoriteStop;
    private GridView? _favorites;
    private ContentDialog? _favoriteDetail;

    private void ShowFavorites(string endpoint)
    {
        var refresh = new Button { Content = "刷新收藏", FontFamily = BodyFont };
        var notice = new TextBlock { FontFamily = BodyFont, Foreground = Secondary, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
        var grid = new GridView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true };
        bool loading = false;
        int generation = 0;
        bool Current() => !_exiting && _selected == ShellPage.Favorites && ReferenceEquals(_favorites, grid);
        AutomationProperties.SetName(grid, "收藏 · 模拟 Emby（只读）");
        grid.ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue || args.Item is not ProviderDiscovery.FavoriteItem item ||
                args.ItemContainer is not GridViewItem container) return;
            var card = FavoriteCard(item, ShellLayout.Scale(_root.ActualWidth));
            var action = new Button { Content = card, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                Background = Neutral, HorizontalContentAlignment = HorizontalAlignment.Left };
            var label = $"{AutomationProperties.GetName(card)}，查看测试收藏详情";
            AutomationProperties.SetName(action, label);
            AutomationProperties.SetName(container, label);
            action.Click += async (_, _) => await ActivateAsync(item, container, action);
            container.Content = action;
            args.Handled = true;
        };
        grid.ItemClick += async (_, args) =>
        {
            if (args.ClickedItem is ProviderDiscovery.FavoriteItem item &&
                grid.ContainerFromItem(item) is GridViewItem { Content: Button action } container)
                await ActivateAsync(item, container, action);
        };
        _pageFocus = refresh;
        _view.Children.Add(refresh);
        _view.Children.Add(notice);
        _view.Children.Add(grid);
        _favorites = grid;

        async Task ActivateAsync(ProviderDiscovery.FavoriteItem item, GridViewItem container, Button action)
        {
            int clickedGeneration = generation;
            bool Live() => Current() && clickedGeneration == generation && !loading &&
                ResumeEndpoint() == endpoint && action.IsLoaded && action.IsEnabled &&
                ReferenceEquals(container.Content, action) && ReferenceEquals(grid.ItemFromContainer(container), item);
            if (_draftDialogOpen || _favoriteDetail is not null || !Live() || grid.XamlRoot is not { } root) return;

            // This is a view of the already-bound test row, not a playback or provider capability.
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = item.Name, FontFamily = BodyFont, Tag = item,
                Content = new TextBlock
                {
                    Text = $"{FavoriteCaption(item)}\n只读测试收藏，不会播放或修改服务器数据。",
                    FontFamily = BodyFont, TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = "返回", DefaultButton = ContentDialogButton.Close,
            };
            AutomationProperties.SetAutomationId(dialog, "FixtureFavoriteDetails");
            _favoriteDetail = dialog;
            _draftDialogOpen = true;
            try { await dialog.ShowAsync(); }
            catch (Exception error) when (error is InvalidOperationException or COMException)
            {
                if (Live()) notice.Text = "暂时无法打开测试收藏详情。";
            }
            finally
            {
                _draftDialogOpen = false;
                _favoriteDetail = null;
                if (Live())
                {
                    _lastContent = action;
                    if (!action.Focus(FocusState.Programmatic))
                    {
                        var prior = FocusManager.GetFocusedElement(root);
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (Live() && _favoriteDetail is null && ReferenceEquals(prior, FocusManager.GetFocusedElement(root)))
                                action.Focus(FocusState.Programmatic);
                        });
                    }
                }
            }
        }

        async Task LoadAsync()
        {
            int requested = ++generation;
            loading = true;
            _favoriteStop?.Cancel();
            _favoriteStop?.Dispose();
            _favoriteStop = new CancellationTokenSource();
            var cancel = _favoriteStop.Token;
            notice.Text = "加载中…";
            try
            {
                var feed = await Task.Run(() => ProviderPreview.LoadFavoritesAsync(endpoint, cancel), cancel);
                if (cancel.IsCancellationRequested || !Current() || requested != generation) return;
                if (ResumeEndpoint() != endpoint || feed.Result == ProviderDiscovery.Result.Rejected)
                    throw new UnauthorizedAccessException();
                if (feed.Items is not { } rows)
                {
                    if (feed.Result is not (ProviderDiscovery.Result.Unavailable or ProviderDiscovery.Result.TimedOut))
                        grid.ItemsSource = null;
                    notice.Text = $"暂时无法获取完整收藏（{feed.Result}）。" +
                        (grid.Items.Count > 0 ? "仍显示上次结果。" : "请稍后刷新。");
                    return;
                }
                grid.ItemsSource = rows;
                notice.Text = rows.Count == 0 ? "还没有收藏" : $"{rows.Count} 部作品 · 模拟 Emby（只读）";
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (cancel.IsCancellationRequested || !Current() || requested != generation) return;
                grid.ItemsSource = null;
                if (error is UnauthorizedAccessException) _searchCatalog = null;
                notice.Text = error is UnauthorizedAccessException ? "模拟账号已失效，请重新进入收藏。" :
                    error is InvalidDataException ? error.Message : $"无法读取收藏。 (0x{error.HResult:X8})";
            }
            finally
            {
                if (requested == generation) loading = false;
            }
        }

        refresh.Click += async (_, _) =>
        {
            if (Current() && refresh.IsLoaded && _favoriteDetail is null && _view.Children.Contains(refresh))
                await LoadAsync();
        };
        _ = LoadAsync();
    }

    private static string FavoriteCaption(ProviderDiscovery.FavoriteItem row)
    {
        var kind = row.Type == "Movie" ? "电影" : "剧集";
        return row.Year is { } year ? $"{kind} · {year}" : kind;
    }

    private static StackPanel FavoriteCard(ProviderDiscovery.FavoriteItem row, double scale)
    {
        string caption = FavoriteCaption(row);
        var card = new StackPanel { Width = 220 * scale, Margin = new Thickness(0, 0, 24 * scale, 32 * scale) };
        AutomationProperties.SetName(card, $"{row.Name}，{caption}");
        var art = new LinearGradientBrush { EndPoint = new Windows.Foundation.Point(1, 1) };
        art.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 59, 66, 102), Offset = 0 });
        art.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 26, 29, 43), Offset = 1 });
        card.Children.Add(new Border { Height = 330 * scale, Background = art,
            CornerRadius = new CornerRadius(12 * scale), Child = new SymbolIcon(Symbol.Favorite) });
        card.Children.Add(new TextBlock { Text = row.Name, FontFamily = BodyFont, Foreground = White,
            FontSize = 24 * scale, Margin = new Thickness(0, 12 * scale, 0, 4 * scale),
            TextTrimming = TextTrimming.CharacterEllipsis });
        card.Children.Add(new TextBlock { Text = caption, FontFamily = BodyFont, Foreground = Secondary,
            FontSize = 20 * scale, TextTrimming = TextTrimming.CharacterEllipsis });
        return card;
    }
}
#endif
