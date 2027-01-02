using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using CRS.Application;
using CRS.DesktopClient.Views;
using CRS.DesktopClient.Views.Pages;
using CRS.DesktopClient.Views.Settings;
using CRS.DesktopClient.ViewModels;
using CRS.Infrastructure;
using CRS.ExchangeRates;
using CRS.Domain;
using CRS.Worker.Ipc;

internal static partial class WorkspaceWindowChecks
{
    private sealed class YearCases : FakeUseCases
    {
        public readonly List<(int Year, bool Refresh)> Reads = [];
        public override Task<List<AppliedRate>> RatesAsync(int year, bool refresh)
        {
            Reads.Add((year, refresh));
            return Task.FromResult<List<AppliedRate>>([new(year,"USD",7,"测试","","",null,null,false,true)]);
        }
    }

    internal static async Task SettlementMaskAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var shell = new ShellViewModel(new YearCases(),new SilentInteraction(),new SettingsViewChecks.Settings());
        var window = new MainWindow(shell,false,()=>true,_=>{})
            { Width=1040, Height=700, ShowActivated=false, ShowInTaskbar=false, Opacity=0 };
        async Task Settle() => await window.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        try
        {
            window.Show();
            await Settle();
            if (!window.Navigate("accounts")) throw new Exception("账户导航失败");
            await Settle();
            var page = Find<InvestmentAccountsPage>(window)!;
            var vm = shell.Accounts;
            vm.Display(await AccountReports.FileAsync("tests/fixtures/ibkr_activity.xml",default));
            var tabs = (TabControl)page.FindName("Details");
            tabs.SelectedItem = page.FindName("SettlementTab");
            var grid = (DataGrid)page.FindName("SettlementGrid");
            var eye = (ToggleButton)page.FindName("AmountVisibility");
            var peer = UIElementAutomationPeer.CreatePeerForElement(eye)!;
            var toggle = (IToggleProvider)peer.GetPattern(PatternInterface.Toggle)!;
            await Settle();
            if (!vm.Hidden || grid.Items.Count!=2 || grid.FrozenColumnCount!=2 ||
                grid.ClipboardCopyMode!=DataGridClipboardCopyMode.None)
                throw new Exception("对账明细默认遮罩或表格保护异常");
            foreach (var width in new[]{1040,1280})
            {
                window.Width=width;
                window.Height=width==1040?700:800;
                grid.SelectedIndex=1;
                await Settle();
                var picked = vm.SelectedSettlement ?? throw new Exception("对账行选择失败");
                foreach (var hidden in new[]{false,true})
                {
                    toggle.Toggle();
                    await Settle();
                    var selected = vm.SelectedSettlement;
                    if (selected is null || selected.Time!=picked.Time || selected.Side!=picked.Side ||
                        grid.SelectedIndex!=1 || !ReferenceEquals(grid.SelectedItem,selected))
                        throw new Exception("切换金额遮罩丢失原核对行");
                    var evidence=DatePickerStyleChecks.Descendants(page).OfType<TextBlock>()
                        .Single(t=>t.IsVisible && t.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path=="SelectedSettlement.Evidence");
                    if (vm.Hidden!=hidden || peer.GetName()!=(hidden?"显示金额和数量":"隐藏金额和数量") ||
                        evidence.Text!=selected.Evidence || string.IsNullOrEmpty(evidence.Text) ||
                        evidence.Text.Contains("••••")!=hidden || vm.SettlementRows.Any(r=>
                            new[]{r.Expected,r.Gross,r.Actual,r.Fee,r.Evidence}.Any(t=>t.Contains("••••")!=hidden)))
                        throw new Exception("核对依据、金额列或金额开关状态不一致");
                }
                Capture(window,Path.Combine(directory,$"settlement-hidden-{width}.png"));
                Console.WriteLine($"PASS {width} DIP 核对明细：UIA 显示和隐藏后保持第二行，金额、费用、依据和提示同步。");
            }
            vm.SettlementSearch="NO_MATCH";
            await Settle();
            if (vm.SelectedSettlement!=null || grid.Items.Count!=0) throw new Exception("筛选后仍显示旧依据");
            vm.Hidden=false;
            if (!window.Navigate("history")) throw new Exception("离开账户页失败");
            await Settle();
            if (!vm.Hidden || page.IsLoaded) throw new Exception("离开时未重新遮罩");
            Console.WriteLine("PASS 筛选清除旧依据，离开投资账户自动恢复遮罩。");
        }
        finally { window.Close(); }
    }

    internal static async Task AccountsAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var vault = new VaultInteractionChecks.FakeVault();
        await vault.CompleteEnrollmentAsync(true);
        var cases = new YearCases();
        var shell = new ShellViewModel(cases,new SilentInteraction(),new SettingsViewChecks.Settings(),vault);
        var window = new MainWindow(shell,startWorkspace:false,readPane:()=>null,savePane:_=>{}){Width=1280,Height=800,ShowActivated=false};
        window.Show();
        window.IsNavigationExpanded = true;
        try
        {
            // 首次启动时等待导航控件模板加载完毕，再等待账户页完成布局。
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (!window.Navigate("rates")) throw new Exception("无法打开汇率页");
            await Task.Delay(350);
            var yearPage=Find<ExchangeRatesPage>(window)!;
            var yearInput=(Wpf.Ui.Controls.NumberBox)yearPage.FindName("YearInput");
            await shell.ExchangeRates.PendingRead;
            cases.Reads.Clear();
            yearInput.SetCurrentValue(Wpf.Ui.Controls.NumberBox.ValueProperty,2018d);
            yearInput.SetCurrentValue(Wpf.Ui.Controls.NumberBox.ValueProperty,2019d);
            await shell.ExchangeRates.PendingRead;
            if (!cases.Reads.SequenceEqual([(2019,false)]) || shell.ExchangeRates.Rates.Single().Year!=2019 ||
                ((DataGrid)yearPage.FindName("RateRows")).Items.Count!=1) throw new Exception("切换年度没有自动显示最后选中的资料");
            yearInput.SetCurrentValue(Wpf.Ui.Controls.NumberBox.ValueProperty,2020d);
            await shell.ExchangeRates.RefreshCommand.ExecuteAsync(null);
            await shell.ExchangeRates.PendingRead;
            if (!cases.Reads.SequenceEqual([(2019,false),(2020,true)])) throw new Exception("显式更新重复触发年度查询");
            if (!window.Navigate("accounts")) throw new Exception("无法打开投资账户");
            var deadline=System.Diagnostics.Stopwatch.StartNew();
            while (Find<InvestmentAccountsPage>(window) is not {IsLoaded:true,ActualWidth:>0} && deadline.ElapsedMilliseconds<10000)
                await Task.Delay(100);
            var page = Find<InvestmentAccountsPage>(window) ?? throw new Exception("账户页面未加载，当前页 "+Find<Page>(window)?.GetType().Name);
            var vm=shell.Accounts;
            if (!vm.Hidden) throw new Exception("投资账户首次打开未遮罩");
            vm.Hidden=false;
            if (!window.Navigate("rates")) throw new Exception("无法离开投资账户");
            await Task.Delay(350);
            if (page.IsLoaded || !vm.Hidden) throw new Exception("离开投资账户未收起金额");
            if (!window.Navigate("accounts")) throw new Exception("无法重入投资账户");
            await Task.Delay(450);
            page=Find<InvestmentAccountsPage>(window) ?? throw new Exception("未返回投资账户");
            if (!vm.Hidden) throw new Exception("重入账户沿用上次明文");
            var ibkr=(await AccountReports.FileAsync("tests/fixtures/ibkr_activity.xml",default)).Single();
            var flexChecks=AccountReconciliation.Calculate(ibkr).Checks;
            if (flexChecks.Length!=2 || flexChecks.Any(c=>c.Status!="报表相符" || !c.ReportOnly) ||
                flexChecks.Sum(c=>c.Expected)!=496) throw new Exception("IBKR 成交净额核对错误");
            var futu=await AccountReports.FileAsync("tests/fixtures/futu_performance.xlsx",default);
            if (ibkr.Label.Contains("UTEST001") || ibkr.Lines.Count(x=>x.Section=="成交")!=2 ||
                !futu.Any(a=>a.Lines.Any(l=>l.Section=="成交"))) throw new Exception("报表解析异常");
            vm.Display([ibkr,..futu]);
            if (vm.Overview.Length != futu.Length+1 || vm.Trades.Length<=2) throw new Exception("双券商汇总缺失");
            var tabs=(TabControl)page.FindName("Details");
            await Task.Delay(350);
            Capture(window,Path.Combine(directory,"accounts.png"));
            tabs.SelectedItem=page.FindName("HistoryTab");
            window.Width=1040;
            window.Height=700;
            await Task.Delay(400);
            var grid=(DataGrid)page.FindName("TradesGrid");
            if (!grid.IsVisible || grid.Items.Count!=vm.Trades.Length) throw new Exception("交易表格未绑定");
            Capture(window,Path.Combine(directory,"trades.png"));
            await CheckDisplayAsync(window, new CRS.DesktopClient.Styles.HighContrastPalette(), directory, "accounts");
            if (tabs.Items.Count != 9) throw new Exception("投资账户页签缺失");
            foreach (TabItem tab in tabs.Items)
            {
                tabs.SelectedItem = tab;
                await Settle(window);
                var table = Find<DataGrid>(tabs) ?? throw new Exception($"缺少账户表格 {tab.Header}");
                int frozen = tab.Name is "SettlementTab" or "QuantityTab" ? 2 : 1;
                if (!tab.IsVisible || !tab.IsTabStop || !table.IsReadOnly || !table.IsVisible ||
                    table.ActualHeight < 80 || table.FrozenColumnCount != frozen ||
                    table.ClipboardCopyMode != DataGridClipboardCopyMode.None || !vm.Hidden)
                    throw new Exception($"账户页签布局、冻结列或遮罩异常 {tab.Header} {table.ActualHeight}");
            }
            tabs.SelectedItem = page.FindName("HistoryTab");
            await Settle(window);
            window.IsNavigationExpanded = false;
            await Settle(window);
            Capture(window,Path.Combine(directory,"accounts-compact.png"));
            Console.WriteLine("PASS 账户九个页签最小窗口、只读、冻结列和遮罩");
            vm.Scope=vm.Scopes[1];
            if (vm.Trades.Length!=2 || vm.Movements.Length!=6 || vm.Trades.Any(x=>x.Account!=ibkr.Label))
                throw new Exception("账户过滤错误");
            var eye=(ToggleButton)page.FindName("AmountVisibility");
            var toggle=(IToggleProvider)new ToggleButtonAutomationPeer(eye).GetPattern(PatternInterface.Toggle)!;
            if (!eye.IsChecked.GetValueOrDefault() || !vm.Hidden || !Equals(eye.ToolTip,"显示金额和数量") ||
                vm.Trades.Any(x=>x.Quantity!="••••" || x.Price!="••••") || grid.ClipboardCopyMode!=DataGridClipboardCopyMode.None)
                throw new Exception("金额遮罩错误");
            Capture(window,Path.Combine(directory,"hidden.png"));
            toggle.Toggle();
            if (vm.Hidden || !Equals(eye.ToolTip,"隐藏金额和数量") || vm.Trades.Any(x=>x.Price=="••••"))
                throw new Exception("小眼睛未恢复金额");
            Console.WriteLine("PASS 投资账户首屏、离开重入、异步载入与账户切换默认遮罩，主动显示后可查看");
            var manage=(Button)page.FindName("ManageAccounts");
            manage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(150);
            if (!manage.ContextMenu.IsOpen || !((MenuItem)manage.ContextMenu.Items[3]).IsVisible)
                throw new Exception("账户管理菜单不可用");
            manage.ContextMenu.IsOpen=false;
            var day=ibkr.To;
            var a=ibkr with {Currency="USD",NetAssets=10000,Coverage="已读取报表",
                Rates=[new(day,"USD","CNY",7m,"IBKR"),new(day,"HKD","CNY",0.875m,"IBKR")],
                Lines=[..ibkr.Lines,new("持仓","DEMO","STK NASDAQ","USD",20,Value:2000),new("余额","","期末现金","USD",Value:8000)]};
            var b=ibkr with {Key="futu-api",Source="富途 API",Label="富途 ••••9001",Currency="USD",NetAssets=15000,
                Coverage="现金折美元",Lines=[new("持仓","US.DEMO","LONG STOCK","USD",30,Value:3000),
                new("持仓","HK.00700","LONG STOCK","HKD",100,Value:40000),new("余额","","现金折合","USD",Value:7000),
                new("成交","US.DEMO","BUY OK","USD",30,100,Time:"2025-01-01 13:30:00")]};
            vm.ReadValuationQuote=(date,_)=>Task.FromResult<CentralParityQuote?>(new(date.AddDays(1),7m,.875m));
            await vm.LoadRatesAsync([a,b],default);
            vm.Display([a,b]);
            if (vm.Rates.Any(x=>x.Rate!="—" || x.QuoteDate!="—")) throw new Exception("误用了未来报价或券商汇率");
            var reads=0;
            vm.ReadValuationQuote=(date,_)=>{reads++;return Task.FromResult<CentralParityQuote?>(new(date.AddDays(-1),7m,.875m));};
            await vm.LoadRatesAsync([a,b],default);
            vm.Display([a,b]);
            if (reads!=1 || vm.Rates.Any(x=>x.QuoteDate!=day.AddDays(-1).ToString("yyyy-MM-dd"))) throw new Exception("资产日未合并查询或报价日期错误");
            if (vm.Net!="CNY 175,000.00" || vm.Securities!="CNY 70,000.00" || vm.Cash!="CNY 105,000.00" ||
                vm.Combined.Single(x=>x.Symbol=="US.DEMO") is not {Quantity:"50.00",Report:"CNY 35,000.00"})
                throw new Exception("跨账户折算或数量错误");
            tabs.SelectedIndex=1;
            window.Width=1280;
            await Task.Delay(350);
            if (((DataGrid)page.FindName("CombinedGrid")).Items.Count!=2) throw new Exception("合并持仓表格未绑定");
            Capture(window,Path.Combine(directory,"combined.png"));
            toggle.Toggle();
            await Task.Delay(250);
            Capture(window,Path.Combine(directory,"combined-hidden.png"));
            toggle.Toggle();
            tabs.SelectedItem=page.FindName("HistoryTab");
            await Task.Delay(350);
            Capture(window,Path.Combine(directory,"history.png"));
            vm.Currency="USD";
            if (vm.Net!="USD 25,000.00" || vm.Securities!="USD 10,000.00" ||
                vm.Positions.Single(x=>x.Symbol=="HK.00700").Converted!="USD 5,000.00") throw new Exception("切换报告币失败");
            vm.Search="us.demo";
            if (vm.Trades.Length!=1) throw new Exception("代码过滤错误");
            vm.HistoryFrom=new DateTime(2025,1,2);
            if (vm.Trades.Length!=0) throw new Exception("日期过滤错误");
            vm.ClearHistoryFilterCommand.Execute(null);
            if (vm.Trades.Length!=3 || vm.Trades.Last().Source!="富途 API") throw new Exception("历史合并排序错误");
            toggle.Toggle();
            if (vm.Net!="••••" || vm.Cash!="••••" || vm.Securities!="••••" ||
                vm.Combined.Any(x=>x.Quantity!="••••" || x.Report!="••••" || x.Weight!="••••")) throw new Exception("合并持仓遮罩错误");
            toggle.Toggle();
            vm.Currency="CNY";
            vm.Display([a,b with {To=day.AddDays(-1)}]);
            if (!vm.Net.Contains("小计") || vm.Combined.Any(x=>x.Weight!="—")) throw new Exception("异日或缺率误报");
            vm.Display([a,b,..futu]);
            if (!vm.CanLink || !vm.ValuationHint.Contains("待关联")) throw new Exception("未关联年报重复合计");
            tabs.SelectedIndex=6;
            window.Width=1040;
            await Task.Delay(350);
            vm.ReadValuationQuote=(date,_)=>Task.FromResult<CentralParityQuote?>(new(date,7.1m,.875m));
            await vm.LoadRatesAsync([a,b],default);
            await vm.SaveCurrencyCommand.ExecuteAsync(null);
            if (!vm.Net.StartsWith("CNY 177,500.00") || vault.AccountOptions.Rates.Length!=0) throw new Exception("官方汇率未生效或写入账户");
            await Task.Delay(450);
            var rates=(DataGrid)page.FindName("RatesGrid");
            if (!rates.IsVisible || rates.Items.Count!=vm.Rates.Length ||
                !rates.Items.OfType<ValuationRateRow>().Any(r=>r.Source=="官方中间价" && r.QuoteDate==r.Date && r.Rate=="7.1"))
                throw new Exception("汇率表格未正确绑定");
            Capture(window,Path.Combine(directory,"rates.png"));
            vm.ApiAccount=vm.ApiAccounts.Last();
            await vm.LinkCommand.ExecuteAsync(null);
            if (!vm.ValuationHint.Contains("已关联") || vault.AccountOptions.FileLinks.Count!=1) throw new Exception("账户关联未保存");
            var linkedFile=futu.Single(f=>vault.AccountOptions.FileLinks.ContainsKey(f.Key));
            var cutoff=new DateOnly(2025,12,31);
            // 保留测试年报的真实解析结果，验证市场、品类与方向能和接口行对齐。
            vm.Display([linkedFile,b with {To=cutoff,Lines=[
                new("成交","US.DEMO","BUY OK","USD",10,100,Time:"2025-01-02 10:00:00",Market:"US"),
                new("持仓","US.DEMO","LONG STOCK","USD",10)]}]);
            vm.Scope=vm.Scopes[1];
            if (vm.QuantityRows.Length!=2 || vm.QuantityRows.Any(r=>r is not {Result:"数量相符",Difference:"0.00"}))
                throw new Exception("解析后的年报成交和持仓无法与 API 对齐");
            var buy=new AccountLine("成交","US.TEST","BUY OK","USD",40,10,Time:"2025-12-29 10:00:00",Market:"US");
            var sell=buy with {Kind="SELL OK",Quantity=20,Time="2025-12-29 11:00:00"};
            vm.Display([a,b with {To=cutoff,Lines=[
                buy,buy with {Quantity=60,Time="2025-12-29 10:03:00"},sell,
                new("持仓","HK.00700","LONG STOCK","HKD",100,Market:"HK"),
                new("成交","HK.00388","BUY OK","HKD",50,Time:"2025-12-30",Market:"HK")]},
                linkedFile with {To=cutoff,FileYears=[2025],HistoryOnly=false,Coverage="年度文件",Lines=[
                    buy with {Symbol="TEST",Kind="BUY",Quantity=90},sell with {Symbol="TEST",Kind="SELL"},
                    new("持仓","700","港股","HKD",90,Market:"港股")]}]);
            tabs.SelectedItem=page.FindName("QuantityTab");
            await Task.Delay(350);
            var quantityGrid=(DataGrid)page.FindName("QuantityGrid");
            quantityGrid.SelectedItem=vm.QuantityRows.Single(r=>r.Symbol=="US.TEST" && r.Category=="买入");
            await Task.Delay(250);
            if (!quantityGrid.IsVisible || quantityGrid.Items.Count!=4 || quantityGrid.ClipboardCopyMode!=DataGridClipboardCopyMode.None ||
                vm.SelectedQuantity is not {Difference:"+10.00",Annual:"90.00",Api:"100.00"} ||
                !vm.AnnualEvidence.Contains("90.00") || !vm.ApiEvidence.Contains("40.00") ||
                !vm.ApiEvidence.Contains("60.00") || !vm.ValuationHint.Contains("2 组数量差异"))
                throw new Exception("数量差异或两侧明细未绑定");
            Capture(window,Path.Combine(directory,"quantity.png"));
            toggle.Toggle();
            if (vm.SelectedQuantity is not {Category:"买入",Difference:"••••"} || !vm.ApiEvidence.Contains("••••"))
                throw new Exception("隐藏股数时丢失选中明细");
            toggle.Toggle();
            vm.QuantitySearch="test";
            vm.QuantityReviewOnly=true;
            if (vm.QuantityRows is not [{Category:"买入"}]) throw new Exception("数量搜索和待核筛选错误");
            toggle.Toggle();
            if (vm.QuantityRows is not [{Annual:"••••",Api:"••••",Difference:"••••"}] ||
                !vm.ApiEvidence.Contains("••••") || vm.ApiEvidence.Contains("40.00") || vm.AnnualEvidence.Contains("90.00"))
                throw new Exception("数量及明细未遮罩");
            toggle.Toggle();
            vm.QuantitySearch="";
            vm.QuantityType="持仓";
            if (vm.QuantityRows is not [{Symbol:"HK.00700",Difference:"+10.00"}]) throw new Exception("持仓筛选错误");
            vm.Scope=vm.Scopes[1];
            if (vm.QuantityRows.Length!=0 || vm.SelectedQuantity!=null || vm.ApiEvidence!="" || vm.AnnualEvidence!="")
                throw new Exception("无关账户残留数量明细");
            vm.QuantityType="全部类型";
            vm.QuantityReviewOnly=false;
            vm.Scope=vm.Scopes[2];
            if (vm.QuantityRows.Length!=4) throw new Exception("单选接口账户无法回看关联明细");
            vm.Scope=vm.Scopes[0];
            tabs.SelectedIndex=6;
            vm.Display([b with {To=cutoff,Lines=[buy with {Quantity=39.999999999m}]},
                linkedFile with {To=cutoff,FileYears=[2025],HistoryOnly=false,Coverage="年度文件",Lines=[buy]}]);
            if (vm.QuantityRows is not [{Difference:"-0.000000001"}]) throw new Exception("碎股差额丢失精度");
            Console.WriteLine("PASS WPF 合并前原始数量、拆单证据、碎股精度、类型筛选、范围隔离与遮罩");
            var settings = new SettingsWindow(shell.Settings!){ Owner=window,ShowActivated=false };
            shell.Settings!.SelectedSection=shell.Settings.Sections.Single(s=>s.Key=="financial-data");
            settings.SelectAccount("IBKR");
            settings.Show();
            await Task.Delay(450);
            var financial=(FinancialDataSettingsView)settings.FindName("FinancialDataSection");
            var input=(PasswordBox)financial.FindName("IbkrToken");
            var query=(TextBox)financial.FindName("IbkrQuery");
            if (!input.IsVisible) throw new Exception("IBKR 设置不可见");
            query.Text="123456";
            input.Password="testtoken123456";
            var save=(Button)financial.FindName("IbkrSave");
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(350);
            if (input.Password.Length!=0 || vault.IbkrFlexCredential?.QueryId!="123456" || shell.Import.QueryId!="123456")
                throw new Exception("IBKR 设置未同步导入");
            Capture(settings,Path.Combine(directory,"ibkr.png"));
            settings.SelectAccount("FUTU");
            await Task.Delay(450);
            var key=(PasswordBox)financial.FindName("FutuAppKey");
            if (((TabControl)financial.FindName("Providers")).Items.Count!=3 || !key.IsVisible ||
                !((CheckBox)financial.FindName("TradeEnabled")).IsVisible || !((CheckBox)financial.FindName("FutuEnabled")).IsVisible)
                throw new Exception("富途行情和账户设置未合并");
            Capture(settings,Path.Combine(directory,"futu.png"));
            var choice=(ComboBox)financial.FindName("KeyChoice");
            if (choice.IsVisible)
            {
                var saveFutu=(Button)financial.FindName("FutuSave");
                if (choice.SelectedIndex!=0 || saveFutu.IsEnabled || key.IsEnabled) throw new Exception("旧公钥不应自动选中");
                choice.SelectedIndex=1;
                if (!saveFutu.IsEnabled || !key.IsEnabled) throw new Exception("选择行情公钥后不能编辑");
                key.Password="fixture";
                choice.SelectedIndex=2;
                if (!saveFutu.IsEnabled || key.Password.Length!=0) throw new Exception("切换公钥时未清理 AppKey");
                choice.SelectedIndex=0;
            }
            key.Password="fixture";
            settings.SelectAccount("IBKR");
            await Task.Delay(100);
            if (key.Password.Length!=0) throw new Exception("切换券商未清除输入");
            Console.WriteLine("PASS 小眼睛双向切换、账户管理菜单、富途统一设置与切换清理");
            settings.Close();
            tabs.SelectedIndex=5;
            window.Width=1200;
            var today=DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).DateTime);
            var since=today.AddDays(-210);
            vm.SyncStart=since.ToDateTime(TimeOnly.MinValue);
            vm.SyncOnOpen=true;
            await vm.SaveSyncCommand.ExecuteAsync(null);
            if (!vault.AccountOptions.SyncOnOpen || vault.AccountOptions.SyncFrom!=since) throw new Exception("自动同步设置未保存");
            var flexCalls=new List<TransactionWindow>();
            var interrupt=true;
            vm.ReadFlex=(c,w,t)=>
            {
                flexCalls.Add(w);
                if (interrupt && flexCalls.Count==3) throw new CRS.Domain.CrsException("模拟报表中断");
                return Task.FromResult(new[]{a with {From=w.From,To=w.To,ExecutionSection=true,
                    Lines=[..a.Lines,new("成交","DEMO","BUY","USD",1,Time:w.From.ToString("yyyy-MM-dd"),EventKey:"fill-"+w.From.DayNumber)]}});
            };
            vm.Display([]);
            await vm.IbkrCommand.ExecuteAsync(null);
            vm.Choice=vm.Choices.Single();
            if (vault.Accounts.Count!=0) throw new Exception("预览阶段写库");
            await vm.AcceptCommand.ExecuteAsync(null);
            if (flexCalls.Count!=3 || !vm.Status.Contains("未完成") || vault.Accounts[a.Key].Sync?.Windows.Single().From!=flexCalls[1].From)
                throw new Exception("中断后进度错误 "+vm.Status);
            interrupt=false;
            var failed=flexCalls.Last();
            flexCalls.Clear();
            await vm.OpenAsync();
            if (flexCalls.Count!=3 || flexCalls[1]!=failed || vault.Accounts[a.Key].Sync?.Windows.Single().From!=since)
                throw new Exception("自动续传重读已完成区间 "+vm.Status);
            var executions=vm.Trades.Length;
            flexCalls.Clear();
            await vm.SyncHistoryCommand.ExecuteAsync(null);
            if (flexCalls.Count!=1 || vm.Trades.Length!=executions) throw new Exception("IBKR 增量重复入库");
            var queries=new List<FutuAccountRead>();
            var stamp=DateTimeOffset.UtcNow;
            var expired=true;
            var partial=true;
            vm.ReadFutuPage=(request,t)=>
            {
                queries.Add(request);
                if (request.Dataset=="accounts") return Task.FromResult(new FutuAccountPage("Ok",
                    Accounts:[new("ref",b.Label,["US","HK"],b.Key,1)]));
                if (request.To<today && expired) { expired=false; return Task.FromResult(new FutuAccountPage("Expired")); }
                if (request.To<today && partial && request.Dataset=="cash") return Task.FromResult(new FutuAccountPage("Unavailable"));
                FutuAccountRow[] rows=request.Dataset switch
                {
                    "funds"=>[new("","净资产","USD",Value:15000),new("","现金折合","USD",Value:7000)],
                    "positions"=>[new("US.DEMO","LONG STOCK","USD",30,Value:3000)],
                    "US"=>[new("US.DEMO","BUY OK","USD",1,100,Time:request.From!.Value.ToString("yyyy-MM-dd"),EventKey:"f"+request.From.Value.DayNumber)],
                    _=>[]
                };
                return Task.FromResult(new FutuAccountPage("Ok",Rows:rows,AccountKey:b.Key,AsOf:stamp,From:request.From,To:request.To));
            };
            await vm.FutuCommand.ExecuteAsync(null);
            vm.Choice=vm.Choices.Single();
            await vm.AcceptCommand.ExecuteAsync(null);
            await vm.AcceptCommand.ExecuteAsync(null);
            if (!vm.Status.Contains("未完成") || queries.Count(q=>q.Dataset=="accounts")!=2 ||
                vault.Accounts[b.Key].Lines.Count(x=>x.Section=="成交")!=1) throw new Exception("富途授权续期或半段误入库 "+vm.Status);
            partial=false;
            queries.Clear();
            await vm.SyncHistoryCommand.ExecuteAsync(null);
            if (queries.Count(q=>q.Dataset=="positions")!=1 || queries.Count(q=>q.Dataset=="US")!=8 ||
                vault.Accounts[b.Key].Sync?.Windows.Single()!=new TransactionWindow(since,today.AddDays(-1)) ||
                vault.Accounts[b.Key].NetAssets!=15000 || !vm.Status.Contains("同步完成")) throw new Exception("富途历史补齐失败 "+vm.Status);
            queries.Clear();
            await vm.SyncHistoryCommand.ExecuteAsync(null);
            if (queries.Count(q=>q.Dataset=="US")!=1 || vault.Accounts[b.Key].Lines.Count(l=>l.Section=="成交")!=8)
                throw new Exception("富途重复回填");
            await Task.Delay(400);
            if (!((DatePicker)page.FindName("SyncStartPicker")).IsVisible || ((DataGrid)page.FindName("CoverageGrid")).Items.Count!=2)
                throw new Exception("同步界面未绑定");
            Capture(window,Path.Combine(directory,"sync.png"));
            Console.WriteLine("PASS WPF 模拟双券商首次补齐、授权续期、失败窗口回滚、进页续传、跨账户增量幂等");
            tabs.SelectedItem=page.FindName("HistoryTab");
            var legacy=vault.Accounts[b.Key];
            var first=new AccountLine("成交","US.TEST","BUY OK","USD",40,10,Time:"2026-01-01",EventKey:"US/1",Market:"US");
            var second=first with {EventKey="US/2",Quantity=60};
            var payment=new AccountLine("流水","TEST","股票买入成交","USD",Value:-1001,Time:"2026-01-02");
            await vault.StoreAccountAsync(b.Key,legacy with {Lines=[first,second,payment]},default);
            vm.Display(await vault.ReadAccountsAsync(default));
            vm.Scope=vm.Scopes.Single(s=>s.Index>=0 && s.Label.Contains(b.Label));
            vm.Search="US.TEST";
            var calls=0;
            var wrong=false;
            vm.ReadFutuPage=(request,t)=>
            {
                if (request.Dataset=="accounts") return Task.FromResult(new FutuAccountPage("Ok",
                    Accounts:[new("ref",b.Label,["US","HK"],b.Key,1)]));
                if (request.Dataset=="fees" && request.OrderKey=="same")
                {
                    calls++;
                    return Task.FromResult(new FutuAccountPage("Ok",AccountKey:b.Key,AsOf:stamp,
                        Fee:new(wrong?"other":"same","USD",1,[new("佣金",0.75m),new("平台费",0.25m)])));
                }
                if (request.Dataset!="US" || request.From!=new DateOnly(2026,1,1) || request.To!=request.From)
                    throw new Exception("费用查询窗口错误");
                var next=request.Cursor==null;
                return Task.FromResult(new FutuAccountPage("Ok",Rows:[new("US.TEST","BUY OK","USD",next?40:60,10,
                    Time:first.Time,EventKey:next?"1":"2",OrderKey:"same")],Cursor:next?"second":null,
                    AccountKey:b.Key,AsOf:stamp,From:request.From,To:request.To));
            };
            grid.SelectedIndex=0;
            await Task.Delay(250);
            if (vm.Trades.Length!=2 || !((Button)page.FindName("QueryOrderFee")).IsEnabled) throw new Exception("未选中可查费成交");
            await vm.QueryFeeCommand.ExecuteAsync(null);
            if (calls!=1 || vault.Accounts[b.Key].OrderFees is not [{Total:1}] ||
                !vm.Trades.Select(r=>r.Fee).Order().SequenceEqual(["估算 USD 0.40","估算 USD 0.60"]) ||
                vm.Trades.Any(r=>r.Settlement!="已匹配") || vm.Movements.Single().Settlement!="已匹配" ||
                !vm.OrderHint.Contains("100.00") || !vm.OrderHint.Contains("USD 1,000.00") ||
                !vm.FeeHint.Contains("USD 1.00") || !vm.FeeHint.Contains("平台费 0.25"))
                throw new Exception("整单费用归集错误 "+vm.Status);
            vm.Search="";
            vm.FocusOrderCommand.Execute(null);
            if (vm.Trades.Length!=2) throw new Exception("未按同单筛选");
            await Task.Delay(350);
            Capture(window,Path.Combine(directory,"order-fee.png"));
            tabs.SelectedItem=page.FindName("SettlementTab");
            vm.SettlementSearch="TEST";
            await Task.Delay(300);
            var results=(DataGrid)page.FindName("SettlementGrid");
            results.SelectedIndex=0;
            await Task.Delay(300);
            if (!results.IsVisible || results.ClipboardCopyMode!=DataGridClipboardCopyMode.None ||
                vm.SettlementRows is not [{Result:"已匹配",Expected:"USD -1,001.00",Difference:"USD 0.00"}] ||
                vm.SelectedSettlement?.Evidence.Contains("股票买入成交")!=true) throw new Exception("对账结果或依据未绑定");
            Capture(window,Path.Combine(directory,"settlement.png"));
            vm.ReviewOnly=true;
            if (vm.SettlementRows.Length!=0 || vm.SelectedSettlement!=null) throw new Exception("待核筛选错误");
            vm.SettlementSearch="";
            if (vm.SettlementRows.Length!=8) throw new Exception("待核笔数错误");
            vm.ReviewOnly=false;
            toggle.Toggle();
            if (vm.SettlementRows.Any(row=>row.Actual.Contains("1,001") || row.Evidence.Contains("0.40")) ||
                vm.Trades.Any(row=>row.NetCash!="••••" || row.Fee.Contains("0.60"))) throw new Exception("结算遮罩错误");
            if (vm.FeeHint.Contains("0.75") || vm.OrderHint.Contains("100.00") || vm.OrderHint.Contains("1,000") || !vm.FeeHint.Contains("••••"))
                throw new Exception("订单费用遮罩错误");
            toggle.Toggle();
            tabs.SelectedItem=page.FindName("HistoryTab");
            wrong=true;
            await vm.QueryFeeCommand.ExecuteAsync(null);
            if (calls!=2 || !vm.Status.Contains("失败") || vault.Accounts[b.Key].OrderFees is not [{OrderKey:"same"}])
                throw new Exception("错单不能更新费用");
            vm.FocusOrderCommand.Execute(null);
            if (vm.Trades.Length!=10) throw new Exception("退出同单筛选失败");
            Console.WriteLine("PASS WPF 富途旧成交核对、拆单分页、整单费用、筛选、错单回滚与隐私遮罩");
            var delayed=new TaskCompletionSource<FutuAccountPage>();
            vm.ReadFutuPage=(request,t)=>delayed.Task;
            var lateFee=vm.QueryFeeCommand.ExecuteAsync(null);
            if (!vm.Busy) throw new Exception("未发起查费");
            window.PrepareLock();
            delayed.SetResult(new FutuAccountPage("Ok",Accounts:[new("ref",b.Label,["US"],b.Key,1)]));
            await lateFee;
            if (vm.QuantityRows.Length!=0 || vm.SelectedQuantity!=null || vm.QuantitySummary!="" ||
                vm.QuantityReason!="" || vm.AnnualEvidence!="" || vm.ApiEvidence!="") throw new Exception("锁定残留数量核对");
            if (vm.SettlementRows.Length!=0 || vm.SelectedSettlement!=null || vm.SettlementSummary!="")
                throw new Exception("锁定残留对账数据");
            if (vm.SelectedTrade!=null || vm.FeeHint!="" || vm.OrderHint!="" || vm.QueryFeeCommand.CanExecute(null))
                throw new Exception("锁定后残留订单费用");
            if (vm.Trades.Length!=0 || vm.Overview.Length!=0 || vm.Scopes.Length!=0 || vm.Combined.Length!=0 ||
                vm.Rates.Length!=0 || vm.FileAccount!=null || vm.ApiAccount!=null) throw new Exception("锁定后残留");
            Console.WriteLine("PASS WPF 跨账户合并、报告币切换、历史筛选、异日小计、共享官方报价日、切换年度与富途关联");
            Console.WriteLine("PASS 投资账户双券商文件、WPF 汇总与成交、账户筛选、金额遮罩、IBKR 设置与锁定清理");
        }
        finally { window.PrepareLock(); window.Close(); }
    }
}
