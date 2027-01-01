using CRS.Application;
using CRS.Application.Performance;
using CRS.Domain;
using CRS.Domain.Performance;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;
using LiveChartsCore.SkiaSharpView;

internal static class PerformanceInteractionChecks
{
    private static void CheckDashboardReturn()
    {
        var from=new DateOnly(2025,12,31);
        var end=new DateOnly(2026,2,3);
        var source=new PerformanceSource("fixture","1");
        ValuationSnapshot Nav(DateOnly day,decimal cash)=>new(day.ToString(), "A",
            new DateTimeOffset(day.ToDateTime(new TimeOnly(23,0)),TimeSpan.Zero),day,ValuationMoment.EndOfDay,
            [new("Cash","USD",cash)],source,PerformanceQuality.Verified,cash,"USD",true,true);
        var data=new PerformanceData {Accounts=[new("A","IBKR","合成","USD",from)],
            Valuations=[Nav(from,100),Nav(end,110),Nav(end.AddDays(1),500)],
            Coverage=[new("A",from,end,true,source,ExplainedProfit:10,Currency:"USD",Reviewed:true,IncomeComplete:true,CostsComplete:true)]};
        if(DashboardReturn.Read(data with {Coverage=[data.Coverage[0] with{ExplainedProfit=null}]},end,default).Rate!=null)
            throw new Exception("没有独立底稿的重建收益不得作为正式值");
        var verified=DashboardReturn.Read(data,end,default);
        if(verified.Rate!=0.1m || !verified.Period.Contains("USD"))throw new Exception("正式收益率口径错误 "+verified);
        if(DashboardReturn.Read(data with{Coverage=[]},end,default).Rate!=null ||
           DashboardReturn.Read(data with{Valuations=[Nav(end,110)]},end,default).Rate!=null ||
           DashboardReturn.Read(data with{Accounts=[..data.Accounts,new("B","FUTU","缺失","HKD",from)]},end,default).Rate!=null)
            throw new Exception("估值缺口不能显示正式收益率");
        var result=PerformanceCalculator.Calculate(data,new(["A"],from,end,"USD"));
        if(DashboardReturn.FromResult(result with { Metrics=[new("Twr","估算",0.1m,"比例",PerformanceQuality.Estimated,"")] },"",end).Rate!=null ||
           !DashboardReturn.FromResult(result with { Issues=[new("FX_MISSING","","","","","")] },"",end).Problem.Contains("汇率"))
            throw new Exception("估算或汇率异常未进入待核");
    }

