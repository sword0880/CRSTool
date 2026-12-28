using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CRS.Application.Abstractions;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views;

namespace CRS.DesktopClient.Services;

/// <summary>隔离数据库验证页面导航、状态联动、实际绘制和后台用例。</summary>
internal static class SmokeCheck
{
    public static async Task RunAsync(MainWindow window, ShellViewModel shell, IDesktopOperations operations,
        CRS.Application.Performance.IPerformanceUseCases performance, string[] args,
        IVaultService? vault=null,IDesktopSettingsService? settings=null)
    {
        using var bindingErrors = new BindingErrors();
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindingErrors);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        try
        {
            Console.Error.WriteLine("smoke: page checks started");
            if (args.Contains("--navigation-plugins-only") || args.Contains("--host-only"))
            {
                await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var captureIndex = Array.IndexOf(args, "--image");
                await NavigationSurfaceSmokeChecks.RunAsync(window, name =>
                {
                    // 自动验收只记录宿主的插件清单，避免把研究页中的个人订阅与正文写入截图。
                    if (name.StartsWith("plugin-management", StringComparison.Ordinal) && captureIndex >= 0 && captureIndex + 1 < args.Length)
                        Capture(window, VariantPath(args[captureIndex + 1], name));
                    else if (name == "portfolio" && captureIndex >= 0 && captureIndex + 1 < args.Length)
                        Capture(window, args[captureIndex + 1]);
                    else if (name.StartsWith("portfolio-") && captureIndex >= 0 && captureIndex + 1 < args.Length)
                        Capture(window.OwnedWindows.OfType<Window>().FirstOrDefault(x => x.Title == "雪球设置") ?? window,
                            VariantPath(args[captureIndex + 1], name[10..]));
                }, args.Contains("--portfolio-local"), args.Contains("--watch-local"), args.Contains("--host-only"));
                return;
            }
            if (args.Contains("--financial-data-only"))
            {
                var model = shell.Settings ?? throw new InvalidOperationException("设置服务未装配。");
                model.SelectedSection = model.Sections.Single(x => x.Key == "financial-data");
                var dialog = new SettingsWindow(model) { Owner = window };
                dialog.Show();
                try
                {
                    var view = dialog.FinancialDataSection;
                    view.Providers.SelectedIndex = 1;
                    for (var i=0; i<100 && !view.FutuReady; i++) await Task.Delay(100);
                    dialog.UpdateLayout();
                    if (!view.FutuReady || !view.FutuPane.IsVisible || view.FutuAppKey.Password.Length > 0 ||
                        view.GenerateKey.IsVisible == view.CopyKey.IsVisible || bindingErrors.Errors.Count != 0)
                        throw new InvalidOperationException("富途配置读取或布局失败。" + string.Join(" ",bindingErrors.Errors));
                    var index = Array.IndexOf(args, "--image");
                    if (index >= 0 && index+1 < args.Length) Capture(dialog, args[index+1]);
                    view.FutuAppKey.Password = "fixture";
                    view.Providers.SelectedIndex = 0;
                    dialog.UpdateLayout();
                    if (!view.HithinkPane.IsVisible || view.FutuAppKey.Password.Length != 0)
                        throw new InvalidOperationException("切换来源未清理输入。");
                    Console.Error.WriteLine("smoke: financial data settings passed");
                }
                finally { dialog.Close(); }
                return;
            }
            if (args.Contains("--rates-only"))
            {
                await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                shell.ExchangeRates.Year = 2025;
                Console.Error.WriteLine("smoke: navigate rates");
                if (!window.Navigate("rates")) throw new InvalidOperationException("汇率管理导航失败。");
                await CheckRatesPageAsync(window, shell);
                Console.Error.WriteLine("smoke: exchange rates page passed");
                return;
            }
            var futu = args.Contains("--futu"); shell.Import.Broker = futu ? "FUTU" : "IBKR";
            var trade = new Trade(new("SYNTHETIC", "DEMO", "USD", shell.Import.Broker), "DEMO", new DateTimeOffset(2025,1,2,10,0,0,TimeSpan.Zero),
                true, "BUY", 10m, 100m, 1000m, 2m, -1002m, "DEMO-1", "synthetic.xml", 1, "STK", null);
            var result = new CalculationResult
            {
                Year = 2025, Broker = shell.Import.Broker, Summary = new(100,25,200,25,40,5,60), SnapshotId = "synthetic-wpf",
                ImportedTradeCount = 1, SessionTrades = [trade], CoveredAccounts = ["SYNTHETIC"],
                Issues = [new("SYNTHETIC", "合成界面验证，不含真实账户。")], Provisional = true,
                AnnualIncome = futu ? [new("SYNTHETIC", "合成账户", 2025, "USD", 100,25,0,"synthetic.xlsx","收入",2)] : []
            };
            operations.Repository.Save(result);
            await shell.State.DisplayAsync(result);
            if (!shell.State.HasResult || shell.Reports.ExportCarryCommand.CanExecute(null) || shell.Results.Trades.Count != 1
                || shell.Results.TaxTables.Count + shell.Results.FifoTables.Count + shell.Results.ReconciliationTables.Count != (futu ? 16 : 9))
                throw new InvalidOperationException("页面结果联动检查失败。");
            await shell.History.RefreshCommand.ExecuteAsync(null);
            shell.History.Selected = shell.History.Rows.Single(); await shell.History.OpenCommand.ExecuteAsync(null);
            if (shell.Results.Trades.Count != 0) throw new InvalidOperationException("引用型历史不应恢复未保存交易。");
            if (shell.Dashboard.OpenedHistoryTask?.Id != result.SnapshotId)
                throw new InvalidOperationException("导入历史没有把已打开的结果同步到概览。");
            var overviewOnly = args.Contains("--overview-only");
            if (overviewOnly)
            {
                shell.State.Clear();
                await shell.Dashboard.ReturnToYearOverviewCommand.ExecuteAsync(null);
            }
            else await shell.Dashboard.RefreshAsync();
            if (shell.Dashboard.RecentTasks.Count != 1 || shell.Dashboard.TradeCount != "1") throw new InvalidOperationException("概览未读取真实任务。");
            if (overviewOnly)
            {
                if (shell.State.Result?.SnapshotId != result.SnapshotId || shell.Dashboard.SelectedYear != 2025)
                    throw new InvalidOperationException("概览没有打开可用年度的工作区结果。");
                await shell.Dashboard.SelectYearAsync(2024);
                if (!shell.Dashboard.ShowEmpty || shell.State.HasResult) throw new InvalidOperationException("概览空年度没有清除旧结果或提供导入引导。");
                await shell.Dashboard.SelectYearAsync(2025);
                await shell.Dashboard.OpenDetailCommand.ExecuteAsync("review");
                if (shell.State.Result?.SnapshotId != result.SnapshotId || bindingErrors.Errors.Count != 0)
                    throw new InvalidOperationException("概览没有打开正确的核对范围，或出现界面绑定错误。");
                Console.Error.WriteLine("smoke: overview page passed");
                return;
            }
            var imageIndex = Array.IndexOf(args, "--image");
            var imagePath = imageIndex >= 0 && imageIndex + 1 < args.Length ? args[imageIndex + 1] : null;
            if(args.Contains("--brand-icons"))
            {
                window.UpdateLayout();
                if(imagePath is not null)Capture(window,imagePath);
                if(vault is null || settings is null)throw new InvalidOperationException("图标预览需要隔离保险库。");
                vault.Lock();
                var brandAccess=new VaultWindow(new VaultViewModel(vault,settings,new SmokeInteraction()));
                brandAccess.Show();await Task.Delay(300);brandAccess.UpdateLayout();
                if(imagePath is not null)Capture(brandAccess,VariantPath(imagePath,"vault"));
                brandAccess.Close();return;
            }
            window.IsNavigationExpanded = false;
            window.UpdateLayout(); await Task.Delay(250);
            if (window.IsNavigationExpanded) throw new InvalidOperationException("侧栏未折叠。");
            if (imagePath is not null) Capture(window, VariantPath(imagePath, "collapsed"));
            window.IsNavigationExpanded = true;
            if (shell.Settings is null) throw new InvalidOperationException("设置服务未装配。");
            var settingsWindow = new SettingsWindow(shell.Settings) { Owner = window };
            settingsWindow.Show(); settingsWindow.UpdateLayout();
            shell.Settings.SelectedSection=shell.Settings.Sections.Single(x=>x.Key=="security");settingsWindow.UpdateLayout();
            var securitySection=(CRS.DesktopClient.Views.Settings.SecuritySettingsView)settingsWindow.FindName("SecuritySection");
            if(!shell.Settings.SecuritySettingsAvailable || !shell.Settings.PhoneVerificationEnabled
                || !((FrameworkElement)securitySection.FindName("PhoneVerificationPanel")).IsVisible) throw new InvalidOperationException("设置未显示当前保险库的手机验证开关。");
            shell.Settings.LogRetentionFiles = 9;
            var helloOption=(System.Windows.Controls.RadioButton)securitySection.FindName("WindowsHelloOption");
            var phoneOption=(System.Windows.Controls.RadioButton)securitySection.FindName("PhoneVerificationOption");
            helloOption.Command.Execute(helloOption.CommandParameter);
            if(!shell.Settings.WindowsHelloEnabled || shell.Settings.PhoneVerificationEnabled || !shell.Settings.HasLoginMethodChanges)
                throw new InvalidOperationException("Hello 单选控件没有更新待保存的验证方式。");
            phoneOption.Command.Execute(phoneOption.CommandParameter);
            if(shell.Settings.WindowsHelloEnabled || !shell.Settings.PhoneVerificationEnabled || shell.Settings.HasLoginMethodChanges)
                throw new InvalidOperationException("手机单选控件没有恢复当前验证方式。");
            var authenticationWindow=new VaultWindow(new VaultViewModel(vault!,settings!,new SmokeInteraction()));
            if (authenticationWindow.Title != ProductIdentity.SecurityAccessTitle)
                throw new InvalidOperationException("验证窗口未采用安全访问标题。");
            authenticationWindow.Close();
            await shell.Settings.SaveCommand.ExecuteAsync(null);
            shell.Settings.Reload();
            if (shell.Settings.LogRetentionFiles != 9 || (await useCasesForSettings()).Count != 1)
                throw new InvalidOperationException("设置未保存，或改变了当前历史数据库。");
            if (imagePath is not null) Capture(settingsWindow, VariantPath(imagePath, "settings"));
            shell.Settings.SelectedSection = shell.Settings.Sections.Single(section => section.Key == "storage");
            settingsWindow.UpdateLayout();
            var storageSection = (Views.Settings.StorageSettingsView)settingsWindow.FindName("StorageSection");
            if (storageSection.FindName("DatabaseManagementButton") is not Wpf.Ui.Controls.Button { IsVisible: true } managementButton)
                throw new InvalidOperationException("设置中没有数据库与备份管理入口。");
            if(((Wpf.Ui.Controls.NavigationView)window.FindName("Navigation")).FooterMenuItems.OfType<Wpf.Ui.Controls.NavigationViewItem>().Any(i=>Equals(i.Content,"保险库与备份")))throw new InvalidOperationException("数据库与备份仍显示在左侧菜单。");
            managementButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if(!settingsWindow.OpenDatabaseManagement)throw new InvalidOperationException("设置入口未请求数据库与备份管理。");
            Task<List<HistoryItem>> useCasesForSettings() => shell.State.UseCases.HistoryAsync();
            foreach (var key in MainWindow.PageTypes.Keys)
            {
                Console.Error.WriteLine("smoke: navigate " + key);
                if (key == "rates") shell.ExchangeRates.Year = 2025;
                if (!window.Navigate(key)) throw new InvalidOperationException($"导航失败：{key}");
                if(key=="performance")
                {
                    // 实际窗口用合成期初/末净值计算，验证新页面展示；不读取真实金融资料。
                    await Task.Delay(300);if(shell.Performance.RefreshCommand.ExecutionTask is { } loading)await loading;
                    var start=new DateOnly(2024,12,31);var end=new DateOnly(2025,12,31);
                    var input=new CRS.Domain.Performance.PerformanceData
                    {
                        Accounts=[new("SMOKE-PERFORMANCE","IBKR","合成绩效账户","USD",start)],
                        Valuations=[new("OPEN","SMOKE-PERFORMANCE",new(start.ToDateTime(new(23,59,59)),TimeSpan.Zero),start,CRS.Domain.Performance.ValuationMoment.EndOfDay,[new("Cash","USD",10000)],new("","合成期初")),
                            new("END","SMOKE-PERFORMANCE",new(end.ToDateTime(new(23,59,59)),TimeSpan.Zero),end,CRS.Domain.Performance.ValuationMoment.EndOfDay,[new("Cash","USD",11000)],new("","合成期末"))],
                        Coverage=[new("SMOKE-PERFORMANCE",start,end,true,new("","合成完整流量"),IncomeComplete:true,CostsComplete:true)]
                        ,Prices=[new("INDEX0","SPX","INDEX","USD",start,100,new("","合成指数起点")),new("INDEX1","SPX","INDEX","USD",end,112,new("","合成指数终点"))]
                    };
                    shell.Performance.ManualJson=System.Text.Json.JsonSerializer.Serialize(input,new System.Text.Json.JsonSerializerOptions{Converters={new System.Text.Json.Serialization.JsonStringEnumConverter()}});
                    await shell.Performance.ImportManualCommand.ExecuteAsync(null);
                    shell.Performance.From=start.ToDateTime(TimeOnly.MinValue);shell.Performance.To=end.ToDateTime(TimeOnly.MinValue);shell.Performance.Currency="USD";
                    // 隔离环境没有联网行情提供方。用同一计算用例生成合成快照，再走工作台的历史打开流程。
                    shell.Performance.Benchmark="SPX";
                    var run = await performance.CalculateAsync(new(["SMOKE-PERFORMANCE"],start,end,"USD"));
                    await shell.Performance.RefreshCommand.ExecuteAsync(null);
                    shell.Performance.SelectedHistory = shell.Performance.History.Single(x => x.Id == run.Id);
                    await shell.Performance.OpenHistoryCommand.ExecuteAsync(null);
                    Console.Error.WriteLine($"smoke: calculated metrics={shell.Performance.Metrics.Count}, exposure={shell.Performance.Exposure.Count}");
                    if(shell.Performance.Metrics.Count<10 || shell.Performance.Exposure.Count!=2 || !shell.Performance.ExportCommand.CanExecute(null))throw new InvalidOperationException("绩效实际窗口没有展示独立计算。");
                    // 最小窗口也必须能看见计算与导出栏，长指标在表格内部滚动。
                    var page=FindVisual<Views.Pages.PerformancePage>(window)!;var width=window.Width;var height=window.Height;
                    window.Width=window.MinWidth;window.Height=window.MinHeight;window.UpdateLayout();
                    await Task.Delay(300);window.UpdateLayout();
                    Console.Error.WriteLine($"smoke: performance page height={page.Height:F0}, actual={page.ActualHeight:F0}, content={((FrameworkElement)page.Content).ActualHeight:F0}, tabs={FindVisual<System.Windows.Controls.TabControl>(page)?.ActualHeight:F0}, bindingErrors={bindingErrors.Errors.Count}");
                    if(imagePath is not null)Capture(window,VariantPath(imagePath,"performance-minimum"));
                    // 导出按钮属于工作台自己的名称范围，避免误查父页或不可见的标签。
                    var workbench = FindVisual<Views.Pages.Performance.PerformanceWorkbenchView>(page)
                        ?? throw new InvalidOperationException("未显示绩效工作台。");
                    foreach (var control in new[] { page.FindName("CalculateButton"), workbench.FindName("ExportActions") })
                    {
                        if (control is not FrameworkElement { IsVisible: true, ActualHeight: > 0 } action ||
                            action.TranslatePoint(new Point(0, action.ActualHeight), window).Y > window.ActualHeight - 40)
                            throw new InvalidOperationException("最小窗口绩效操作栏被挤出可见范围。");
                    }
                    window.Width=width;window.Height=height;window.UpdateLayout();
                    var tabs=FindVisual<System.Windows.Controls.TabControl>(page)!;
                    tabs.SelectedItem=tabs.Items.OfType<System.Windows.Controls.TabItem>().Single(t=>t.Content is Views.Pages.Performance.PerformanceChartsView);
                    await Task.Delay(300);window.UpdateLayout();
                    if(shell.Performance.NetAssetsChart.Series.Length!=1 || shell.Performance.ComparisonChart.Series.Length!=2 || FindVisual<LiveChartsCore.SkiaSharpView.WPF.CartesianChart>(page) is null)throw new InvalidOperationException("净值与指数图表未绑定适配层。");
                    await Task.Delay(800);window.UpdateLayout();
                    if(imagePath is not null)Capture(window,VariantPath(imagePath,"performance-curves"));
                    var curveTabs=FindVisual<System.Windows.Controls.TabControl>(tabs.SelectedContent as DependencyObject??page);
                    if(curveTabs is not null)
                    {curveTabs.SelectedIndex=1;await Task.Delay(800);window.UpdateLayout();if(imagePath is not null)Capture(window,VariantPath(imagePath,"performance-comparison"));}
                    await shell.Performance.RefreshCommand.ExecuteAsync(null);
                    if(!shell.Performance.HasNetAssetsPoints || !shell.Performance.ExportCommand.CanExecute(null))throw new InvalidOperationException("重新进入绩效页清空已绘制的曲线。");
                    shell.Performance.Currency="CNY";window.UpdateLayout();
                    if(shell.Performance.HasNetAssetsPoints || !shell.Performance.RefreshCurveCommand.CanExecute(null))throw new InvalidOperationException("参数改变仍展示空坐标轴或更新曲线被禁用。");
                    if(imagePath is not null)Capture(window,VariantPath(imagePath,"performance-needs-calculation"));
                }
                if (key == "rates")
                    await CheckRatesPageAsync(window, shell);
                window.UpdateLayout();
                await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                if (key == "tax") await Task.Delay(800);
                if (key == "history")
                {
                    // 最小窗口下分页栏不能被表格挤出可见区域。
                    await Task.Delay(400);
                    var historyPage = FindVisual<Views.Pages.HistoryPage>(window)!;
                    var bar = (FrameworkElement)historyPage.FindName("PagingBar");
                    var originalWidth = window.Width; var originalHeight = window.Height;
                    window.Width = window.MinWidth; window.Height = window.MinHeight; window.UpdateLayout();
                    var bottom = bar.TranslatePoint(new Point(0,bar.ActualHeight),window).Y;
                    if (bottom > window.ActualHeight - 40 || bar.ActualWidth < 200)
                        throw new InvalidOperationException("最小窗口下历史分页栏不可见。");
                    window.Width = originalWidth; window.Height = originalHeight; window.UpdateLayout();
                }
                if (imagePath is not null && key is "dashboard" or "import" or "tax" or "history" or "performance")
                {
                    // 等待导航过渡与字形渲染完成，截图反映最终页面。
                    await Task.Delay(400); window.UpdateLayout();
                    var file = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(imagePath)!,
                        System.IO.Path.GetFileNameWithoutExtension(imagePath) + "-" + key + ".png");
                    Capture(window, file);
                }
            }
            // 实际打开任务管理并切换记录页，验证资源、模型绑定和最小窗口布局。
            await window.NavigateScheduledTasksAsync();await Task.Delay(200);window.UpdateLayout();
            var taskPage=FindVisual<Views.Pages.BackgroundServicePage>(window)??throw new InvalidOperationException("任务中心未加载。");
            taskPage.ShowRecentExecutions();window.UpdateLayout();
            if(taskPage.ActualHeight<=0 || FindVisual<System.Windows.Controls.DataGrid>(taskPage) is null)throw new InvalidOperationException("计划任务执行记录未布局。");
            taskPage.ShowServicePlans();window.UpdateLayout();Console.Error.WriteLine("smoke: scheduled tasks and execution history rendered");
            if(imagePath is not null)Capture(window,VariantPath(imagePath,"scheduled-tasks"));
            // 专项按需加载两个已核验插件，不能只在空插件目录中验证侧栏。
            if(args.Contains("--navigation-plugins"))
                await NavigationSurfaceSmokeChecks.RunAsync(window,suffix=>{if(imagePath is not null)Capture(window,VariantPath(imagePath,suffix));});
            if (bindingErrors.Errors.Count > 0) throw new InvalidOperationException("绑定错误：" + string.Join("\n", bindingErrors.Errors));
            var useCases = shell.State.UseCases;
            await useCases.SaveReviewAsync(result.SnapshotId, "合成复核", "合成来源，不含真实账户。");
            if ((await useCases.ReviewsAsync(result.SnapshotId)).Count != 1) throw new InvalidOperationException("复核保存失败。");
            var exportPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CRS-export-" + Guid.NewGuid().ToString("N") + ".xlsx");
            try { await useCases.ExportAsync(exportPath, result, "",consent:new(true,true)); if (new System.IO.FileInfo(exportPath).Length == 0) throw new InvalidOperationException("Excel 导出为空。"); }
            finally { System.IO.File.Delete(exportPath); }
            using var cts = new CancellationTokenSource(); cts.Cancel();
            try { await useCases.CalculateAsync(new([],2025,"IBKR",true,true,false,null,false),cts.Token); throw new InvalidOperationException("取消请求仍计算。"); }
            catch (OperationCanceledException) { }
            if ((await useCases.HistoryAsync()).Count != 1) throw new InvalidOperationException("取消请求仍保存。");
            shell.Review.Evidence = "上一份依据"; shell.Review.Confirmed = true; shell.Import.Year = 2024;
            if (shell.State.HasResult || shell.Reports.ExportCommand.CanExecute(null) || shell.Review.Confirmed || shell.Results.IncomeChart.Series.Length != 0)
                throw new InvalidOperationException("输入变化没有清除旧结果和复核依据。");
            var fixtureIndex = Array.IndexOf(args, "--fixture");
            if (fixtureIndex >= 0 && fixtureIndex + 1 < args.Length)
            {
                var outcome = await useCases.CalculateAsync(new([args[fixtureIndex+1]],2025,"IBKR",true,true,false,null,true),CancellationToken.None);
                if (outcome.Result.ImportedTradeCount != 2 || useCases.Trades(await useCases.LoadAsync(outcome.Result.SnapshotId)).Count != 2)
                    throw new InvalidOperationException("应用用例未保存可恢复交易快照。");
                // 用真实脱敏 XML 验证原件校验及复算持久化，原运行必须保持不变。
                var originalId = outcome.Result.SnapshotId;
                var requirements = await useCases.OriginalFileRequirementsAsync(originalId);
                if (requirements.Reports.Length != 1 || requirements.OpeningFile is not null)
                    throw new InvalidOperationException("历史原件要求与导入文件不一致。");
                await useCases.VerifyOriginalFilesAsync(originalId, [args[fixtureIndex + 1]], null, CancellationToken.None);
                try { await useCases.VerifyOriginalFilesAsync(originalId, [], null, CancellationToken.None);
                    throw new InvalidOperationException("缺少原件仍通过历史校验。"); }
                catch (CrsException) { }
                var replay = await useCases.ReplayAsync(originalId, CancellationToken.None);
                if (replay.ParentSnapshotId != originalId || replay.SnapshotId == originalId
                    || (await useCases.LoadAsync(originalId)).ParentSnapshotId is not null
                    || (await useCases.QueryHistoryAsync(1, 50)).TotalCount != 3)
                    throw new InvalidOperationException("复算未另存新运行或改写了原运行。");
                try { await useCases.ReplayAsync(originalId, cts.Token);
                    throw new InvalidOperationException("取消的复算仍执行。"); }
                catch (OperationCanceledException) { }
                if ((await useCases.QueryHistoryAsync(1, 50)).TotalCount != 3)
                    throw new InvalidOperationException("取消复算留下半成品历史。");
                // 实际窗口勾选两个券商的来源任务，验证汇总另存、导航和来源表格。
                var frozenRate = outcome.Result.Rates.Single(r => r.Currency == "USD");
                var annualIncome = new Income("ANNUAL-SECOND",2025,"USD",10,0);
                var annualSummary = TaxEngine.Calculate([annualIncome],[],new Dictionary<string,decimal>(),2025,(_,_)=>frozenRate.Value);
                var second = new CalculationResult { Year=2025,Broker="FUTU",SnapshotId="annual-source-futu",Summary=annualSummary,
                    CoveredAccounts=["ANNUAL-SECOND"],Rates=[frozenRate],TaxInputs=new(1,TaxEngine.PolicyVersion,[annualIncome],[],"FUTU"),
                    CalculationStatus=CalculationStatus.Completed,DataCompleteness=DataCompleteness.Confirmed,
                    ReconciliationStatus=ReconciliationStatus.Matched,UsageLabel=UsageLabel.ReviewReady,Reconciled=true,
                    EstimatedTopUpCny=annualSummary.SupplementTax };
                operations.Repository.Save(second);
                window.Navigate("history"); await shell.History.RefreshCommand.ExecuteAsync(null); await Task.Delay(400);
                shell.History.SelectableRows.Single(r=>r.Task.Id==originalId).IsIncluded=true;
                shell.History.SelectableRows.Single(r=>r.Task.Id==second.SnapshotId).IsIncluded=true;
                shell.History.OwnershipConfirmed=true;
                if (imagePath is not null) { window.UpdateLayout(); Capture(window,VariantPath(imagePath,"annual-selection")); }
                await shell.History.AggregateAnnualCommand.ExecuteAsync(null); await Task.Delay(500); window.UpdateLayout();
                if (shell.State.Result?.IsAnnualAggregate != true || shell.State.Result.AggregationSources.Count != 2
                    || shell.History.TotalCount != 5 || shell.History.AggregationSelection.Count != 0
                    || !shell.Results.TaxTables.Any(t=>t.Title=="年度汇总来源"))
                    throw new InvalidOperationException("窗口年度汇总未另存、清理选择或展示来源。");
                if (imagePath is not null) Capture(window,VariantPath(imagePath,"annual-tax"));
                if (bindingErrors.Errors.Count > 0) throw new InvalidOperationException("汇总绑定错误："+string.Join("\n",bindingErrors.Errors));
            }
            if(vault is not null && settings is not null)
            {
                // 所有业务检查完成后锁定隔离库，核验真实启动界面的绑定与绘制，不读取真实账户。
                vault.Lock(); var security=new VaultViewModel(vault,settings,new SmokeInteraction());
                var gate=new VaultWindow(security) {Owner=window}; gate.Show(); await Task.Delay(250); gate.UpdateLayout();
                if(security.ContinueCommand.CanExecute(null) || security.IsUnlocked) throw new InvalidOperationException("未解锁仍允许进入工作区。");
                if(security.ShowPasswordEntry || security.CreateCommand.CanExecute(null) || !security.VerifyCodeCommand.CanExecute(null)) throw new InvalidOperationException("本机日常手机登录仍显示主密码或创建入口。");
                if(security.ShowDirectoryEntry || ((FrameworkElement)gate.FindName("DirectoryPanel")).IsVisible) throw new InvalidOperationException("日常登录仍展示数据库位置。");
                if(imagePath is not null) Capture(gate,VariantPath(imagePath,"vault")); gate.Close();
                // 换机限制会话后再遇到系统锁屏，应能重复清理而不复用敏感模型。
                window.PrepareLock(); window.PrepareLock();
                if(window.DataContext is not null || shell.State.HasResult) throw new InvalidOperationException("锁定未清除敏感工作区。");
                if (gate.Title != ProductIdentity.SecurityAccessTitle)
                    throw new InvalidOperationException("锁定后未使用安全访问窗体。");
                if(bindingErrors.Errors.Count>0) throw new InvalidOperationException("保险库绑定出现错误。");
            }
        }
        finally { PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingErrors); }
    }
    private static string VariantPath(string path, string suffix) => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, System.IO.Path.GetFileNameWithoutExtension(path) + "-" + suffix + ".png");
    /// <summary>从已绘制的窗口查找控件，验证真实页面而非仅修改页面模型。</summary>
    private static T? FindVisual<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindVisual<T>(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
        return null;
    }
    private static async Task CheckRatesPageAsync(MainWindow window, ShellViewModel shell)
    {
        // 等导航动画结束，再验证首次加载、数值调整、输入和无数据年度。
        for (var attempt = 0; attempt < 80 && (!shell.State.IsIdle || shell.ExchangeRates.Rates.Count == 0); attempt++)
            await Task.Delay(100);
        window.UpdateLayout();
        Console.Error.WriteLine($"smoke: initial rates count={shell.ExchangeRates.Rates.Count}, idle={shell.State.IsIdle}, status={shell.ExchangeRates.RateStatus}");
        if (shell.ExchangeRates.Rates.Count == 0 || shell.ExchangeRates.Rates.Any(rate => rate.Year != 2025))
            throw new InvalidOperationException("汇率管理打开时未自动读取所选年度。");
        var page = FindVisual<Views.Pages.ExchangeRatesPage>(window)!;
        var yearInput = (Wpf.Ui.Controls.NumberBox)page.FindName("YearInput");
        yearInput.Focus();
        yearInput.SetCurrentValue(Wpf.Ui.Controls.NumberBox.ValueProperty, 2024d);
        if (shell.ExchangeRates.Year != 2024)
            throw new InvalidOperationException("修改汇率年度后未立即提交，读取会沿用旧年度。");
        await shell.ExchangeRates.RefreshCommand.ExecuteAsync(null);
        Console.Error.WriteLine($"smoke: selected rates count={shell.ExchangeRates.Rates.Count}");
        if (shell.ExchangeRates.Rates.Count == 0 || shell.ExchangeRates.Rates.Any(rate => rate.Year != 2024))
            throw new InvalidOperationException("汇率读取未使用修改后的年度。");
        var readButton = (Wpf.Ui.Controls.Button)page.FindName("ReadRatesButton");
        yearInput.Focus(); yearInput.Text = "2023";
        readButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await shell.ExchangeRates.RefreshCommand.ExecutionTask!;
        Console.Error.WriteLine($"smoke: typed year={shell.ExchangeRates.Year}, rates count={shell.ExchangeRates.Rates.Count}");
        if (shell.ExchangeRates.Year != 2023 || shell.ExchangeRates.Rates.Count == 0
            || shell.ExchangeRates.Rates.Any(rate => rate.Year != 2023))
            throw new InvalidOperationException("输入年度后点击更新未读取所选年度的汇率。");
        yearInput.SetCurrentValue(Wpf.Ui.Controls.NumberBox.ValueProperty, 2020d);
        await shell.ExchangeRates.RefreshCommand.ExecuteAsync(null);
        if (shell.ExchangeRates.Rates.Count != 0 || !shell.ExchangeRates.RateStatus.Contains("2020 年暂无可用汇率"))
            throw new InvalidOperationException("无数据年度没有清空汇率或明确提示。");
    }

    private static void Capture(Window window, string path)
    {
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);
        bitmap.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = System.IO.File.Create(path); encoder.Save(stream);
    }
    private sealed class BindingErrors : TraceListener
    {
        public List<string> Errors { get; } = [];
        public override void Write(string? message) { if (!string.IsNullOrWhiteSpace(message)) Errors.Add(message); }
        public override void WriteLine(string? message) => Write(message);
    }
}
internal sealed class SmokeInteraction : IUserInteraction
{
    public string[] PickFiles(string filter, bool multiple) => [];
    public string? SaveFile(string filter, string fileName) => null;
    public void ShowError(string message) => throw new InvalidOperationException(message);
    public void OpenFolder(string path) => throw new InvalidOperationException("合成检查不打开外部目录。");
}
