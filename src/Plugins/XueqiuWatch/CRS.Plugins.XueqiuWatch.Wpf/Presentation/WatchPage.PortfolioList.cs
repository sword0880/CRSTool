using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

public partial class WatchPage
{
    private sealed record PortfolioRow(PortfolioHeader Header)
    {
        public string Title => (Header.Pinned ? "★ " : "") + (Header.Name.Length == 0 ? Header.Symbol : Header.Name);
        public string Subtitle => Header.Symbol + "  ·  " + (Header.Manager.Length > 0 ? Header.Manager : "等待核对主理人");
        public string Badge => Header.Unread > 0 ? $"{Header.Unread} 未读" : "";
        public string Status => (Header.Queued ? "等待同步" : Header.Issue != null ? "同步异常" : Header.State)
            + (Header.Latest is { } time ? $"  ·  调仓 {time:MM-dd HH:mm}" : "");
    }

    private sealed class AddDialog : WatchEditor
    {
        internal string Symbol { get; private set; } = "";
        internal AddDialog(Window? owner) : base(owner, "添加组合", 460)
        {
            var box = new TextBox { MaxLength = 512, MinHeight = 34 };
            Fields.Children.Add(new TextBlock { Text = "输入组合代码或雪球链接。先读取预览，确认主理人后再开始跟踪。", TextWrapping = TextWrapping.Wrap });
            Field("例如 ZH162137 或 https://xueqiu.com/P/ZH162137", box);
            var accept = Action("读取预览", () =>
            {
                try { Symbol = PortfolioCommand.Normalize(box.Text); DialogResult = true; }
                catch (ArgumentException e) { ErrorText.Text = e.Message; }
            });
            accept.IsDefault = true;
            var close = Action("取消", Close);
            close.IsCancel = true;
            Finish(accept, close);
            Loaded += (_, _) => box.Focus();
        }
    }

    private PortfolioHeader? selectedPortfolio;
    private PortfolioSnapshot? snapshot;
    private readonly List<PortfolioEvent> timeline = [];
    private string? nextEvent;
    private int portfolioOffset;
    private bool rebuilding;
    private bool detailOpen;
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

    private void LayoutPortfolio()
    {
        if (PortfolioMaster == null || PortfolioPane == null) return;
        var narrow = PortfolioView.ActualWidth < 760;
        var showDetail = narrow && detailOpen && selectedPortfolio != null;
        PortfolioMaster.Visibility = showDetail ? Visibility.Collapsed : Visibility.Visible;
        PortfolioPane.Visibility = !narrow || showDetail ? Visibility.Visible : Visibility.Collapsed;
        PortfolioBack.Visibility = showDetail ? Visibility.Visible : Visibility.Collapsed;
        PortfolioColumn.Width = narrow ? new GridLength(0) : new GridLength(Math.Clamp(PortfolioView.ActualWidth * .29, 280, 370));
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

    private async void ToggleDiagnostics(object sender, RoutedEventArgs e)
    {
        var open = Workspace.IsVisible;
        Workspace.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        PortfolioDiagnostic.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticToggle.Content = open ? "返回组合" : "接口诊断";
        await RunAsync(RefreshPortfolioWorkspaceAsync);
    }

    private async Task RefreshPortfolioWorkspaceAsync()
    {
        ListFeedback.Text = "";
        if (PortfolioDiagnostic.Visibility == Visibility.Visible)
        {
            await RefreshPortfolioAsync();
            return;
        }
        var previous = preferred ?? selectedPortfolio?.Symbol;
        preferred = null;
        ResetPortfolioPane();
        rebuilding = true;
        try
        {
            PortfolioList.ItemsSource = null;
            var condition = PortfolioFilter.SelectedItem as string;
            var query = new PortfolioCommand("", Offset: portfolioOffset, Search: filterText, Filter: condition);
            var result = await client.PortfoliosAsync(query, lifetime);
            if (portfolioOffset > 0 && result.Items.Length == 0)
            {
                portfolioOffset = 0;
                result = await client.PortfoliosAsync(query with { Offset = 0 }, lifetime);
            }
            var rows = result.Items.Select(x => new PortfolioRow(x)).ToArray();
            PortfolioCount.Text = $"我的组合 {result.All}   ·   未读 {result.New}   ·   异常 {result.Errors}";
            PortfolioList.ItemsSource = rows;
            PortfolioPaging.Visibility = result.Total > 30 ? Visibility.Visible : Visibility.Collapsed;
            EarlierPortfolio.IsEnabled = portfolioOffset > 0;
            LaterPortfolio.IsEnabled = portfolioOffset + rows.Length < result.Total;
            PortfolioPager.Text = $"{portfolioOffset / 30 + 1} / {Math.Max(1, (result.Total + 29) / 30)}";
            if (result.RestrictedUntil is { } until) ListFeedback.Text = $"组合访问暂停至 {until:MM-dd HH:mm:ss}。仍可浏览已保存的内容。";
            if (result.All == 0 && filterText.Length == 0 && condition == "全部")
                ListFeedback.Text = "尚无组合，点击“添加组合”即可预览雪球组合。";
            if (rows.Length == 0 && (condition != "全部" || filterText.Length > 0)) ListFeedback.Text = "没有匹配的组合，请切换筛选条件或清空搜索。";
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
        PortfolioName.Text = "选择或添加组合";
        PortfolioByline.Text = "支持雪球组合代码与链接。可搜索组合、主理人或持仓证券。";
        PortfolioNote.Text = "";
    }

    private async Task ShowPortfolioAsync(PortfolioHeader header)
    {
        ResetPortfolioPane();
        var page = await client.PortfoliosAsync(new(header.Symbol, "detail", header.Revision), lifetime);
        selectedPortfolio = page.Items.Single();
        snapshot = page.Snapshot;
        timeline.AddRange(page.Events ?? []);
        nextEvent = page.Next;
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
            if (!header.Queued && header.Coverage?.Contains("已到分页终点") != true) Action("补采历史", "backfill");
            Action("暂停", "pause");
        }
        if (header.State is "跟踪中" or "已暂停") Action("归档", "archive");
        else Action(header.State == "已归档" ? "永久删除" : "移除预览", "delete");
        RenderPortfolio();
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
        if (e.Key == Key.Enter) { e.Handled = true; await RunAsync(SearchPortfolioAsync); }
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
    private async void AddPortfolio(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var dialog = new AddDialog(Window.GetWindow(this));
        if (dialog.ShowDialog() != true) return;
        var preview = await client.PortfoliosAsync(new(dialog.Symbol, "preview"), lifetime);
        var header = preview.Items.Single();
        rebuilding = true;
        PortfolioFilter.SelectedIndex = header.State == "已归档" ? 4 : 0;
        rebuilding = false;
        Workspace.Visibility = Visibility.Visible;
        PortfolioDiagnostic.Visibility = Visibility.Collapsed;
        DiagnosticToggle.Content = "接口诊断";
        PortfolioSearch.Text = filterText = header.Symbol;
        portfolioOffset = 0;
        detailOpen = true;
        await FinishPortfolioAction(header, preview.RestrictedUntil);
    });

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