    /// <summary>检查真实页面模型的边界、历史参数、取消和锁后清理，不访问用户真实资料。</summary>
    internal static async Task RunAsync()
    {
        CheckDashboardReturn();
        await CheckAccountOverviewAsync();
        await CheckAnnualAssetsAsync();
        var cases=new Cases();var interaction=new Interaction();var shell=new ShellViewModel(new FakeUseCases(),interaction,performance:cases,documentPassword:()=>"Synthetic-Encrypted-Password");var vm=shell.Performance;
        await vm.RefreshCommand.ExecuteAsync(null);vm.Currency="USD";vm.From=new(2024,12,31);vm.To=new(2025,12,31);
        vm.ManualAccount=vm.Accounts.Single();vm.NavDate=new(2025,6,30);vm.SecuritiesValue=10;vm.CashValue=20;vm.Receivable=3;vm.Liability=4;vm.Payable=5;vm.ManualSource="合成来源";vm.NavComplete=true;
        await vm.AddNavCommand.ExecuteAsync(null);
        if(cases.Valuation is not {AccountId:"A",Securities:10,Cash:20,Receivable:3,Liability:4,Payable:5,Complete:true,Source:"合成来源"} || vm.NavComplete)
            throw new Exception("净值表单未完整映射或成功后未清理确认。");
        cases.RejectValuation=true;interaction.ExpectedError="合成业务拒绝";vm.NavComplete=true;await vm.AddNavCommand.ExecuteAsync(null);
        if(!vm.NavComplete || interaction.LastError!="合成业务拒绝")throw new Exception("用例拒绝未展示或丢失输入确认。");
        cases.RejectValuation=false;interaction.ExpectedError=null;
        if(!vm.OnlineUpdatesAllowed || vm.Benchmark!="SSE" || !vm.Benchmarks.Contains("SPX") || vm.Accounts.Single().Alias.Contains("12345678") || !vm.Accounts.Single().Alias.Contains("5678") || vm.HasAccountDetails)throw new Exception("账户默认展示或联网基准不正确。");
        vm.RevealAccountCommand.Execute(vm.Accounts.Single());if(!vm.AccountDetails.Contains("12345678"))throw new Exception("无法主动查看完整账号。");
        vm.HideAccountDetailsCommand.Execute(null);if(vm.HasAccountDetails)throw new Exception("完整账号未收起。");
        await vm.CalculateCommand.ExecuteAsync(null);
        if(cases.MarketRequests!=1 || !cases.Forced || cases.LastBenchmark!="SSE")throw new Exception("重算未在线更新上证指数。");
        await vm.RefreshCurveCommand.ExecuteAsync(null);
        if(cases.MarketRequests!=2)throw new Exception("更新曲线绕过了联网请求。");
        if(vm.History.Any(h=>h.Scope.Contains("12345678")) || vm.Summary.Contains("12345678") || vm.AccountResults.Any(a=>a.AccountAlias.Contains("12345678")))throw new Exception("历史或汇总泄露完整账号。");
        if(!vm.Metrics.Any(m=>m.Value=="不可计算") || !vm.ExportCommand.CanExecute(null) || cases.Request?.AccountIds.Single()!="A")throw new Exception("绩效缺项或边界展示错误。");
        if(!vm.HasNetAssetsPoints || !vm.HasComparisonPoints)throw new Exception("有效曲线点未显示。");
        cases.FailMarket=true;await vm.CalculateCommand.ExecuteAsync(null);
        if(vm.HasComparisonPoints || vm.ExportCommand.CanExecute(null) || vm.Metrics.Count!=0 || !vm.ComparisonStatus.Contains("联网更新失败"))throw new Exception("联网失败仍沿用旧结果。");
        cases.FailMarket=false;await vm.CalculateCommand.ExecuteAsync(null);
        var summary=vm.Summary;await vm.RefreshCommand.ExecuteAsync(null);
        if(!vm.ExportCommand.CanExecute(null) || !vm.HasNetAssetsPoints || vm.Summary!=summary)throw new Exception("重新进入页面或刷新同一资料清空了刚计算的曲线。");
        vm.Currency="CNY";
        if(vm.HasNetAssetsPoints || !vm.NetAssetsStatus.Contains("更新曲线") || !vm.RefreshCurveCommand.CanExecute(null))throw new Exception("参数改变后只剩空坐标轴或无法直接重算。");
        await vm.RefreshCurveCommand.ExecuteAsync(null);
        if(cases.Request?.Currency!="CNY" || !vm.HasNetAssetsPoints)throw new Exception("更新曲线未重新计算失效结果。");
        cases.Data=cases.Data with{Coverage=[new("A",new(2024,12,31),new(2025,12,31),true,new("SYNTHETIC","coverage"))]};
        await vm.RefreshCommand.ExecuteAsync(null);await vm.CalculateCommand.ExecuteAsync(null);
        cases.Data=cases.Data with{Coverage=[cases.Data.Coverage.Single() with{ExternalFlowsComplete=false}]};
        await vm.RefreshCommand.ExecuteAsync(null);
        if(vm.ExportCommand.CanExecute(null) || vm.HasNetAssetsPoints)throw new Exception("同条数的覆盖证据变化未使当前结果失效。");
        await vm.CalculateCommand.ExecuteAsync(null);
        cases.CalculationGate=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldCalculation=vm.CalculateCommand.ExecuteAsync(null);vm.Currency="HKD";
        cases.CalculationGate.SetResult();await oldCalculation;cases.CalculationGate=null;
        if(vm.ExportCommand.CanExecute(null) || vm.Metrics.Count!=0 || vm.HasNetAssetsPoints)throw new Exception("旧任务结束覆盖了新参数。");
        await vm.CalculateCommand.ExecuteAsync(null);
        cases.CurveGate=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldCurve=vm.RefreshCurveCommand.ExecuteAsync(null);vm.Benchmark="HSI";
        cases.CurveGate.SetResult();await oldCurve;cases.CurveGate=null;
        if(vm.HasComparisonPoints)throw new Exception("旧指数任务覆盖了新指数选择。");
        cases.CalculationGate=new(TaskCreationOptions.RunContinuationsAsynchronously);
        oldCalculation=vm.CalculateCommand.ExecuteAsync(null);
        cases.Data=cases.Data with{Coverage=[cases.Data.Coverage.Single() with{ExternalFlowsComplete=true}]};
        cases.CalculationGate.SetResult();await oldCalculation;cases.CalculationGate=null;
        if(vm.ExportCommand.CanExecute(null))throw new Exception("旧输入任务在数据更新后仍作为当前结果展示。");
        await vm.CalculateCommand.ExecuteAsync(null);
        cases.LoadGate=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh=vm.RefreshCommand.ExecuteAsync(null);vm.Accounts.Single().Selected=false;
        cases.LoadGate.SetResult();await refresh;cases.LoadGate=null;
        if(vm.Accounts.Single().Selected || vm.ExportCommand.CanExecute(null))throw new Exception("刷新任务恢复了用户已取消的旧账户选择。");
        vm.Accounts.Single().Selected=true;await vm.CalculateCommand.ExecuteAsync(null);
        shell.Import.Year=2024;if(!vm.ExportCommand.CanExecute(null))throw new Exception("税务年度清掉独立绩效。");
        vm.Accounts.Single().Selected=false;if(vm.ExportCommand.CanExecute(null) || vm.CalculateCommand.CanExecute(null) || vm.Metrics.Count!=0)throw new Exception("范围改变沿用旧结果。");
        await vm.RefreshCommand.ExecuteAsync(null);if(vm.Accounts.Single().Selected)throw new Exception("刷新自动勾回已取消账户。");
        vm.Accounts.Single().Selected=true;await vm.CalculateCommand.ExecuteAsync(null);shell.State.IsBusy=true;
        if(vm.CalculateCommand.CanExecute(null) || vm.RefreshCommand.CanExecute(null) || vm.ExportCommand.CanExecute(null))throw new Exception("跨页忙碌门槛失效。");shell.State.IsBusy=false;
        vm.SelectedHistory=vm.History.Single();await vm.OpenHistoryCommand.ExecuteAsync(null);vm.Currency="HKD";await vm.OpenHistoryCommand.ExecuteAsync(null);
        if(!vm.Summary.Contains("USD"))throw new Exception("历史误用当前报告币种。");
        interaction.Consent=false;await vm.ExportCommand.ExecuteAsync(null);if(cases.Exports!=0)throw new Exception("未确认明文就导出。");
        interaction.Consent=true;await vm.ExportCommand.ExecuteAsync(null);if(cases.Exports!=1 || cases.Consent?.PlaintextConfirmed!=true || cases.Consent.TemporaryLocationConfirmed)throw new Exception("明文授权或 TEMP 策略失效。");
        await vm.ExportEncryptedCommand.ExecuteAsync(null);if(cases.Password!="Synthetic-Encrypted-Password")throw new Exception("加密导出密码传递/清理失败。");
        cases.Wait=true;var calculation=vm.CalculateCommand.ExecuteAsync(null);if(!shell.State.IsBusy)throw new Exception("未进入忙碌状态。");vm.CancelCommand.Execute(null);await calculation;
        if(shell.State.IsBusy || !shell.State.Status.Contains("取消"))throw new Exception("绩效取消没有恢复状态。");
        vm.RevealAccountCommand.Execute(vm.Accounts.Single());vm.ManualJson="synthetic-private";vm.ClearForLock();
        if(vm.HasAccountDetails || vm.OnlineUpdatesAllowed || cases.OnlineUpdatesAllowed)throw new Exception("锁定未撤销授权/清理主动查看信息。");
        if(vm.Accounts.Count!=0 || vm.History.Count!=0 || vm.Metrics.Count!=0 || vm.Events.Count!=0 || vm.Exposure.Count!=0 || vm.ManualJson!="" || vm.RefreshCommand.CanExecute(null))throw new Exception("锁定未清理敏感状态或仍可刷新。");
        Console.WriteLine("绩效界面通过：账户选择、缺项展示、税务隔离、参数失效、历史冻结、跨页忙碌、导出确认/密码清理、取消与锁定清理。");
    }

