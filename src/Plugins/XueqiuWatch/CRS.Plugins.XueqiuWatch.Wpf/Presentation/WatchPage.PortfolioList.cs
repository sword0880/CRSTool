using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;

namespace CRS.Plugins.XueqiuWatch.Wpf;

public partial class WatchPage
{
    private sealed record PortfolioRow(PortfolioHeader Header)
    {
        public string Title => (Header.Pinned ? "★ " : "") + (Header.Name.Length == 0 ? Header.Symbol : Header.Name);
        public string Subtitle => (string.IsNullOrEmpty(Header.Group) ? "" : Header.Group + "  ·  ") + Header.Symbol + "  ·  " + (Header.Manager.Length > 0 ? Header.Manager : "等待核对主理人");
        public string Badge => Header.Unread > 0 ? $"{Header.Unread} 未读" : "";
        public string Status => (Header.Queued ? "等待同步" : Header.Issue != null ? "同步异常" : Header.State)
            + (Header.Latest is { } time ? $"  ·  调仓 {time:MM-dd HH:mm}" : "");
    }

    private PortfolioHeader? selectedPortfolio;
    private PortfolioSnapshot? snapshot;
    private readonly List<PortfolioEvent> timeline = [];
    private string? nextEvent;
    private int portfolioOffset;
    private bool rebuilding;
    private bool detailOpen;
    private bool portfolioPaneOpen = true;
    private string? preferred;
    private string filterText = "";

    private void PortfolioResized(object sender, SizeChangedEventArgs e)
    {
        // 从双栏收窄时保留当前组合，避免单栏列表选中项无法再次点击。
        if (e.PreviousSize.Width >= 760 && e.NewSize.Width < 760 && selectedPortfolio != null) detailOpen = true;
        if (e.NewSize.Width >= 760 && !rebuilding && selectedPortfolio != null && PortfolioList.SelectedIndex < 0)
        {
            rebuilding = true;
            PortfolioList.SelectedItem = PortfolioList.Items.OfType<PortfolioRow>()
                .FirstOrDefault(x => x.Header.Symbol == selectedPortfolio.Symbol);
            rebuilding = false;
        }
        LayoutPortfolio();
    }

    private void TogglePortfolios(object sender, RoutedEventArgs e)
    {
        portfolioPaneOpen = !portfolioPaneOpen;
        LayoutPortfolio();
        if (portfolioPaneOpen) PortfolioSearch.Focus();
    }

    private void LayoutPortfolio()
    {
        if (PortfolioMaster == null || PortfolioPane == null) return;
        var narrow = PortfolioView.ActualWidth < 760;
        var showDetail = narrow && detailOpen && selectedPortfolio != null;
        PortfolioMaster.Visibility = showDetail ? Visibility.Collapsed : Visibility.Visible;
        PortfolioPane.Visibility = !narrow || showDetail ? Visibility.Visible : Visibility.Collapsed;
        PortfolioBack.Visibility = showDetail ? Visibility.Visible : Visibility.Collapsed;
        // 单栏继续使用“返回组合列表”，不改变双栏的展开偏好。
        var expanded = narrow || portfolioPaneOpen;
        TogglePortfoliosButton.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        PortfolioCount.Visibility = PortfolioPaneContent.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        UpdatePaneToggle(TogglePortfoliosButton, expanded, "组合清单");
        PortfolioColumn.Width = new(narrow ? 0 : expanded ? Math.Clamp(PortfolioView.ActualWidth * .29, 280, 370) : CollapsedPaneWidth);
        Grid.SetColumnSpan(PortfolioMaster, narrow ? 2 : 1);
        PortfolioPane.Margin = new Thickness(narrow ? 0 : 12, 0, 0, 0);
    }

    private void ReturnToPortfolios(object sender, RoutedEventArgs e)
    {
        detailOpen = false;
        rebuilding = true;
        PortfolioList.SelectedIndex = -1;
        rebuilding = false;
        LayoutPortfolio();
    }

    private async void RefreshPortfolio(object sender, RoutedEventArgs e) => await RunAsync(RefreshPortfolioWorkspaceAsync);

