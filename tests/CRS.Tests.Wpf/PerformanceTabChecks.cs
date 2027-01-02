using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views.Pages;
using CRS.DesktopClient.Views.Pages.Performance;

internal static class PerformanceTabChecks
{
    internal static async Task RunAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var shell = new ShellViewModel(new FakeUseCases(), new SilentInteraction());
        var model = shell.Performance;
        var page = new PerformancePage(shell);
        var window = new Window { Width = 852, Height = 540, Content = page, Opacity = 0,
            ShowInTaskbar = false, ShowActivated = false };
        page.Background = (Brush)window.FindResource("BrandCanvasBrush");
        window.Show();
        async Task Settle() => await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
        await Settle();
        var tabs = WatchEditorChecks.Elements<TabControl>(page).First();
        var date = new DateOnly(2026, 12, 31);
        const decimal amount = -12345678901234.56m;
        const string alias = "模拟账户 · 需要完整显示名称的合成样本";
        model.AccountOverview = [new("合成券商", alias, date, "USD", amount, 0),
            new("合成券商", "资料不足", null, null, null, null)];
        model.UpdateAnnualAssets([new(2026, date, false, [new("FUTU", 150000, [new("USD", 23000)], 1, 1, false)], 150000)], 2026);
        for (int i = 0; i < 100; i++)
        {
            string key = $"demo-{i:000}-" + new string('a', 40);
            model.Exposure.Add(new(alias, date, "证券", "USD", amount, null, key, "12", "合成证券", "模拟"));
            model.History.Add(new(key, DateTimeOffset.UnixEpoch, date.AddMonths(-1), date, "CNY", alias, "demo"));
            model.Issues.Add(new("MissingFx", alias, key, "12", "报告币种的换算资料缺失，当前没有可复核的汇率。", "核对原始报表和独立来源。"));
            model.Events.Add(new(key, alias, "2026-12-31", "转出", amount, "USD", key, "12", "模拟"));
        }
        foreach (var tab in tabs.Items.OfType<TabItem>().Skip(1))
        {
            tabs.SelectedItem = tab;
            await Settle();
            var view = (UserControl)tab.Content;
            string route = view.GetType().Name;
            if (view is PerformanceAccountsView)
            {
                if (((TextBlock)view.FindName("LatestAssetValue")).Text != "¥ ••••••")
                    throw new Exception("净资产未默认遮罩");
                ((Expander)view.FindName("AccountDetailsPanel")).IsExpanded = true;
            }
            if (view is PerformanceChartsView)
            {
                var curves = WatchEditorChecks.Elements<TabControl>(view).Single();
                curves.SelectedIndex = 1;
                await Settle();
                if (!WatchEditorChecks.Elements<TextBlock>(view).Any(t => t.IsVisible && t.Text == "暂无对比曲线"))
                    throw new Exception("对比曲线缺少空态");
            }
            if (view is PerformanceManualEntryView)
            {
                foreach (var expander in WatchEditorChecks.Elements<Expander>(view)) expander.IsExpanded = true;
                await Settle();
                var scroll = (ScrollViewer)view.Content;
                scroll.ScrollToBottom();
            }
            await Settle();
            await WorkspaceWindowChecks.CheckCompactDpiAsync(window, directory, route, () =>
            {
                if (!view.IsVisible || view.ActualHeight < 200) throw new Exception(route + " 内容不可见");
                var refresh = WatchEditorChecks.Elements<Button>(page).Single(b => b.IsVisible && ReferenceEquals(b.Command, model.RefreshCommand));
                if (refresh.ActualWidth < 31 || refresh.ActualHeight < 31 || refresh.ToolTip == null ||
                    AutomationProperties.GetName(refresh) != "刷新资料" || refresh.Content is not Wpf.Ui.Controls.SymbolIcon ||
                    refresh.IsEnabled != model.RefreshCommand.CanExecute(null))
                    throw new Exception("刷新图标、名称或命令异常");
                foreach (var grid in WatchEditorChecks.Elements<DataGrid>(view).Where(g => g.IsVisible))
                {
                    if (!grid.IsReadOnly) throw new Exception("只读表格变为可写");
                    if (view is PerformanceAccountsView) continue;
                    if (grid.Items.Count != 100 || grid.ActualHeight < 75 || !grid.EnableRowVirtualization ||
                        !grid.Columns[0].IsFrozen || grid.ItemContainerGenerator.ContainerFromIndex(99) != null)
                        throw new Exception($"{route} 行高、冻结或虚拟化异常 {grid.ActualHeight} / {grid.FrozenColumnCount} / {grid.Items.Count}");
                    if (grid.Columns[3].Header as string != "原币金额") continue;
                    var cell = (TextBlock)grid.Columns[3].GetCellContent(grid.Items[0]);
                    var measure = new TextBlock { FontFamily = cell.FontFamily, FontSize = cell.FontSize, Text = cell.Text };
                    measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    if (cell.TextAlignment != TextAlignment.Right || cell.Text != "-12,345,678,901,234.56" ||
                        cell.ActualWidth + 1 < measure.DesiredSize.Width ||
                        cell.TranslatePoint(new Point(), grid).X + cell.ActualWidth > grid.ActualWidth)
                        throw new Exception("原币负金额被截断");
                    if (view is PerformanceExposureView && ((TextBlock)grid.Columns[4].GetCellContent(grid.Items[0])).Text != "不可计算")
                        throw new Exception("报告币缺失值显示错误");
                }
            });
            if (view is PerformanceAccountsView)
            {
                ((ScrollViewer)view.Content).ScrollToBottom();
                await Settle();
                WorkspaceWindowChecks.Capture(window, Path.Combine(directory, "account-details.png"));
            }
            if (view is PerformanceFlowsView or PerformanceManualEntryView)
            {
                var scroller = WatchEditorChecks.Elements<ScrollViewer>(view).Single();
                scroller.ScrollToBottom();
                await Settle();
                var last = WatchEditorChecks.Elements<Button>(scroller).Last();
                var y = last.TranslatePoint(new Point(), scroller).Y;
                if (y < 0 || y + last.ActualHeight > scroller.ActualHeight + 1) throw new Exception(route + " 末项不可达");
                if (WatchEditorChecks.Elements<TextBox>(view).Any(t => string.IsNullOrEmpty(AutomationProperties.GetName(t))))
                    throw new Exception(route + " 输入项缺少名称");
            }
            if (view is PerformanceHistoryView or PerformanceExposureView or PerformanceFlowsView)
            {
                foreach (var grid in WatchEditorChecks.Elements<DataGrid>(view))
                {
                    grid.ScrollIntoView(grid.Items[^1], grid.Columns[^1]);
                    await Settle();
                    var id = (TextBlock)grid.Columns[0].GetCellContent(grid.Items[^1]);
                    if (id.TranslatePoint(new Point(), grid).X > 15 || !Equals(id.ToolTip, id.Text) ||
                        grid.Columns[^1].GetCellContent(grid.Items[^1]) is not TextBlock { IsVisible: true })
                        throw new Exception("滚动后缺少身份或末列");
                }
                WorkspaceWindowChecks.Capture(window, Path.Combine(directory, route + "-end.png"));
            }
            window.Width = 1120;
            window.Height = 680;
            await Settle();
            WorkspaceWindowChecks.Capture(window, Path.Combine(directory, route + "-normal.png"));
            window.Width = 852;
            window.Height = 540;
            await Settle();
        }
        model.ClearForLock();
        if (model.History.Count + model.Exposure.Count + model.Events.Count + model.Issues.Count != 0)
            throw new Exception("锁定未清除绩效明细");
        window.Close();
    }
}
