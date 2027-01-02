using System.IO;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CRS.DesktopClient.Views.Pages;
using CRS.DesktopClient.Views.Pages.Performance;
using LiveChartsCore.SkiaSharpView.WPF;
using CRS.DesktopClient.Charts;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views;
using CRS.Domain;
using CRS.Domain.Performance;

/// <summary>显示真实主窗体，跳过个人保险库与后台连接，使用可复核的合成数据。</summary>
internal static partial class WorkspaceWindowChecks
{
    internal static async Task RunAsync(string directory, bool checkDisplay = false, bool financePages = false)
    {
        Directory.CreateDirectory(directory);
        Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(
            ((SolidColorBrush)Application.Current.FindResource("BrandWorkspaceActionBrush")).Color,
            Wpf.Ui.Appearance.ApplicationTheme.Light);
        var palette = new CRS.DesktopClient.Styles.HighContrastPalette();
        palette.Apply(true);
        if (!Equals(palette["BrandCanvasBrush"], SystemColors.WindowBrush) ||
            !Equals(palette["BrandOnAccentBrush"], SystemColors.HighlightTextBrush))
            throw new InvalidOperationException("高对比度资源未映射到系统画刷");
        palette.Apply(false);
        if (palette.Count != 0) throw new InvalidOperationException("高对比度关闭后残留覆盖");
        palette.Apply(SystemParameters.HighContrast);
        Application.Current.Resources.MergedDictionaries.Add(palette);
        var cases = new PerformanceInteractionChecks.Cases();
        var shell = new ShellViewModel(new WorkspaceCases(), new SilentInteraction(), performance: cases);
        var window = new MainWindow(shell, startWorkspace: false, readPane:()=>null, savePane:_=>{}) { ShowActivated = false };
        if (checkDisplay) { window.Width = 1040; window.Height = 700; }
        window.Show();
        window.IsNavigationExpanded = true;
        try
        {
            foreach (var route in new[] { "fifo", "rates", "performance", "trades", "dashboard", "import", "history", "tax", "review", "reports", "ai-history" })
            {
                if (financePages && route is not ("performance" or "trades" or "dashboard")) continue;
                if (financePages && route == "dashboard")
                {
                    // 合成大额快照只供真实窗口遮罩、换行及重新隐藏检查。
                    var day = new DateOnly(2025, 12, 19);
                    cases.AccountOverviewValuations = [new("sample", "A", new DateTimeOffset(2025, 12, 19, 23, 59, 0, TimeSpan.Zero),
                        day, ValuationMoment.EndOfDay, [new("Cash", "USD", 123456789012.34m)], new("SYNTHETIC", "workspace"))];
                    cases.Data = cases.Data with { Valuations = cases.AccountOverviewValuations };
                }
                if (!window.Navigate(route)) throw new InvalidOperationException("路由不可达 " + route);
                await Task.Delay(450);
                if (route == "performance")
                {
                    shell.Performance.From = new(2025, 1, 1);
                    shell.Performance.To = new(2025, 12, 19);
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Populate(shell.Performance);
                }
                if (route == "trades")
                {
                    shell.Results.Trades = Enumerable.Range(0, 32).Select(TradeRow).ToArray();
                    shell.Results.TradesHint = "合成样例  ·  共 32 笔交易";
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    var grid = Find<DataGrid>(window) ?? throw new InvalidOperationException("交易表格未加载");
                    grid.SelectedIndex = 2;
                }
                if (route == "fifo")
                {
                    if (shell.Results.FifoTables.Count != 0 || Find<DataGrid>(window) != null)
                        throw new Exception("FIFO 空状态残留旧表格");
                    Capture(window, Path.Combine(directory, "fifo-empty.png"));
                    // 只验证结果控件的显示及交互，合成行不参与成本计算。
                    shell.Results.FifoTables.Add(new ResultTable("FIFO 明细", Enumerable.Range(1, 18)
                        .Select(i => new { 证券 = i % 2 == 0 ? "DEMO" : "SAMPLE", 批次 = i, 匹配数量 = i * 10,
                            币种 = "USD", 成本 = i * 100.25m, 收入 = i * 110.50m }).ToArray()));
                    await Settle(window);
                    var sections = Find<TabControl>(Find<FifoPage>(window)!)!;
                    var table = Find<DataGrid>(window) ?? throw new Exception($"FIFO 未从空状态切换至明细 {sections.Items.Count} {sections.SelectedIndex} {shell.Results.FifoTables.Count}");
                    table.Items.SortDescriptions.Add(new("批次", System.ComponentModel.ListSortDirection.Descending));
                    DataGridExtensions.DataGridFilterColumn.SetFilter(table.Columns[0], "DEMO");
                    await Task.Delay(DataGridExtensions.DataGridFilter.GetFilterEvaluationDelay(table));
                    await Settle(window);
                    if (table.Items.Count != 9 || !table.Items[0].Equals(shell.Results.FifoTables[0].Rows.Cast<object>().Last()))
                        throw new Exception("FIFO 筛选或排序未生效");
                    DataGridExtensions.DataGridFilterColumn.SetFilter(table.Columns[0], null);
                    await Task.Delay(DataGridExtensions.DataGridFilter.GetFilterEvaluationDelay(table));
                    await Settle(window);
                    if (table.Items.Count != 18) throw new Exception("FIFO 重置后明细缺失");
                }
                if (checkDisplay)
                {
                    await CheckDisplayAsync(window, palette, directory, route);
                    continue;
                }
                foreach (int width in new[] { 1280, 1040 })
                {
                    window.Width = width;
                    window.Height = width == 1040 ? 700 : 880;
                    await Task.Delay(350);
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    if (!window.IsVisible || PresentationSource.FromVisual(window) == null)
                        throw new InvalidOperationException("未连接实际窗口");
                    var location = (TextBlock)window.FindName("CurrentNavigationPath");
                    if (!location.IsVisible || location.IsHitTestVisible || string.IsNullOrWhiteSpace(location.Text)
                        || location.TranslatePoint(new Point(0, location.ActualHeight), window).Y > 40
                        || (route == "trades" && location.Text != "导入与记录  ›  交易记录")
                        || (route == "performance" && location.Text != "投资绩效"))
                        throw new InvalidOperationException("标题栏当前路径与导航或可用空间不符：" + route);
                    CheckTaxTable(window, route);
                    if (route == "trades")
                    {
                        var page = Find<TradesPage>(window)!;
                        var detail = (Border)page.FindName("TradeDetails");
                        if (!ReferenceEquals(detail.DataContext, shell.Results.Trades[2]) || !detail.IsVisible ||
                            detail.TranslatePoint(new(0,detail.ActualHeight),window).Y > window.ActualHeight - 28)
                            throw new InvalidOperationException("交易详情未随当前选择显示在视口内");
                    }
                    if (route == "performance")
                    {
                        var chart = Find<CartesianChart>(window);
                        if (chart is null || chart.ActualHeight < 105 || chart.Series.Count() != 2 ||
                            shell.Performance.Highlights.Count() != 4)
                            throw new InvalidOperationException($"绩效曲线或摘要未完整加载：{chart?.ActualHeight} DIP，{chart?.Series.Count()} 个序列，{shell.Performance.Highlights.Count()} 项摘要");
                    }
                    Capture(window, Path.Combine(directory, $"{route}-{width}.png"));
                }
                if (financePages)
                {
                    await CheckDisplayAsync(window, palette, directory, route);
                    await CheckFinancePageAsync(window, shell, directory, route);
                    continue;
                }
                if (route == "import")
                {
                    var page = Find<ImportPage>(window)!;
                    var panel = (Expander)page.FindName("FlexPanel");
                    var token = (PasswordBox)page.FindName("FlexToken");
                    if (panel.IsExpanded || token.IsVisible || token.Password.Length != 0 ||
                        ((Button)page.FindName("CalculateButton")).IsEnabled)
                        throw new Exception("导入初始状态或未选资料门槛异常");
                    panel.IsExpanded = true;
                    await Settle(window);
                    token.Password = "synthetic-test";
                    if (!token.IsVisible || shell.Import.Token.Length == 0 ||
                        UIElementAutomationPeer.CreatePeerForElement(token)?.IsPassword() != true)
                        throw new Exception("Flex 令牌输入没有密码语义");
                    shell.Import.Broker = "FUTU";
                    await Settle(window);
                    if (token.IsVisible || token.Password.Length != 0 || shell.Import.Token.Length != 0)
                        throw new Exception("切换券商后残留临时令牌");
                    Capture(window, Path.Combine(directory, "import-futu-1040.png"));
                    shell.Import.Broker = "IBKR";
                    await Settle(window);
                    token.Password = "synthetic-test";
                }
                if (route == "history")
                {
                    // 切换券商使旧结果失效，随后通过历史任务重新载入税务样例。
                    if (shell.Import.Token.Length != 0) throw new Exception("离开导入页后临时令牌未清空");
                    var history = Find<HistoryPage>(window)!;
                    var actions = (StackPanel)history.FindName("HistoryActions");
                    var details = (StackPanel)history.FindName("AggregationDetails");
                    var grid = (DataGrid)history.FindName("HistoryGrid");
                    if (!grid.HasItems && actions.IsVisible) throw new InvalidOperationException("空任务列表仍显示行操作");
                    await shell.History.RefreshCommand.ExecuteAsync(null);
                    await Settle(window);
                    if (!actions.IsVisible || details.IsVisible || grid.Items.Count != 8 ||
                        grid.FrozenColumnCount != 2 || !grid.CanUserSortColumns || grid.IsReadOnly)
                        throw new InvalidOperationException("导入历史操作未随任务加载更新");
                    Capture(window, Path.Combine(directory, "history-list-1040.png"));
                    var tableTop = grid.TranslatePoint(new Point(), window).Y;
                    grid.SelectedIndex = 1;
                    shell.History.SelectableRows[0].IsIncluded = true;
                    shell.History.SelectableRows[1].IsIncluded = true;
                    await Settle(window);
                    if (!details.IsVisible || shell.History.AggregationSelection.Count != 2 ||
                        Math.Abs(grid.TranslatePoint(new Point(), window).Y - tableTop) > 1 || grid.ActualHeight < 200 || !((FrameworkElement)history.FindName("PagingBar")).IsVisible)
                        throw new InvalidOperationException("年度汇总挤压任务表或分页不可见");
                    Capture(window, Path.Combine(directory, "history-group-1040.png"));
                    shell.History.ClearAggregationSelectionCommand.Execute(null);
                    await Settle(window);
                    if (details.IsVisible) throw new InvalidOperationException("清空选择后仍显示年度汇总操作");
                    grid.SelectedIndex = 0;
                    await Settle(window);
                    await shell.History.OpenCommand.ExecuteAsync(null);
                    await Settle(window);
                }
                if (route == "reports")
                {
                    var reports = Find<ReportsPage>(window)!;
                    var export = (Button)reports.FindName("CarryExportButton");
                    var cancel = (Button)reports.FindName("CancelProtectedExcel");
                    if (cancel.IsVisible || export.TranslatePoint(new Point(0, export.ActualHeight), window).Y > window.ActualHeight - 28)
                        throw new InvalidOperationException("空闲时显示取消或结转操作超出工作区");
                    var sample = await PasswordReportsInteractionChecks.CreatePendingExportShellAsync();
                    var original = reports.DataContext;
                    reports.DataContext = sample.Reports;
                    try
                    {
                        var exportTask = sample.Reports.ExportProtectedExcelCommand.ExecuteAsync(null);
                        await Settle(window);
                        var status = (TextBlock)reports.FindName("ExportStatus");
                        if (!status.IsVisible || string.IsNullOrWhiteSpace(status.Text) ||
                            status.TranslatePoint(new(0, status.ActualHeight), window).Y > window.ActualHeight - 28)
                            throw new Exception("导出反馈超出可见工作区");
                        if (!cancel.IsVisible || !cancel.IsEnabled)
                            throw new InvalidOperationException("加密导出期间无法取消");
                        Capture(window, Path.Combine(directory, "reports-busy-1040.png"));
                        var peer = UIElementAutomationPeer.CreatePeerForElement(cancel);
                        var invoke = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke);
                        invoke.Invoke();
                        await exportTask.WaitAsync(TimeSpan.FromSeconds(10));
                        await Settle(window);
                        if (cancel.IsVisible || sample.State.IsBusy)
                            throw new InvalidOperationException("取消导出后没有恢复空闲状态");
                    }
                    finally
                    {
                        sample.Reports.ExportProtectedExcelCommand.Cancel();
                        reports.DataContext = original;
                    }
                }
                if (route == "rates")
                {
                    var rates = Find<ExchangeRatesPage>(window)!;
                    var message = (TextBlock)rates.FindName("RateMessage");
                    if (!message.IsVisible || Grid.GetRow(message) != 1 || string.IsNullOrWhiteSpace(message.Text))
                        throw new InvalidOperationException("汇率表缺少读取状态");
                }
                if (route == "ai-history")
                {
                    var page = Find<CRS.DesktopClient.Views.Pages.AI.AiChatHistoryPage>(window)!;
                    var prompt = (TextBlock)page.FindName("HistoryPrompt");
                    if (!prompt.IsVisible || prompt.Text != shell.AiHistory.Status || string.IsNullOrWhiteSpace(prompt.Text)
                        || ((Control)page.FindName("HistorySearch")).IsEnabled)
                        throw new InvalidOperationException("聊天历史不可用时仍提示搜索或选择对话");
                }
                if (route == "performance")
                {
                    var workbench = Find<PerformanceWorkbenchView>(window)!;
                    var details = (System.Windows.Controls.Primitives.ToggleButton)workbench.FindName("ShowMetrics");
                    details.IsChecked = true;
                    await Task.Delay(180);
                    Capture(window, Path.Combine(directory, "metrics.png"));
                    details.IsChecked = false;
                    var netAssets = (System.Windows.Controls.Primitives.ToggleButton)workbench.FindName("ShowNav");
                    netAssets.IsChecked = true;
                    await Task.Delay(350);
                    var trend = (CartesianChart)workbench.FindName("TrendChart");
                    if (!trend.IsVisible || trend.Series.Count() != 1)
                        throw new InvalidOperationException("切换净资产后仍显示对比序列");
                    Capture(window, Path.Combine(directory, "net-assets.png"));
                    netAssets.IsChecked = false;
                    window.WindowState = WindowState.Maximized;
                    await Task.Delay(650);
                    if (!trend.IsVisible || trend.Series.Count() != 2)
                        throw new InvalidOperationException("返回净值后未恢复对比序列");
                    Capture(window, Path.Combine(directory, "performance-max.png"));
                    window.WindowState = WindowState.Normal;
                    await Task.Delay(250);
                    shell.Performance.Currency = "USD";
                    await Task.Delay(150);
                    Capture(window, Path.Combine(directory, "curve-empty.png"));
                    shell.Performance.CurveFailed = true;
                    shell.Performance.ComparisonStatus = "合成异常 · 未能取得指数报价。";
                    await Task.Delay(240);
                    Capture(window, Path.Combine(directory, "curve-error.png"));
                    shell.Performance.CurveFailed = false;
                    shell.Performance.ComparisonStatus = "刷新资料中";
                    cases.LoadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var refresh = shell.Performance.RefreshCommand.ExecuteAsync(null);
                    try
                    {
                        await Task.Delay(240);
                        if (!shell.Performance.IsOperating || shell.Performance.RefreshCommand.CanExecute(null))
                            throw new InvalidOperationException("刷新期间没有正确进入忙碌状态");
                        Capture(window, Path.Combine(directory, "curve-loading.png"));
                        shell.Performance.CancelCommand.Execute(null);
                    }
                    finally { cases.LoadGate.SetResult(); }
                    await refresh;
                    if (shell.Performance.IsOperating) throw new InvalidOperationException("取消后未恢复空闲状态");
                }
                if (route == "trades")
                {
                    shell.Results.Trades = [];
                    shell.Results.TradesHint = "当前任务没有交易明细。";
                    await Task.Delay(200);
                    if (((Border)Find<TradesPage>(window)!.FindName("TradeDetails")).IsVisible)
                        throw new InvalidOperationException("清空后仍显示旧交易");
                    Capture(window, Path.Combine(directory, "trades-empty.png"));
                }
            }
        }
        finally { window.PrepareLock(); window.Close(); }
    }

    private static async Task CheckFinancePageAsync(MainWindow window, ShellViewModel shell, string directory, string route)
    {
        if (route == "dashboard")
        {
            var page = Find<DashboardPage>(window)!;
            var figures = (ItemsControl)page.FindName("DashboardFigures");
            string VisibleText(DependencyObject node)
            {
                if (node is TextBlock { IsVisible: true } label) return label.Text;
                return string.Join(" ", Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(node))
                    .Select(i => VisibleText(VisualTreeHelper.GetChild(node, i))));
            }
            var command = shell.Performance.ToggleDashboardAmountsCommand;
            if (!VisibleText(figures).Contains("••••••") || !command.CanExecute(null))
                throw new InvalidOperationException("概览初始金额未遮罩或不可切换");
            command.Execute(null);
            await Settle(window);
            var shown = VisibleText(figures);
            if (!shown.Contains("USD") || shown.Contains("••••••") || !shown.Contains(123456789012.34m.ToString("N2")))
                throw new InvalidOperationException("概览金额或币种未完整显示");
            Capture(window, Path.Combine(directory, "dashboard-revealed.png"));
            await shell.Performance.RefreshAccountBrokerSummaryAsync(CancellationToken.None);
            await Settle(window);
            if (!VisibleText(figures).Contains("••••••") || VisibleText(figures).Contains("123"))
                throw new InvalidOperationException("刷新后未恢复遮罩");
            Console.WriteLine("PASS 概览默认遮罩、主动显示、刷新后重新遮罩");
        }
        if (route == "performance")
        {
            var view = Find<PerformanceWorkbenchView>(window)!;
            var panel = (ItemsControl)view.FindName("PerformanceHighlights");
            var calculate = (Button)Find<PerformancePage>(window)!.FindName("CalculateButton");
            if (!calculate.Focusable || !calculate.IsTabStop || calculate.Command != shell.Performance.CalculateCommand)
                throw new InvalidOperationException("重算命令或键盘入口失效");
            var metrics = shell.Performance.Metrics;
            var index = metrics.IndexOf(metrics.Single(m => m.Id == "Profit"));
            var old = metrics[index];
            metrics[index] = old with { Value = "-123,456,789,012.34 CNY", Direction = -1 };
            await Settle(window);
            if (panel.Items.Count != 4 || Find<CartesianChart>(view) is not { ActualHeight: >= 105 } ||
                !Find<DataGrid>(view)!.IsVisible || panel.ActualHeight < 1)
                throw new InvalidOperationException("长金额挤压了绩效工作台");
            Capture(window, Path.Combine(directory, "performance-long.png"));
            metrics[index] = old;
            Console.WriteLine("PASS 绩效长负金额布局及重算键盘入口");
        }
        if (route == "trades")
        {
            var view = Find<TradesPage>(window)!;
            var grid = (DataGrid)view.FindName("TradesGrid");
            var details = (Border)view.FindName("TradeDetails");
            if (!DataGridExtensions.DataGridFilter.GetIsAutoFilterEnabled(grid) || grid.FrozenColumnCount != 1 ||
                !grid.Columns[0].IsFrozen || grid.Columns.Count != 12 || !grid.IsReadOnly)
                throw new InvalidOperationException("交易表筛选、冻结列、列数或只读属性不符");
            DataGridExtensions.DataGridFilterColumn.SetFilter(grid.Columns[2], "SELL");
            await Task.Delay(DataGridExtensions.DataGridFilter.GetFilterEvaluationDelay(grid));
            await Settle(window);
            if (grid.Items.Count is 0 or >= 32 || grid.Items.Cast<Trade>().Any(t => t.Side != "SELL") || details.IsVisible)
                throw new InvalidOperationException($"方向筛选未生效或旧详情仍在，行数 {grid.Items.Count}，详情 {details.IsVisible}，条件 {DataGridExtensions.DataGridFilterColumn.GetFilter(grid.Columns[2])}");
            grid.SelectedIndex = 0;
            grid.ScrollIntoView(grid.SelectedItem, grid.Columns.Last());
            await Settle(window);
            if (!ReferenceEquals(details.DataContext, grid.SelectedItem) || !details.IsVisible)
                throw new InvalidOperationException("筛选后的交易详情未联动");
            DataGridExtensions.DataGridFilterColumn.SetFilter(grid.Columns[2], null);
            await Task.Delay(DataGridExtensions.DataGridFilter.GetFilterEvaluationDelay(grid));
            await Settle(window);
            if (grid.Items.Count != 32) throw new InvalidOperationException("清除方向筛选后记录未恢复");
            Console.WriteLine("PASS 交易方向筛选、重置、冻结首列、横向滚动和详情联动");
        }
    }

    private static void CheckTaxTable(MainWindow window, string route)
    {
        if (route is not ("tax" or "review" or "fifo" or "rates")) return;
        var grid = Find<DataGrid>(window) ?? throw new Exception($"{route} 结果表未加载");
        if (!grid.IsVisible || grid.ActualHeight < 150 || !grid.IsReadOnly || !grid.CanUserSortColumns ||
            !DataGridExtensions.DataGridFilter.GetIsAutoFilterEnabled(grid) ||
            string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(grid)))
            throw new Exception($"{route} 结果表布局、名称、只读、排序或筛选异常");
    }

    internal static void Capture(Window window, string path)
    {
        var dpi = VisualTreeHelper.GetDpi(window);
        var image = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // 透明测试宿主不抢占桌面，直接渲染其内容以免输出空白截图。
        image.Render(window.Opacity == 0 && window.Content is Visual content ? content : window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        encoder.Save(file);
        Console.WriteLine($"{Path.GetFileName(path)} {window.ActualWidth}x{window.ActualHeight} DPI={dpi.PixelsPerInchX}");
    }

    internal static T? Find<T>(DependencyObject root) where T : FrameworkElement
    {
        if (root is T { IsVisible: true } target) return target;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (Find<T>(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    private static Trade TradeRow(int i)
    {
        var symbol = new[] { "AAPL", "NVDA", "MSFT", "SPY", "TSLA" }[i % 5];
        var price = 112.51m + (i * 37 % 149);
        var size = (i % 7 + 1) * 20;
        var sell = i % 3 == 1;
        return new(new("成长账户", symbol, "USD", "IBKR"), symbol,
            new DateTimeOffset(2025, 12, 19, 15, 42, 12, TimeSpan.Zero).AddMinutes(-i * 6),
            true, sell ? "SELL" : "BUY", size, price, price * size, 1.25m,
            (sell ? 1 : -1) * price * size - 1.25m, i.ToString(), "合成交易明细-202512.xml", i + 1, "STK", null);
    }

    // 多年度样例让概览的最近导入与年度指标可以独立核对。
    private sealed class WorkspaceCases : FakeUseCases
    {
        public override Task<CRS.Application.HistoryPageResult> QueryHistoryAsync(int pageNumber, int pageSize)
        {
            var rows = Enumerable.Range(0, 8).Select(i => new CRS.Application.HistoryItem(
                i == 0 ? "SYNTHETIC" : $"DEMO-{i}", 2025 - i / 3, $"{2025-i/3}-12-{19-i:D2}T07:20:00Z",
                i % 3 != 0, i % 3 == 0 ? 1 : 0, i % 2 == 0 ? "IBKR" : "FUTU")).ToList();
            return Task.FromResult(new CRS.Application.HistoryPageResult(
                rows.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToList(), rows.Count, pageNumber, pageSize));
        }
    }

    private static void Populate(PerformanceViewModel vm)
    {
        vm.Currency = "CNY";
        vm.Summary = "合成样例  ·  5 个账户  ·  以人民币计价";
        vm.Metrics.Add(new("期末净资产", "1,546,020.88 CNY", "已核对", "按报告日历史汇率折算") { Id = "EndingNav", Direction = 0 });
        vm.Metrics.Add(new("区间投资损益", "126,020.88 CNY", "已核对", "扣除外部净投入") { Id = "Profit", Direction = 1 });
        vm.Metrics.Add(new("TWR（区间累计）", "9.1280%", "已核对", "精确流量时点") { Id = "Twr", Direction = 1 });
        vm.Metrics.Add(new("区间外部净投入", "58,000.00 CNY", "已核对", "仅外部流量") { Id = "NetInvestment", Direction = 0 });
        vm.AccountResults.Add(new("核心组合","富途证券",420000,538432.18m,31984,0,50000,68432.18m,"CNY"));
        vm.AccountResults.Add(new("成长账户","盈透证券",362000,421800.25m,16124,8500,20000,39800.25m,"CNY"));
        vm.AccountResults.Add(new("港股账户","富途证券",265000,258179.60m,8251,0,0,-6820.4m,"CNY"));
        vm.AccountResults.Add(new("稳健组合","华泰证券",186000,190408.60m,28480,0,-12000,16408.6m,"CNY"));
        vm.AccountResults.Add(new("指数账户","中信证券",129000,137200.25m,2150,0,0,8200.25m,"CNY"));
        var random = new Random(42);
        var points = Enumerable.Range(0, 118).Select(i =>
        {
            var t = i / 117d;
            var wave = (Math.Sin(7 * Math.PI * t) + random.NextDouble() - .5) * Math.Sin(Math.PI * t);
            return new PerformanceCurvePoint(new DateOnly(2025,1,1).AddDays(i*3),
                1362000 + (decimal)(184020.88*t + wave*20000), (decimal)(100 + 9.128*t + wave*2),
                (decimal)(100 + 4.26*t + wave));
        }).ToArray();
        var curve = new PerformanceCurve(points, "上证指数", "合成样例");
        vm.ComparisonChart = DesktopChartAdapter.Comparison(curve);
        vm.NetAssetsChart = DesktopChartAdapter.NetAssets(curve, "CNY");
        vm.ComparisonStatus = "组合按 TWR 计算，基准为同币种价格回报，起点 100。";
        vm.NetAssetsStatus = "以人民币计价";
        vm.HasNetAssetsPoints = vm.HasComparisonPoints = true;
    }
}