    private static async Task CheckAccountOverviewAsync()
    {
        var date = new DateOnly(2025, 1, 31);
        var source = new PerformanceSource("SYNTHETIC", "summary");
        ValuationSnapshot Snapshot(string id, string account, DateOnly day, params ValuationComponent[] components)
            => new(id, account, new(day.ToDateTime(new(23, 59)), TimeSpan.Zero), day, ValuationMoment.EndOfDay, components, source);

        var cases = new Cases
        {
            Data = new()
            {
                Accounts = [new("A", "IBKR", "合成账户 12345678", "USD", date),
                    new("B", "FUTU", "富途现金", "USD", date, Included:false, BaseCurrencyConfirmed:false),
                    new("C", "FUTU", "暂无资料", "HKD", date), new("D", "IBKR", "来源冲突", "USD", date),
                    new("E", "FUTU", "多币种账户", "HKD", date, BaseCurrencyConfirmed:false)],
                Valuations = [Snapshot("current", "A", date, new("Cash", "USD", 30), new("Cash", "HKD", 70), new("Security", "USD", 80), new("Liability", "USD", 10)),
                    Snapshot("old", "A", date.AddDays(-1), new ValuationComponent("Cash", "USD", 5)),
                    Snapshot("future", "A", DateOnly.MaxValue, new ValuationComponent("Cash", "USD", 999)),
                    Snapshot("zero", "B", date, new("Cash", "HKD", 0), new("Security", "HKD", null)),
                    Snapshot("conflict1", "D", date, new ValuationComponent("Cash", "USD", 1)),
                    Snapshot("conflict2", "D", date, new ValuationComponent("Cash", "USD", 2)),
                    Snapshot("mixed", "E", date, new("Cash", "HKD", 0), new("Cash", "USD", -10), new("Security", "USD", null))],
                Fx = [new("fx", "HKD", "USD", date, 0.1m, source)]
            }
        };
        cases.AccountOverviewValuations = cases.Data.Valuations.Select(v => v.Id == "mixed"
            ? v with { Components = [new("Cash", "HKD", 0), new("Cash", "USD", -10), new("Security", "USD", 25)] } : v).ToArray();
        var shell = new ShellViewModel(new FakeUseCases(), new Interaction(), performance:cases);
        var vm = shell.Performance;
        await vm.RefreshAccountBrokerSummaryAsync(CancellationToken.None);
        if (!vm.AccountBrokerSummary.Contains("盈透证券（IBKR） 2 个") || !vm.AccountBrokerSummary.Contains("富途证券 3 个"))
            throw new Exception("概览未按券商统计全部已导入账户。");
        if (!vm.DashboardFigures.Contains("••••••") || !vm.DashboardCoverage.Contains("3/5"))
            throw new Exception("概览未默认隐藏金额或覆盖缺口不准确。");
        vm.ToggleDashboardAmountsCommand.Execute(null);
        if (!vm.DashboardFigures.Contains("USD") || !vm.DashboardFigures.Contains("HKD") ||
            vm.DashboardFigures.Contains("••••••") || vm.DashboardFigures.Contains("12345678"))
            throw new Exception("概览金额未按币种分列或暴露账户号。");
        await vm.RefreshAccountBrokerSummaryAsync(default);
        if (!vm.DashboardFigures.Contains("••••••")) throw new Exception("刷新未重新隐藏金额。");
        vm.ResetDashboard();
        if (vm.ToggleDashboardAmountsCommand.CanExecute(null) || vm.DashboardFigures.Contains("USD"))
            throw new Exception("离开概览仍可恢复旧金额。");
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.Currency = "CNY";
        var rows = vm.AccountOverview;
        if (cases.MarketRequests != 0 || rows.Length != 5
            || rows.Single(a => a.Alias.Contains("5678")) is not { Broker: "盈透证券（IBKR）", Currency: "USD", NetAssets: 107, Cash: 37 } latest
            || latest.Date != date || latest.Alias.Contains("12345678")
            || rows.Single(a => a.Alias == "富途现金") is not { Broker: "富途证券", Currency: "HKD", NetAssets: null, Cash: 0 }
            || rows.Single(a => a.Alias == "暂无资料") is not { Date: null, Currency: null, NetAssets: null, Cash: null }
            || rows.Single(a => a.Alias == "来源冲突") is not { NetAssets: null, Cash: null })
            throw new Exception("账户汇总依赖了联网或当前选区，或未区分最新估值、真实零值、缺项与冲突。");
        var mixed = rows.Single(a => a.Alias == "多币种账户");
        if (!mixed.CashByCurrency.SequenceEqual([new("HKD", 0), new("USD", -10)])
            || !mixed.NetAssetsByCurrency.SequenceEqual([new("HKD", 0), new("USD", 15)])
            || !mixed.CashDisplay.Contains("USD") || !mixed.NetAssetsDisplay.Contains("HKD"))
            throw new Exception("多币种账户没有显示汇总专用估值和原币现金。");
        var totals = vm.AccountOverviewTotals;
        if (vm.ShowAccountsWithoutAmounts || vm.VisibleAccountOverview.Length != 3
            || !vm.VisibleAccountOverview.Any(a => a.Alias == "富途现金")
            || totals.Length != 2
            || totals.Single(t => t.Currency == "USD") is not { NetAssets: 122, NetAssetAccounts: 2, Cash: 27, CashAccounts: 2 }
            || totals.Single(t => t.Currency == "HKD") is not { NetAssets: 0, NetAssetAccounts: 1, Cash: 0, CashAccounts: 2 })
            throw new Exception("账户合计未按币种分别计算净资产和现金，或默认隐藏影响了真实零值。");
        vm.ShowAccountsWithoutAmounts = true;
        if (vm.VisibleAccountOverview.Length != rows.Length || !totals.SequenceEqual(vm.AccountOverviewTotals))
            throw new Exception("显示无金额账户改变了合计或遗漏账户。");
        vm.AccountOverview = [.. rows, new("盈透证券（IBKR）", "较早快照", date.AddDays(-1), "USD", null, 5)];
        if (vm.AccountOverviewTotals.Length != 3
            || vm.AccountOverviewTotals.Single(t => t.Date < date) is not { Currency: "USD", NetAssets: null, NetAssetAccounts: 0, Cash: 5 })
            throw new Exception("账户合计混用了不同估值日或把缺少净资产当成零。");
        vm.ClearForLock();
        if (vm.AccountOverview.Length != 0 || vm.AccountOverviewTotals.Length != 0 || vm.AccountBrokerSummary.Length != 0 || vm.ShowAccountsWithoutAmounts)
            throw new Exception("锁定未清理账户汇总和概览。");
    }

