using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using CRS.Application;
using CRS.Application.Abstractions;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views.Pages;
using CRS.Domain;
using CRS.Domain.Performance;

internal static class DashboardInteractionChecks
{
    internal static async Task SnapshotsAsync(string directory)
    {
        var today = DateOnly.FromDateTime(CRS.Timing.BeijingClock.Today);
        var day = today.AddDays(-2);
        var old = day.AddYears(-1);
        ValuationSnapshot Cash(string id, string account, DateOnly date, string currency, decimal amount) =>
            new(id, account, new(date.ToDateTime(new(23, 59)), TimeSpan.Zero), date, ValuationMoment.EndOfDay,
                [new("Cash", currency, amount)], new("SYNTHETIC", id));
        var cases = new PerformanceInteractionChecks.Cases
        {
            Data = new()
            {
                Accounts = [new("A", "IBKR", "样本一", "USD", old), new("B", "IBKR", "样本二", "USD", old),
                    new("C", "FUTU", "样本三", "USD", old), new("D", "FUTU", "样本四", "HKD", old),
                    new("E", "FUTU", "未覆盖", "CNY", old), new("F", "IBKR", "样本五", "EUR", old),
                    new("G", "IBKR", "样本六", "JPY", old)],
                Valuations = [Cash("prior", "A", old, "USD", 111), Cash("new", "A", day, "USD", 123456789000m),
                    Cash("same", "B", day, "USD", 12.34m), Cash("early", "C", old, "USD", 555),
                    Cash("hkd", "D", day.AddDays(-5), "HKD", 0), Cash("future", "E", today.AddDays(1), "CNY", 888),
                    Cash("eur", "F", today, "EUR", 3), Cash("jpy", "G", day, "JPY", -2)]
            }
        };
        var first = Create("FUTU", 2023, 1);
        var second = Create("IBKR", 2022, 2);
        var tax = new DashboardCases(first, second) { Rows = [Row(first), Row(second)] };
        var shell = new ShellViewModel(tax, new SilentInteraction(), new OverviewPreference(), performance: cases);
        var vm = shell.Performance;
        var window = new CRS.DesktopClient.Views.MainWindow(shell, false, () => true, _ => { })
        {
            Width = 1040, Height = 700, ShowInTaskbar = false, ShowActivated = false, Opacity = 0
        };
        window.Show();
        if (!window.Navigate("dashboard")) throw new Exception("无法进入概览");
        async Task Settle() => await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
        await Settle();
        await vm.RefreshAccountBrokerSummaryAsync(default);
        await Settle();
        var page = WorkspaceWindowChecks.Find<DashboardPage>(window)!;
        var toggle = WatchEditorChecks.Elements<Button>(page).Single(b => ReferenceEquals(b.Command, vm.ToggleDashboardAmountsCommand));
        void Masked()
        {
            Check(vm.DashboardRows.Length == 4 && vm.DashboardRows.All(r => r.Cash == "••••••") &&
                vm.DashboardCoverage.Contains("6/7") && !vm.DashboardFigures.Contains("CNY") &&
                System.Windows.Automation.AutomationProperties.GetName(toggle) == "显示金额", "币种、覆盖或默认遮罩");
        }
        await WorkspaceWindowChecks.CheckCompactDpiAsync(window, directory, "latest", Masked);
        vm.ToggleDashboardAmountsCommand.Execute(null);
        await Settle();
        var usd = vm.DashboardRows.Single(r => r.Period.StartsWith("USD"));
        var hkd = vm.DashboardRows.Single(r => r.Period.StartsWith("HKD"));
        Check(usd.Cash == 123456789012.34m.ToString("N2") && usd.Period.Contains(day.ToString("yyyy-MM-dd")) &&
              usd.Period.Contains("2/3") && usd.Period.Contains("距今 2 天") &&
              hkd.Cash == 0m.ToString("N2") && hkd.Period.Contains("距今 7 天") &&
              !vm.DashboardFigures.Contains(old.ToString("yyyy-MM-dd")) && Equals(toggle.ToolTip, "隐藏金额"), "同币种跨期错加或异币种日期错误");
        WorkspaceWindowChecks.Capture(window, Path.Combine(directory, "revealed.png"));
        var shown = vm.DashboardFigures;
        await shell.Dashboard.SelectYearAsync(2022);
        await Settle();
        Check(shell.Dashboard.SelectedYear == 2022, "未切换税务年度");
        Masked();
        vm.ToggleDashboardAmountsCommand.Execute(null);
        Check(vm.DashboardFigures == shown, "税务年度影响账户摘要");
        await vm.RefreshAccountBrokerSummaryAsync(default);
        await Settle();
        Masked();
        vm.ToggleDashboardAmountsCommand.Execute(null);
        if (!window.Navigate("trades")) throw new Exception("未离开概览");
        await Settle();
        Check(vm.DashboardRows.Length == 0 && !vm.DashboardRevealed, "离开后仍有可见金额");
        if (!window.Navigate("dashboard")) throw new Exception("未重入概览");
        await Settle();
        await vm.RefreshAccountBrokerSummaryAsync(default);
        await Settle();
        Masked();
        cases.Data = cases.Data with { Valuations = [] };
        await vm.RefreshAccountBrokerSummaryAsync(default);
        if (vm.DashboardRows.Length != 0 || vm.ToggleDashboardAmountsCommand.CanExecute(null))
            throw new Exception("空资料仍显示旧金额或允许查看");
        window.PrepareLock();
        window.Close();
    }