    private void OpenPortfolioCoverage(object sender, RoutedEventArgs e)
    {
        var dialog = new LeadCoverageDetails(Window.GetWindow(this), client, lifetime, portfolios: true);
        dialog.ShowDialog();
        if (dialog.PortfolioSnapshot is { } data) UpdatePortfolioCoverage(data);
        else PortfolioCoverage.Update("状态暂不可用，请打开采集监控查看");
    }

    private void UpdatePortfolioCoverage(PortfolioMonitor data)
    {
        var errors = data.Rows.Count(row => row.State == PortfolioState.Abnormal);
        var summary = data.LastSucceeded is { } time ? $"最近成功 {PortfolioMonitorRow.Time(time)}" : "暂无成功记录";
        summary += $" · 组合 {data.Rows.Length} 个 · 异常 {errors} 个";
        if (data.RestrictedUntil is { } until) summary += $" · 接口暂停至 {PortfolioMonitorRow.Time(until)}";
        PortfolioCoverage.Update(summary, errors > 0 || data.RestrictedUntil != null, data.Active > 0 && data.Normal == data.Active);
    }

    private async Task RefreshPortfolioCoverageAsync(PortfolioPage result)
    {
        // 搜索和分组会缩小汇总范围，补读失败时仍保留已加载的组合清单。
        if (filterText.Length > 0 || PortfolioGroup.SelectedIndex > 0)
        {
            try { result = await client.PortfoliosAsync(new(""), lifetime); }
            catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or
                InvalidOperationException or JsonException or BackgroundServiceException or UnauthorizedAccessException)
            {
                PortfolioCoverage.Update("状态暂不可用，请打开采集监控查看");
                return;
            }
        }
        // 仅在有完整名单时计算最近成功和正常覆盖情况。多页名单在打开监控时再读取全部明细。
        if (result.Items.Length == result.All && result.Items.All(h => h.State != "已归档"))
        {
            UpdatePortfolioCoverage(new(result.Items.Select(h => new PortfolioMonitorRow(h)).ToArray(),
                WatchProtocol.BeijingNow, result.RestrictedUntil));
            return;
        }
        var summary = $"组合 {result.All} 个 · 暂停 {result.Paused} 个 · 异常 {result.Errors} 个";
        if (result.RestrictedUntil is { } until) summary += $" · 接口暂停至 {PortfolioMonitorRow.Time(until)}";
        PortfolioCoverage.Update(summary, result.Errors > 0 || result.RestrictedUntil != null);
    }

    private async Task RefreshPortfolioWorkspaceAsync()
    {
        ListFeedback.Text = "";
        PortfolioCoverage.Update("状态暂不可用，请打开采集监控查看");
        var previous = preferred ?? selectedPortfolio?.Symbol;
        preferred = null;
        ResetPortfolioPane();
        rebuilding = true;
        try
        {
            PortfolioList.ItemsSource = null;
            var condition = PortfolioFilter.SelectedItem as string;
            var group = PortfolioGroup.SelectedItem as string;
            var query = new PortfolioCommand("", Offset: portfolioOffset, Search: filterText, Filter: condition,
                Group: group switch { null or "全部分组" => null, "未分组" => "", _ => group });
            var result = await client.PortfoliosAsync(query, lifetime);
            if (portfolioOffset > 0 && result.Items.Length == 0)
            {
                portfolioOffset = 0;
                result = await client.PortfoliosAsync(query with { Offset = 0 }, lifetime);
            }
            PortfolioGroup.ItemsSource = new[] { "全部分组", "未分组" }.Concat(result.Groups ?? []).ToArray();
            PortfolioGroup.SelectedItem = group;
            if (PortfolioGroup.SelectedIndex < 0)
            {
                PortfolioGroup.SelectedIndex = 0;
                if (query.Group != null)
                {
                    portfolioOffset = 0;
                    result = await client.PortfoliosAsync(query with { Group = null, Offset = 0 }, lifetime);
                }
            }
            await RefreshPortfolioCoverageAsync(result);
            var rows = result.Items.Select(x => new PortfolioRow(x)).ToArray();
            PortfolioCount.Text = filterText.Length > 0 || condition != "全部"
                ? $"匹配 {result.Total} 个组合"
                : $"我的组合 {result.All}   ·   未读 {result.New}   ·   异常 {result.Errors}";
            PortfolioList.ItemsSource = rows;
            PortfolioPaging.Visibility = result.Total > 30 ? Visibility.Visible : Visibility.Collapsed;
            EarlierPortfolio.IsEnabled = portfolioOffset > 0;
            LaterPortfolio.IsEnabled = portfolioOffset + rows.Length < result.Total;
            PortfolioPager.Text = $"{portfolioOffset / 30 + 1} / {Math.Max(1, (result.Total + 29) / 30)}";
            if (result.RestrictedUntil is { } until) ListFeedback.Text = $"组合访问暂停至 {until:MM-dd HH:mm:ss}。仍可浏览已保存的内容。";
            if (result.All == 0 && filterText.Length == 0 && condition == "全部" && PortfolioGroup.SelectedIndex == 0)
                ListFeedback.Text = "尚无组合，请点击右上角齿轮，在「组合管理」添加或导入组合。";
            if (rows.Length == 0 && (condition != "全部" || filterText.Length > 0 || PortfolioGroup.SelectedIndex > 0)) ListFeedback.Text = "没有匹配的组合，请切换筛选条件或清空搜索。";
            var chosen = rows.FirstOrDefault(x => x.Header.Symbol == previous) ?? rows.FirstOrDefault();
            if (PortfolioView.ActualWidth >= 760 || detailOpen) PortfolioList.SelectedItem = chosen;
            if (chosen != null && PortfolioList.SelectedItem != null)
            {
                PortfolioList.ScrollIntoView(chosen);
                await ShowPortfolioAsync(chosen.Header);
            }
        }
        finally { rebuilding = false; LayoutPortfolio(); }
    }

    private void ResetPortfolioPane()
    {
        selectedPortfolio = null;
        timeline.Clear();
        snapshot = null;
        nextEvent = null;
        PortfolioBody.Children.Clear();
        PortfolioActions.Children.Clear();
        PortfolioTabs.Visibility = Visibility.Collapsed;
        PortfolioName.Text = "选择组合";
        PortfolioByline.Text = "支持雪球组合代码与链接。可搜索组合、主理人或持仓证券。";
        PortfolioNote.Text = "";
    }

    private async Task ShowPortfolioAsync(PortfolioHeader header)
    {
        ResetPortfolioPane();
        var cursor = AsOfDate.SelectedDate is { } date
            ? $"{new DateTimeOffset(DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified), TimeSpan.FromHours(8)).AddDays(1).ToUnixTimeMilliseconds()}:"
            : null;
        var page = await client.PortfoliosAsync(new(header.Symbol, "detail", header.Revision), lifetime);
        var events = cursor == null ? page : await client.PortfoliosAsync(new(header.Symbol, "detail", header.Revision, Cursor: cursor), lifetime);
        selectedPortfolio = page.Items.Single();
        snapshot = page.Snapshot;
        timeline.AddRange(events.Events ?? []);
        nextEvent = events.Next;
        originEvent = page.Events?.FirstOrDefault(x => x.Id == snapshot?.Source);
        PortfolioName.Text = header.Name.Length == 0 ? header.Symbol : header.Name;
        PortfolioByline.Text = $"{header.Symbol}   ·   {header.Manager}   ·   {header.State}   ·   最近同步 {Moment(header.Synced)}";
        PortfolioNote.Text = header.Issue ?? (header.Queued ? "已排队，请稍后刷新列表。" :
            header.State == "预览" ? "请核对名称与主理人，确认跟踪后才会自动同步。" :
            header.State == "已暂停" ? "同步已暂停，以下为最后保存的数据。" : "");
        PortfolioTabs.Visibility = Visibility.Visible;
        void Action(string caption, string action, bool primary = false)
        {
            var button = PortfolioButton(caption, primary);
            button.Click += async (_, _) => await RunAsync(() => ChangePortfolioAsync(header, action));
            PortfolioActions.Children.Add(button);
        }
        if (header.State == "预览") Action("确认跟踪", "follow", true);
        if (header.State == "已归档") Action("恢复跟踪", "follow", true);
        if (header.State == "已暂停") Action("恢复同步", "resume", true);
        if (header.State is "跟踪中" or "待预览" or "预览" && !header.Queued) Action("立即同步", "refresh");
        if (header.Unread > 0) Action("标为已读", "read");
        if (header.State != "已归档") Action(header.Pinned ? "取消置顶" : "置顶", "pin");
        if (header.State == "跟踪中")
        {
            if (!header.Queued && header.History?.Complete != true && !header.Backfilling) Action("补采历史", "backfill");
            Action("暂停", "pause");
        }
        if (header.State is "跟踪中" or "已暂停") Action("归档", "archive");
        else Action(header.State == "已归档" ? "永久删除" : "移除预览", "delete");
        if (page.AuthorAccount is { } account && AuthorFilter.Items.OfType<Author>().FirstOrDefault(a => a.Account == account) is { } author)
        {
            var button = PortfolioButton("查看主理人观点");
            button.Click += (_, _) =>
            {
                ViewTabs.SelectedIndex = 0;
                AuthorFilter.SelectedItem = author;
            };
            PortfolioActions.Children.Add(button);
        }
        RenderPortfolio();
    }

    private PortfolioEvent? originEvent;

    private async void AsOfChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loaded || rebuilding || selectedPortfolio is not { } header) return;
        PortfolioTabs.SelectedIndex = 0;
        await RunAsync(() => ShowPortfolioAsync(header));
    }

    private void ReturnToLatest(object sender, RoutedEventArgs e)
    {
        PortfolioTabs.SelectedIndex = 0;
        AsOfDate.SelectedDate = null;
        PortfolioScroll.ScrollToTop();
    }

    private async void SelectPortfolio(object sender, SelectionChangedEventArgs e)
    {
        if (rebuilding || PortfolioList.SelectedItem is not PortfolioRow row) return;
        detailOpen = true;
        await RunAsync(async () => { await ShowPortfolioAsync(row.Header); LayoutPortfolio(); });
    }

    private async void PortfolioFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loaded && !rebuilding) await RunAsync(SearchPortfolioAsync);
    }
    private async void SearchPortfolio(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Escape) PortfolioSearch.Clear();
        await RunAsync(SearchPortfolioAsync);
    }
    private async void ClearPortfolioSearch(object sender, RoutedEventArgs e)
    {
        PortfolioSearch.Clear();
        await RunAsync(SearchPortfolioAsync);
    }
    private async void ApplyPortfolioFilter(object sender, RoutedEventArgs e) => await RunAsync(SearchPortfolioAsync);
    private Task SearchPortfolioAsync()
    {
        portfolioOffset = 0;
        filterText = PortfolioSearch.Text.Trim();
        return RefreshPortfolioWorkspaceAsync();
    }
    private async void PagePortfolio(object sender, RoutedEventArgs e)
    {
        portfolioOffset += sender == LaterPortfolio ? 30 : -30;
        await RunAsync(RefreshPortfolioWorkspaceAsync);
    }
    private async Task ChangePortfolioAsync(PortfolioHeader header, string action)
    {
        if (action == "delete" && MessageBox.Show(Window.GetWindow(this), $"删除本地 {header.Symbol} 及其所有历史？无法撤销。", "删除组合",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var reply = await client.PortfoliosAsync(new(header.Symbol, action, header.Revision), lifetime);
        if (action is "follow" or "delete" or "archive")
        {
            rebuilding = true;
            PortfolioFilter.SelectedIndex = 0;
            rebuilding = false;
            PortfolioSearch.Text = filterText = "";
            portfolioOffset = 0;
        }
        await FinishPortfolioAction(reply.Items.FirstOrDefault(), reply.RestrictedUntil);
    }

    private async Task FinishPortfolioAction(PortfolioHeader? item, DateTimeOffset? pause)
    {
        preferred = item?.Symbol;
        if (item?.Queued == true && pause == null)
        {
            ListFeedback.Text = "已提交，正在等待后台同步…";
            await client.RequestPortfolioSyncAsync(lifetime);
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(850, lifetime);
                var list = await client.PortfoliosAsync(new("", Search: item.Symbol), lifetime);
                if (list.Items.FirstOrDefault(x => x.Symbol == item.Symbol)?.Queued != true) break;
            }
        }
        await RefreshPortfolioWorkspaceAsync();
    }
}