    private static async Task CheckAnnualAssetsAsync()
    {
        var year = CRS.Timing.BeijingClock.Today.Year;
        var oldest = new DateOnly(year - 4, 12, 31);
        var earlier = oldest.AddYears(2);
        var previous = earlier.AddYears(1);
        var current = new DateOnly(year, 1, 1);
        var source = new PerformanceSource("SYNTHETIC", "annual");
        ValuationSnapshot Snapshot(string account, DateOnly date, string currency, decimal amount)
            => new($"{account}-{date.DayNumber}", account, new(date.ToDateTime(new(23, 59)), TimeSpan.Zero),
                date, ValuationMoment.EndOfDay, [new("Cash", currency, amount)], source);
        var cases = new Cases
        {
            Data = new()
            {
                Accounts = [new("A", "IBKR", "盈透合成账户", "USD", oldest),
                    new("B", "FUTU", "富途合成账户", "HKD", oldest), new("C", "FUTU", "新账户", "HKD", current.AddDays(1))],
                Valuations = [Snapshot("A", oldest, "USD", 10), Snapshot("B", oldest, "HKD", 20),
                    Snapshot("A", earlier, "USD", 20), Snapshot("B", earlier, "HKD", -10),
                    Snapshot("A", previous, "USD", 30), Snapshot("B", previous, "JPY", 0),
                    Snapshot("A", current, "USD", 40)],
                Fx = [new("local", "USD", "CNY", previous, 7.1m, source)]
            }
        };
        cases.AccountOverviewValuations = cases.Data.Valuations.Select(v => v.Id == $"B-{oldest.DayNumber}"
            ? v with { Components = [new("Cash", "HKD", 30)] } : v).ToArray();
        var vm = new ShellViewModel(new FakeUseCases(), new Interaction(), performance: cases).Performance;
        await vm.RefreshCommand.ExecuteAsync(null);
        if (!vm.HasAnnualRateGaps || vm.LatestAssetAmount != "—" || vm.ToggleLatestAssetAmountCommand.CanExecute(null)
            || !vm.LatestAssetCaption.Contains($"{current:yyyy-MM-dd} 日末")
            || cases.MarketRequests != 0)
            throw new Exception("年度资产未区分缺汇率与估值缺失，或刷新触发了行情请求。");

        cases.CachedValuationRates = new[] { oldest, earlier, previous, current }.SelectMany(date =>
            new PerformanceFx[] { new($"usd-{date.DayNumber}", "USD", "CNY", date, 7, source),
                new($"hkd-{date.DayNumber}", "HKD", "CNY", date, 1, source) }).ToArray();
        await vm.RefreshCommand.ExecuteAsync(null);
        var totals = vm.AnnualAssetsChart.Series.OfType<LineSeries<decimal?>>().Single();
        var futu = vm.AnnualAssetsChart.Series.OfType<StackedColumnSeries<decimal?>>().Single(s => s.Name == "富途证券");
        if (totals.Values?.SequenceEqual([100m, null, 130m, 213m, null]) != true || !totals.EnableNullSplitting
            || futu.Values?.SequenceEqual([30m, null, -10m, 0m, null]) != true
            || vm.AnnualAssetRows[0] is not { Date: var latestDate, CoveredCny: 280m, CoveredAccounts: 1, ExpectedAccounts: 2 }
            || latestDate != current || !vm.AnnualAssetRows[0].Coverage.Contains("富途证券缺同日完整估值")
            || vm.AnnualAssetRows[^2] is not { Date: null, CoveredCny: null }
            || vm.LatestAssetAmount != "¥ ••••••" || !vm.LatestAssetCaption.Contains("部分覆盖"))
            throw new Exception("年度资产未使用归档日末估值、原币折算和同日覆盖，或未保留真实零值及缺年断点。");
        vm.ToggleLatestAssetAmountCommand.Execute(null);
        if (vm.LatestAssetAmount != $"¥ {280m:N2}")
            throw new Exception("主动显示后未呈现最新净资产金额。");
        vm.ClearForLock();
        if (vm.HasAnnualAssetPoints || vm.AnnualAssetRows.Length > 0 || vm.ShowLatestAssetAmount || vm.LatestAssetAmount != "—")
            throw new Exception("锁定后仍保留年度资产资料。");
    }