    internal static async Task RunAsync()
    {
        var source = Create("FUTU", 2023, 0);
        var old = Create("IBKR", 2022, null);
        var annual = Annual();
        var useCases = new DashboardCases(old, source, annual);
        useCases.Rows = [Row(old), Row(source), .. Enumerable.Repeat(Row(source), 98), Row(annual)];
        var preference = new OverviewPreference();
        var shell = new ShellViewModel(useCases, new SilentInteraction(), preference);
        string? route = null;
        shell.NavigateRequested += page => route = page;

        await shell.Dashboard.RefreshAsync();
        Check(shell.Dashboard.SelectedYear == 2023 && shell.Dashboard.Result == annual
            && shell.Dashboard.ScopeTitle == "2023 年度汇总"
            && shell.Dashboard.TradeCount == "90" && shell.Dashboard.IssueCount == "1", "默认最新有数据年度，跨页优先年度汇总");
        Check(shell.State.Result == annual && shell.Results.TaxTables.Count == 1 && shell.Dashboard.RecentTasks[0].Year == 2022,
            "默认年度直接打开同一份年度汇总，最近任务仍跨年度");
        Check(shell.Dashboard.CoverageSummary == "覆盖 5 个账户 · 富途证券 3 · 盈透证券（IBKR） 2"
            && shell.Dashboard.BrokerCoverage[0].Accounts == "DEMO-1001 · F-2302 · F-6209"
            && shell.Dashboard.BrokerCoverage[1].Accounts == "DEMO-1001 · U4010923", "按券商统计并对同券商重复账户去重");
        await shell.Dashboard.OpenDetailCommand.ExecuteAsync("review");
        Check(route == "review" && shell.State.Result == annual, "明细打开同一份冻结结果");
        await shell.Dashboard.SelectYearAsync(2022);
        Check(shell.State.Result == old && shell.State.DisplayYear == 2022 && shell.Results.Trades.Single().Time.Year == 2022
            && shell.Results.TaxTables.Count == 1 && shell.Reports.ExportCommand.CanExecute(null) && route == "review",
            "从概览换年立即同步交易、税务和导出范围");
        await shell.Dashboard.SelectYearAsync(2023);

        var pending = new TaskCompletionSource<CalculationResult>();
        useCases.PendingRead = pending.Task;
        var olderRead = shell.Dashboard.SelectYearAsync(2022);
        await shell.Dashboard.SelectYearAsync(2024);
        pending.SetResult(old);
        await olderRead;
        Check(shell.Dashboard.ShowEmpty && shell.Dashboard.SelectedYear == 2024 && shell.Dashboard.Result is null
            && shell.Dashboard.EmptyMessage.Contains("2024") && !shell.State.HasResult && shell.State.DisplayYear == 2024
            && shell.Results.Trades.Count == 0 && shell.Results.TaxTables.Count == 0 && !shell.Reports.ExportCommand.CanExecute(null),
            "空年份清空各页，迟到的快照不会恢复旧资料");
        var pendingNotes = new TaskCompletionSource<List<ReviewNote>>();
        useCases.PendingNotes = pendingNotes.Task;
        var olderNotes = shell.Dashboard.SelectYearAsync(2022);
        await shell.Dashboard.SelectYearAsync(2024);
        pendingNotes.SetResult([]);
        await olderNotes;
        Check(shell.Dashboard.ShowEmpty && !shell.State.HasResult, "迟到的复核资料也不能回写旧年度");
        shell.Dashboard.OpenImportCommand.Execute(null);
        Check(route == "import" && shell.Import.Year == 2024, "空年份导入预填年度");

        await shell.Dashboard.OpenTaskCommand.ExecuteAsync(shell.Dashboard.RecentTasks[0]);
        Check(route == "tax" && shell.State.Result == old && shell.Dashboard.SelectedYear == 2022 && shell.Dashboard.IsViewingHistory,
            "打开跨年度最近任务与导入历史打开结果一致");
        await shell.Dashboard.ReturnToYearOverviewCommand.ExecuteAsync(null);
        Check(shell.Dashboard.TradeCount == "未登记" && shell.Dashboard.ScopeTitle.Contains("盈透证券"), "旧快照缺失笔数保留未知状态");
        await shell.Dashboard.SelectYearAsync(2023);
        await shell.Dashboard.SelectYearAsync(2022);
        var reopened = new ShellViewModel(useCases, new SilentInteraction(), preference);
        await reopened.Dashboard.RefreshAsync();
        Check(reopened.Dashboard.SelectedYear == 2022, "重新进入后恢复仍有结果的上次年度");
        useCases.Rows = [Row(source)];
        reopened = new ShellViewModel(useCases, new SilentInteraction(), preference);
        await reopened.Dashboard.RefreshAsync();
        Check(reopened.Dashboard.SelectedYear == 2023 && reopened.Dashboard.TradeCount == "0", "上次年度已无结果时回退，保留真实零笔");
        await reopened.Dashboard.SelectYearAsync(2024);
        useCases.FailReads = true;
        await reopened.Dashboard.SelectYearAsync(2023);
        Check(reopened.Dashboard.LoadFailed && !reopened.Dashboard.ShowEmpty && !reopened.State.HasResult
            && reopened.State.Status.Contains("2023"), "读取失败和无数据分开，其他页面也不显示旧年度");
        useCases.FailReads = false;
        await reopened.Dashboard.RefreshCommand.ExecuteAsync(null);
        Check(reopened.Dashboard.HasResult, "可以重试读取");
        var first = new ShellViewModel(new DashboardCases(), new SilentInteraction());
        await first.Dashboard.RefreshAsync();
        Check(first.Dashboard.ShowEmpty && first.Dashboard.EmptyMessage.Contains("还没有导入")
            && first.Dashboard.OpenImportCommand.CanExecute(null), "首次使用有导入入口");
        first.Dashboard.Result = new() { Year = 2023, Summary = new(0, 0, 0, 0, 0, 0, 0) };
        Check(!first.Dashboard.HasAccountCoverage && first.Dashboard.CoverageSummary == "覆盖账户未登记", "旧结果缺失范围时显示未登记");
        await CheckHistoryLinkAsync();
        Console.WriteLine("概览模型通过：历史联动、年度恢复、汇总优先、明细范围、快速切换、空状态与重试。");
    }