    private sealed class Interaction:IUserInteraction
    {
        public bool Consent;
        public bool ConfirmPlaintextExport()=>Consent;
        public string[] PickFiles(string filter,bool multiple)=>[];
        public string? SaveFile(string filter,string name)=>"synthetic-output";
        public string? ExpectedError,LastError;
        public void ShowError(string message){if(message!=ExpectedError && !message.Contains("synthetic network failure"))throw new Exception(message);LastError=message;}
        public void OpenFolder(string path){}
    }
    internal sealed class Cases:IPerformanceUseCases
    {
        public PerformanceData Data=new(){Accounts=[new("A","IBKR","合成账户","USD",new(2024,12,31))]};
        public ValuationSnapshot[]? AccountOverviewValuations;
        public PerformanceFx[] CachedValuationRates = [];
        public Task<PerformanceFx[]> ReadCachedValuationRatesAsync(DateOnly[] dates, CancellationToken cancellation=default)
            => Task.FromResult(CachedValuationRates.Where(f => dates.Contains(f.Date)).ToArray());
        private readonly PerformanceRun run=new("0123456789abcdef",null,DateTimeOffset.UtcNow,"synthetic",new(),new("Performance.v1",new(["A"],new(2024,12,31),new(2025,12,31),"USD"),[new("Twr","TWR",null,"比例",PerformanceQuality.InsufficientData,"缺净值")],[],[],[new("合成账户","IBKR",null,null,null,null,null,null,"USD")],[],new(2024,12,31)));
        public PerformanceRequest? Request;public bool Wait;public int Exports;public SensitiveExportConsent? Consent;public string Password="";
        public bool OnlineUpdatesAllowed {get;private set;}
        public int MarketRequests;public bool FailMarket;public bool Forced;public string LastBenchmark="";
        public bool SetOnlineUpdatesAllowed(bool authorized)=>OnlineUpdatesAllowed=authorized;
        public Task<bool> FetchBenchmarkAsync(string symbol,PerformanceRequest request,CancellationToken cancellation=default,bool force=false){if(FailMarket)throw new CrsException("synthetic network failure");MarketRequests++;Forced=force;LastBenchmark=symbol;return Task.FromResult(false);}
        public TaskCompletionSource? CalculationGate,CurveGate,LoadGate;
        public async Task<PerformanceCurve> CurveAsync(string id,string benchmark,CancellationToken cancellation=default)
        {if(CurveGate is not null)await CurveGate.Task;return new PerformanceCurve([new(new(2024,12,31),100,null,100),new(new(2025,12,31),110,null,112)],benchmark,"合成曲线");}
        public async Task<PerformanceWorkspace> LoadAsync(CancellationToken cancellation=default)
        {if(LoadGate is not null)await LoadGate.Task;return new PerformanceWorkspace(Data,[],[new(run.Id,run.CreatedAt,run.Result.Request.From,run.Result.Request.To,"USD","合成账户 12345678","synthetic")]){AccountIdentities=[new("A","合成开户姓名","12345678")],AccountOverviewValuations=AccountOverviewValuations};}
        public Task<bool> ImportAsync(string path,string broker,CancellationToken cancellation=default)=>Task.FromResult(true);
        public Task<bool> ImportManualAsync(string json,CancellationToken cancellation=default)=>Task.FromResult(true);
        public Task<bool> AddAccountAsync(ManualPerformanceAccount input,CancellationToken cancellation=default)=>Task.FromResult(true);
        public Task<bool> AddEventAsync(ManualPerformanceEvent input,CancellationToken cancellation=default)=>Task.FromResult(true);
        public ManualPerformanceValuation? Valuation;public bool RejectValuation;
        public Task<bool> AddValuationAsync(ManualPerformanceValuation input,CancellationToken cancellation=default)
        {if(RejectValuation)throw new CrsException("合成业务拒绝");Valuation=input;return Task.FromResult(true);}
        public Task<bool> ConfirmCoverageAsync(ManualPerformanceCoverage input,CancellationToken cancellation=default)=>Task.FromResult(true);
        public Task SavePortfolioAsync(InvestmentPortfolio portfolio,CancellationToken cancellation=default)=>Task.CompletedTask;
        public Task RenameAccountAsync(string id,string alias,CancellationToken cancellation=default)=>Task.CompletedTask;
        public Task ConfirmBaseCurrencyAsync(string id,string currency,CancellationToken cancellation=default)=>Task.CompletedTask;
        public Task SetSourceIncludedAsync(string hash,bool included,string reason,CancellationToken cancellation=default)=>Task.CompletedTask;
        public Task ReviseClassificationAsync(string eventId,InvestmentEventKind kind,bool confirmed,string reason,CancellationToken cancellation=default)=>Task.CompletedTask;
        public Task ConfirmTransferAsync(string outgoingId,string incomingId,decimal tolerance,string reason,string toleranceCurrency="CNY",CancellationToken cancellation=default)=>Task.CompletedTask;
        public async Task<PerformanceRun> CalculateAsync(PerformanceRequest request,CancellationToken cancellation=default)
        {Request=request;var input=Data;if(Wait)await Task.Delay(Timeout.Infinite,cancellation);if(CalculationGate is not null)await CalculationGate.Task;return run with{Input=input,InputHash=PerformanceSnapshot.Identity(input),Result=run.Result with{Request=request}};}
        public Task<PerformanceRun> OpenRunAsync(string id,CancellationToken cancellation=default)=>Task.FromResult(run);
        public Task<PerformanceRun> ReplayAsync(string id,CancellationToken cancellation=default)=>Task.FromResult(run);
        public Task ExportAsync(string id,string path,bool encrypted,string password,SensitiveExportConsent? consent=null,CancellationToken cancellation=default){Exports++;Consent=consent;Password=password;return Task.CompletedTask;}
    }
}