    private static async Task CheckHistoryLinkAsync()
    {
        var annual = Annual();
        var historical = Create("FUTU", 2023, 16);
        var archived = Create("IBKR", 2022, 7);
        var cases = new DashboardCases(annual, historical, archived)
        {
            Rows = [Row(annual), Row(historical)],
            ArchivedRows = [Row(archived) with { IsArchived = true }]
        };
        var preference = new OverviewPreference();
        preference.SaveOverviewTaxYear(2023);
        var shell = new ShellViewModel(cases, new SilentInteraction(), preference);
        var dashboard = shell.Dashboard;
        await dashboard.RefreshAsync();
        await shell.History.RefreshCommand.ExecuteAsync(null);
        shell.History.Selected = shell.History.Rows.Single(row => row.Id == historical.SnapshotId);
        await shell.State.DisplayAsync(historical);
        var pending = new TaskCompletionSource<CalculationResult>();
        cases.PendingRead = pending.Task;
        var delayedDefault = dashboard.RefreshAsync();
        await shell.History.OpenCommand.ExecuteAsync(null);
        pending.SetResult(annual);
        await delayedDefault;
        await dashboard.RefreshAsync();
        Check(dashboard.Result == historical && dashboard.IsViewingHistory && dashboard.TradeCount == "16"
            && dashboard.SelectedYear == 2023, "同年打开的单份历史结果不被年度汇总或迟到的读取覆盖");
        await shell.State.DisplayAsync(annual);
        await dashboard.OpenDetailCommand.ExecuteAsync("trades");
        Check(shell.State.Result == historical, "从概览点进明细仍使用历史记录的快照");
        await dashboard.ReturnToYearOverviewCommand.ExecuteAsync(null);
        Check(dashboard.Result == annual && shell.State.Result == annual && !dashboard.IsViewingHistory, "同年度可明确切回默认汇总");
        await shell.History.ToggleArchiveViewCommand.ExecuteAsync(null);
        shell.History.Selected = shell.History.Rows.Single();
        await shell.History.OpenCommand.ExecuteAsync(null);
        await dashboard.RefreshAsync();
        Check(dashboard.Result == archived && dashboard.OpenedHistoryTask?.IsArchived == true
            && dashboard.SelectedYear == 2022 && preference.LoadOverviewTaxYear() == 2023, "跨年打开归档记录切换概览年份，不改启动偏好");
        await dashboard.SelectYearAsync(2023);
        Check(dashboard.Result == annual && shell.State.Result == annual && !dashboard.IsViewingHistory, "手动换年恢复年度概览模式");
    }

    internal static void CheckPage(string? previewDirectory = null)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try
            {
                app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary { Theme = Wpf.Ui.Appearance.ApplicationTheme.Light });
                app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
                foreach (var name in new[] { "BrandPalette", "SharedStyles" })
                    app.Resources.MergedDictionaries.Add(new() { Source = new($"pack://application:,,,/CRS.Desktop.Wpf;component/Styles/{name}.xaml") });
                var source = Annual();
                var historical = Create("FUTU", 2023, 16);
                var cases = new DashboardCases(source, historical) { Rows = [Row(source), Row(historical)] };
                var performance = new PerformanceInteractionChecks.Cases
                {
                    Data = new()
                    {
                        Accounts = Enumerable.Range(1, 7).Select(i => new CRS.Domain.Performance.InvestmentAccount(
                            $"DEMO-{i}", i <= 4 ? "FUTU" : "IBKR", $"合成账户 {i}", "USD", new(2023, 1, 1))).ToArray()
                    }
                };
                var shell = new ShellViewModel(cases, new SilentInteraction(), performance: performance);
                var page = new DashboardPage(shell) { Background = (Brush)app.FindResource("BrandCanvasBrush") };
                var host = new Window
                {
                    Content = page, Width = 900, Height = 760,
                    Background = (Brush)app.FindResource("BrandCanvasBrush"), FontFamily = new("Microsoft YaHei UI"), FontSize = 14
                };
                shell.State.IsBusy = true;
                host.Show();
                host.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Check(!shell.State.HasResult, "其他页面忙碌时不切换工作区");
                shell.State.IsBusy = false;
                host.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var selector = (ComboBox)page.FindName("YearSelector");
                Check(selector.SelectedItem is 2023 && shell.State.Result == source, "真实页面首次加载并打开默认年度");
                var coverage = (Button)page.FindName("AccountCoverageToggle");
                var rows = (ItemsControl)page.FindName("BrokerCoverageRows");
                Check(coverage.IsVisible && Equals(coverage.Content, "查看明细") && !rows.IsVisible
                    && shell.Performance.AccountBrokerSummary.StartsWith("共 7 个账户"), "年度范围默认折叠，全局总览独立计数");
                if (previewDirectory is not null) Capture(page, previewDirectory, "collapsed");
                coverage.Command.Execute(null);
                host.UpdateLayout();
                Check(Equals(coverage.Content, "收起明细") && rows.IsVisible && rows.Items.Count == 2, "展开后显示两组券商账户");
                if (previewDirectory is not null) Capture(page, previewDirectory, "expanded");
                coverage.Command.Execute(null);
                Check(!rows.IsVisible && Equals(coverage.Content, "查看明细"), "可收起账号明细");
                coverage.Command.Execute(null);
                selector.SetCurrentValue(ComboBox.SelectedItemProperty, 2024);
                host.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Check(shell.Dashboard.SelectedYear == 2024 && shell.Dashboard.ShowEmpty && !shell.State.HasResult, "真实下拉框触发空年度");
                selector.SetCurrentValue(ComboBox.SelectedItemProperty, 2023);
                host.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Check(shell.Dashboard.TradeCount == "90" && shell.State.Result == source && !rows.IsVisible, "切回有数据年度，各页同步并恢复折叠");
                var historyPage = new HistoryPage(shell);
                host.Content = historyPage;
                host.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                shell.History.RefreshCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                shell.History.Selected = shell.History.Rows.Single(row => row.Id == historical.SnapshotId);
                var open = (Button)historyPage.FindName("OpenSelectedResultButton");
                ((IAsyncRelayCommand)open.Command).ExecuteAsync(null).GetAwaiter().GetResult();
                host.Content = page;
                host.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var yearOverview = (Button)page.FindName("ReturnToYearOverviewButton");
                Check(yearOverview.IsVisible && shell.Dashboard.TradeCount == "16", "从导入历史打开后，实际概览显示该记录");
                ((IAsyncRelayCommand)yearOverview.Command).ExecuteAsync(null).GetAwaiter().GetResult();
                Check(!yearOverview.IsVisible && shell.Dashboard.TradeCount == "90" && shell.State.Result == source, "实际页面可切回本年度概览");
                host.Close();
            }
            catch (Exception error) { failure = error; }
            finally { app.Shutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        Console.WriteLine("概览 WPF 页面通过：历史记录联动、恢复年度概览、年度切换和覆盖明细。");
    }

    private static void Capture(FrameworkElement page, string directory, string name)
    {
        Directory.CreateDirectory(directory);
        var image = new RenderTargetBitmap((int)page.ActualWidth, (int)page.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(page);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(stream);
    }

    private static CalculationResult Annual() => new()
    {
        SnapshotId = "ANNUAL", Year = 2023, Broker = "MULTI", Summary = new(0, 0, 0, 0, 0, 0, 0),
        ImportedTradeCount = 90, Issues = [new("DEMO", "合成")],
        AggregationSources =
        [
            new("FUTU", "FUTU", 2023, ["F-2302", "DEMO-1001", "F-6209", "F-2302"]),
            new("IBKR-2023", "IBKR", 2023, ["U4010923", "DEMO-1001"])
        ]
    };

    private static CalculationResult Create(string broker, int year, int? trades) => new()
    {
        SnapshotId = broker, Broker = broker, Year = year, ImportedTradeCount = trades,
        CoveredAccounts = ["TEST"], Summary = new(0, 0, 0, 0, 0, 0, 0),
        SessionTrades = trades == 0 ? [] : [new(new("TEST", "DEMO", "USD", broker), "DEMO", new(year, 1, 2, 0, 0, 0, TimeSpan.Zero),
            true, "BUY", 1, 1, 1, 0, -1, "DEMO", "synthetic.xml", 1, "STK", null)]
    };

    private static HistoryItem Row(CalculationResult result) => new(result.SnapshotId, result.Year, "2025-06-01T00:00:00Z",
        false, result.Issues.Count, result.Broker, IsAnnualAggregate: result.IsAnnualAggregate);

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class DashboardCases(params CalculationResult[] results) : FakeUseCases
    {
        public HistoryItem[] Rows { get; set; } = [];
        public HistoryItem[] ArchivedRows { get; init; } = [];
        public Task<CalculationResult>? PendingRead { get; set; }
        public Task<List<ReviewNote>>? PendingNotes { get; set; }
        public bool FailReads { get; set; }

        public override Task<HistoryPageResult> QueryHistoryAsync(int pageNumber, int pageSize)
            => Task.FromResult(new HistoryPageResult(Rows.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToList(),
                Rows.Length, pageNumber, pageSize));
        public override Task<HistoryPageResult> QueryArchivedHistoryAsync(int pageNumber, int pageSize)
            => Task.FromResult(new HistoryPageResult(ArchivedRows.ToList(), ArchivedRows.Length, pageNumber, pageSize));
        public override IReadOnlyList<Trade> Trades(CalculationResult result) => result.SessionTrades;
        public override Task<List<ReviewNote>> ReviewsAsync(string id)
        {
            var pending = PendingNotes;
            PendingNotes = null;
            return pending ?? base.ReviewsAsync(id);
        }

        public override Task<CalculationResult> LoadAsync(string id)
        {
            if (FailReads) return Task.FromException<CalculationResult>(new InvalidOperationException("合成读取失败"));
            var pending = PendingRead;
            PendingRead = null;
            return pending ?? Task.FromResult(results.Single(result => result.SnapshotId == id));
        }
    }

    private sealed class OverviewPreference : IDesktopSettingsService
    {
        private int? year;
        public DesktopSettings Load() => new("unused", "unused");
        public Task SaveAsync(DesktopSettings settings) => Task.CompletedTask;
        public int? LoadOverviewTaxYear() => year;
        public void SaveOverviewTaxYear(int value) => year = value;
    }
}
