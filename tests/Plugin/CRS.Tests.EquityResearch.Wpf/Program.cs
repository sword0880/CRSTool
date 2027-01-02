using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using CRS.Plugins.EquityResearch;
using CRS.Plugins.EquityResearch.Wpf;
using CRS.Worker.Ipc;

internal static class Program
{
    private static readonly StockRow First = new("600001.SH", "示例制造", false, true, true, "制造", 1,
        0.35m, 0.06m, 9, 1, 0.6m, 0.02m);
    private static readonly StockRow Second = new("000001.SZ", "=测试,\"银行\"", true, true, false, "银行", 2);
    private static readonly RunSummary Summary = new("sample-1", new(2027, 5, 6), "value-dividend-cn-v1", 3, 2,
        1, false, [new("R5", 0, 1), new("R7", 0, 0)], [], new() { ["MinYield"] = 0.04m }, "年报覆盖不足");
    private static bool deny, wrongRun, duplicate, noData, screenBusy, hkAutomated;
    private static bool largeList = true;
    private static int saves;
    private static ScreeningRequest? lastRows;
    private static string? lastScreenJob;

    [STAThread]
    private static void Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var client = new ScreeningClient(Respond);
        var view = new ScreeningPage(client, CancellationToken.None);
        var host = new Window { Width = 1060, Height = 700, Content = view, ShowActivated = false,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000 };
        host.Show();
        host.UpdateLayout();
        Check(view.Preview.Text == Summary.PreviewReason && view.Datasets.Items.Count == 1 &&
            view.Stocks.Items.Count == 250 && view.Range.Text.Contains("1–250") && view.Next.IsEnabled && !view.Previous.IsEnabled,
            "预览、覆盖与缩页清单 " + view.Status.Text);
        Check(view.Holdings.Items.Count == 2 && view.Portfolio.Text == "持有 1 只", "复筛后展示原组合");
        Check(view.FindName("Open") == null && view.StatusBar.Visibility == Visibility.Collapsed &&
            view.Stocks.ItemContainerGenerator.ContainerFromIndex(0) is DataGridRow { ToolTip: string hint } &&
            hint.Contains(First.Code) && hint.Contains("双击或按 Enter 查看证据卡"), "证券行悬停提示，底部不保留证据卡按钮或常驻提示");
        Check(view.SummaryBar.ActualHeight is > 0 and <= 40 && view.Total.FontSize <= 16 &&
            view.FailedRule.Visibility == Visibility.Collapsed && view.Parameters.Text.Contains(Summary.RuleVersion),
            "统计栏单行显示，入选清单隐藏淘汰规则，规则页保留版本");
        Check(view.Market.Items.Count == 2
            && view.Market.Items[0] is ListBoxItem { Content: "A股", IsEnabled: true }
            && view.Market.Items[1] is ListBoxItem { Content: "港股", IsEnabled: true }
            && view.Refresh.Content is System.Windows.Shapes.Path && Equals(view.RunScreen.Content, "运行筛选"),
            "仅显示 A 股和港股，运行主操作使用文字，刷新使用图标");
        Click(view.RunScreen);
        Check(lastScreenJob == "run-screening" && Equals(view.RunScreen.ToolTip, "运行 A 股筛选"), "A 股运行按钮路由");
        Click(view.Next);
        Check(lastRows?.Offset == 250 && view.Stocks.Items.Count == 1 && view.Range.Text.Contains("251–251")
            && !view.Next.IsEnabled && view.Previous.IsEnabled, "第 251 只单独展示在末页");
        OpenEvidence(view);
        Check(view.Checklist.Items.Count == 2 && view.SecurityTitle.Text.Contains(Second.Code), "金融股检查范围");
        Click(view.Back);
        Click(view.Previous);
        Check(view.Stocks.Items.Count == 250 && !view.Previous.IsEnabled, "缩页后返回完整首页");
        largeList = false;
        Click(view.Refresh);
        OpenEvidence(view);
        Check(view.Checklist.Items.Count == 7 && view.Rules.Items.Count == 2 && view.Events.Items.Count == 1 &&
            view.Reports.Items.Count == 1 && view.Valuation.Text.Contains("6.00%"), "证据卡和周期压力复核");
        Check(Display.Basis(new("R7", Outcome.Pass), false, new Dictionary<string, decimal> { ["minYield"] = 0.057m }).Contains("5.70%") &&
            Display.Basis(new("R6", Outcome.NotApplicable), true, Summary.Parameters) == "金融股不适用" &&
            Display.Basis(new("R5", Outcome.Fail, -3m, "亏损"), false, Summary.Parameters) == "亏损",
            "证据卡使用本次运行阈值，保留豁免和失败原因");
        Check(Display.Value(new("R9", Outcome.Pass, 15m)) == "15.00%" &&
            Display.Value(new("R7", Outcome.Pass, 0.04m)) == "4.00%" &&
            Display.Value(new("R10", Outcome.Missing)) == "—", "百分数、小数与缺失值");
        view.EvidenceTabs.SelectedIndex = 3;
        host.UpdateLayout();
        view.Checklist.SelectedIndex = 6;
        view.Verdict.SelectedIndex = 2;
        Click(view.Save);
        Check(saves == 0, "拒绝无依据保存");
        view.Note.Text = "核对年报第 10 页";
        view.Checklist.SelectedIndex = 1;
        Check(view.Verdict.SelectedIndex == -1 && view.Note.Text == "", "不同检查项的依据分开");
        view.Checklist.SelectedIndex = 6;
        Check(view.Verdict.SelectedIndex == 2 && view.Note.Text.Contains("年报"), "切换检查项保留草稿");
        deny = true;
        Click(view.Save);
        Check(saves == 1 && view.Status.Text.Contains("管理员") && view.Note.Text.Contains("年报"), "管理员拒绝保留编辑内容");
        deny = false;
        Click(view.Save);
        Check(saves == 2 && view.CheckedAt.Text.Contains("2027-05-07 00:05") && view.Status.Text.Contains("已保存"),
            "私有通道写入和北京时间回显 " + view.Status.Text);
        Click(view.Back);
        Click(view.OpenHolding);
        Check(view.SecurityTitle.Text.Contains(First.Code), "建仓批次独立读取");
        view.Checklist.SelectedIndex = 6;
        Check(view.Guide.Text.Contains("3.20%"), "情景收益率");
        view.Verdict.SelectedIndex = (int)Decision.Fail;
        view.Note.Text = "依据";
        Check(view.ExitControls.Visibility == Visibility.Collapsed, "未保存不能剔除");
        Click(view.Save);
        Check(view.ExitControls.Visibility == Visibility.Visible, "建仓批次保存后允许确认剔除");
        view.Note.Text = "编辑中";
        Check(view.ExitControls.Visibility == Visibility.Collapsed, "修改检查时禁止剔除");
        view.Note.Text = "依据";
        Click(view.Back);
        Check(client.RemoveAsync("initial", First.Code, new(ExitReason.MajorFinding, CheckItem.Cycle, DateTimeOffset.UtcNow),
            default).GetAwaiter().GetResult().Reason == ExitReason.MajorFinding, "剔除只使用私有通道");
        view.Scope.SelectedIndex = 1;
        Check(view.FailedRule.Visibility == Visibility.Visible, "淘汰股显示规则筛选");
        view.FailedRule.SelectedIndex = 5;
        Check(lastRows?.Filter is { Scope: RowScope.Excluded, FailedRule: "R5" } && view.Stocks.Items.Count == 0 &&
            !view.Export.IsEnabled && view.Stocks.SelectedItem == null, "服务端规则过滤与空结果");
        view.Scope.SelectedIndex = 0;
        Check(lastRows?.Filter is { Scope: RowScope.Eligible, FailedRule: null }, "切回入选清单清除淘汰规则");
        view.PortfolioTab.IsSelected = true;
        view.Market.SelectedIndex = 1;
        Check(view.PortfolioTab.IsSelected, "查看影子组合时切到港股仍停留在持仓页");
        Click(view.RunScreen);
        Check(lastScreenJob == "screen-hk" && Equals(view.RunScreen.Content, "同步并筛选") && Equals(view.RunScreen.ToolTip, "同步并筛选港股")
            && view.Refresh.Content is System.Windows.Shapes.Path, "切换港股更新运行文字、提示和任务，刷新仍使用图标");
        Check(view.Status.Text.Contains("已提交港股行情同步"), "港股提交成功提示");
        screenBusy = true;
        Click(view.RunScreen);
        Check(view.Status.Text.Contains("等待重试") && !view.Status.Text.Contains("已提交"), "已有在等重试的任务时不提示已提交");
        screenBusy = false;
        view.Market.SelectedIndex = -1;
        Check(view.Market.SelectedIndex == 1 && view.Stocks.Items.Count == 1, "取消单选仍保留当前港股清单");
        Check(view.PortfolioTab.Visibility == Visibility.Visible && view.Stocks.Items.Count == 1 &&
            view.Preview.Text.Contains("富途") && view.ExportChecks.IsEnabled, "港股失败保留旧清单并提示权限");
        Check(view.PortfolioTitle.Text == "港股影子组合" && view.Holdings.Items.Count == 1 &&
            view.ChangeTab.Visibility == Visibility.Visible && view.Changes.Items.Count == 1 &&
            view.Holdings.Columns.Count == 8 && Equals(view.Holdings.Columns[2].Header, "建仓股息率 TTM"),
            "港股独立持仓、变化和建仓股息率，切换不重复追加列");
        Click(view.OpenHolding);
        Check(view.SecurityTitle.Text.Contains("HK.00700"), "港股建仓证据");
        Click(view.Back);
        OpenEvidence(view);
        Check(view.SecurityTitle.Text.Contains("HK.00700") && view.Checklist.Items.Count == 13 &&
            view.EventTab.Visibility == Visibility.Collapsed, "港股检查表和报价证据");
        Click(view.Back);
        view.Scope.SelectedIndex = 1;
        Check(view.FailedRule.Visibility == Visibility.Visible && view.FailedRule.Items.Cast<ComboBoxItem>()
            .Any(i => (string?)i.Tag == "H14") && view.FailedRule.Items.Cast<ComboBoxItem>().All(i => i.Tag is null or string { Length: > 0 } and not ['R', ..]),
            "港股淘汰规则只列 H 规则");
        view.FailedRule.SelectedIndex = view.FailedRule.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => (string?)i.Tag == "H14");
        Check(lastRows?.Filter is { Scope: RowScope.Excluded, FailedRule: "H14" }, "按港股财报规则过滤淘汰股");
        hkAutomated = true;
        view.Scope.SelectedIndex = 0;
        OpenEvidence(view);
        Check(view.Checklist.Items.Count == 10 && view.Checklist.Items.Cast<object>().All(i =>
            i.GetType().GetProperty("Guide")!.GetValue(i) is CheckGuide { Item: not (CheckItem.Profitability or CheckItem.CashFlow or CheckItem.Payout) }),
            "财报规则已判定的项目不再列入人工检查");
        hkAutomated = false;
        view.FilingTab.IsSelected=true;
        Check(view.FilingRows.Items.Count==1 && view.FilingHint.Text.Contains("一致"),"港股未依赖行情读取核实内容");
        Click(view.VerifyStock);
        Check(view.FilingHint.Text.Contains("已提交"),"港股私有通道发起原文核实，已有排队任务可合并");
        Click(view.Back);
        view.ChangeTab.IsSelected = true;
        view.Market.SelectedIndex = 0;
        Check(view.ChangeTab.IsSelected, "查看组合变化时切回 A 股仍停留在变化页");
        Check(view.PortfolioTab.Visibility == Visibility.Visible && view.Holdings.Items.Count == 2 &&
            view.PortfolioTitle.Text == "A 股影子组合" && view.Changes.Items.Count == 0 &&
            view.Holdings.Columns.Count == 8 && Equals(view.Holdings.Columns[2].Header, "行业") &&
            view.Scope.IsEnabled && view.Stocks.Items.Count == 2, "切回 A 股恢复影子组合和过滤");
        noData = true;
        Click(view.Refresh);
        Check(view.Datasets.Items.Count == 1 && view.Stocks.Items.Count == 0 && !view.Filters.IsEnabled, "无运行仍能查看覆盖");
        host.Content = null;
        var unavailable = new ScreeningPage(new ScreeningClient((r, _) =>
            Task.FromResult(new BackgroundResponse(WorkerProtocol.Version, r.RequestId, "UnknownQuery"))), CancellationToken.None);
        host.Content = unavailable;
        host.UpdateLayout();
        unavailable.Refresh.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, unavailable.Refresh));
        Check(unavailable.Status.Text.Contains("后台尚未提供") && !unavailable.Export.IsEnabled &&
            unavailable.Stocks.SelectedItem == null, "后台未接入时不显示样例或允许导出");
        noData = false;
        CheckVoiceButtons(host);
        host.Close();
        app.Shutdown();
        ExportChecks(client).GetAwaiter().GetResult();
    }

    private static void OpenEvidence(ScreeningPage view)
    {
        view.Sections.SelectedIndex = 0;
        view.UpdateLayout();
        view.Stocks.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(view.Stocks)!,
            Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    }

    private static void Click(Button button)
    {
        if (!button.IsEnabled) throw new Exception("按钮不可用 " + button.Name);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    private static Task<BackgroundResponse> Respond(BackgroundRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Command=="RunNow" && request.JobId=="verify-filings")
            return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version,request.RequestId,request.QueueIfRunning?"AlreadyQueued":"InvalidRequest"));
        if (request.Command == "RunNow" && request.JobId is "run-screening" or "screen-hk")
        {
            lastScreenJob = request.JobId;
            return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version, request.RequestId, screenBusy ? "AlreadyRunning" : "Accepted"));
        }
        var query = JsonSerializer.Deserialize<ScreeningRequest>(request.Payload!, ScreeningProtocol.Json)!;
        var write = query.Operation is Operation.SaveManualCheck or Operation.RemoveHolding or Operation.QueueFilings;
        if (request.PluginId != ScreeningProtocol.PluginId || query.Version != 1 ||
            request.Command != (write ? WorkerProtocol.PrivatePluginData : "QueryPlugin") ||
            (query.Operation is not (Operation.GetRun or Operation.GetCoverage or Operation.GetPortfolio or Operation.GetHongKongPortfolio or Operation.GetHongKong) && query.RunId != Summary.RunId && query.RunId != "initial" && query.RunId != "HK-sample"))
            throw new Exception("错误的查询路由");
        Task<BackgroundResponse> Ok<T>(T data) => Task.FromResult(new BackgroundResponse(WorkerProtocol.Version,
            request.RequestId, "Ok", Payload: JsonSerializer.Serialize(new Reply<T>(1, data), ScreeningProtocol.Json)));
        switch (query.Operation)
        {
            case Operation.GetHongKong: return Ok(new HongKongStatus("AuthorizationFailed", 1, 0, DateTimeOffset.UtcNow,
                Summary with { RunId = "HK-sample", Total = 1, Eligible = 1, Missing = 0, PreviewReason = null,
                    PortfolioBuilt = true, Changes = [new("HK.00700", "Add", "初筛")] }));
            case Operation.GetHongKongPortfolio:
                return Ok(new ShadowPortfolio("HK-sample", Summary.AsOf, [new(new("HK.00700", "样本", false, true, false, Rank: 1))]));
            case Operation.GetRows when query.RunId == "HK-sample":
                lastRows = query;
                return Ok(new RowPage(query.RunId, 0, 1, [new("HK.00700", "样本", false, true, false, Rank: 1,
                    Automated: hkAutomated ? [CheckItem.Profitability, CheckItem.CashFlow, CheckItem.Payout] : null)]));
            case Operation.GetCoverage: return Ok(new[] { new Coverage("年报", 34, 1) });
            case Operation.GetPortfolio: return Ok(new ShadowPortfolio("initial", Summary.AsOf, [new(First, null),
                new(Second, new(ExitReason.RiskWarning, "风险警示", DateTimeOffset.UtcNow))]));
            case Operation.RemoveHolding: return Ok(new HoldingExit(query.Removal!.Reason, "依据", DateTimeOffset.UtcNow));
            case Operation.GetRun: return Ok(noData ? null : query.RunId == "initial" ? Summary with { RunId = "initial" } : Summary);
            case Operation.GetRows when largeList:
                lastRows = query;
                var size = Math.Min(37, Math.Min(query.Limit, 251 - query.Offset));
                return Ok(new RowPage(Summary.RunId, query.Offset, 251,
                    Enumerable.Range(query.Offset, size).Select(i => i switch
                    {
                        0 => First,
                        250 => Second,
                        _ => First with { Code = $"61{i:0000}.SH" }
                    }).ToArray()));
            case Operation.GetRows:
                lastRows = query;
                if (query.Filter?.Scope == RowScope.Excluded) return Ok(new RowPage(Summary.RunId, 0, 0, []));
                return Ok(new RowPage(wrongRun ? "sample-2" : Summary.RunId, query.Offset, 2,
                    [query.Offset == 0 || duplicate ? First : Second]));
            case Operation.QueueFilings: return Ok(new FilingQueue(1));
            case Operation.GetFilings when query.RunId==Summary.RunId:
                return Ok(new FilingReview(query.RunId!,query.Code!,query.Code==First.Code?"已读 1 份":"核实中",DateTimeOffset.UtcNow,
                    [new("股东质押","重点关注","测试","公告",Summary.AsOf,"https://static.cninfo.com.cn/example.pdf","abc",3,"持股比例")]));
            case Operation.GetFilings: return Ok(new FilingReview(query.RunId!,query.Code!,"一致",DateTimeOffset.UtcNow,
                [new("末期股息","一致","5.30 HKD","年報",Summary.AsOf,"https://www1.hkexnews.hk/example.pdf","abc",5,"每股5.30港元")]));
            case Operation.GetSecurity:
                return Ok(new Evidence(query.RunId!, query.Code!, [new("R7", Outcome.Pass, 0.06m),
                    new("R9", Outcome.Missing, Reason: "扣非 ROE 为空")], [new(new(2026, 6, 2), 0.6m, 0m)],
                    [new(2026, BasicEps: 1m)], [], 10m));
            case Operation.SaveManualCheck:
                saves++;
                if (deny) return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version, request.RequestId, "Forbidden"));
                if (query.Check?.Item != CheckItem.Cycle || query.Code != First.Code) throw new Exception();
                return Ok(new SavedCheck(query.RunId!, query.Code, new(query.Check.Item, query.Check.Decision,
                    query.Check.Note, new(2027, 5, 6, 16, 5, 0, TimeSpan.Zero))));
            default: throw new Exception();
        }
    }

    private static void CheckVoiceButtons(Window host)
    {
        var frame = new DispatcherFrame();
        Exception? error = null;
        async void Verify()
        {
            try
            {
                var supportsIndex = false;
                var blocked = new TaskCompletionSource<BackgroundResponse>();
                CancellationToken firstToken = default;
                var fail = false;
                var client = new ScreeningClient((request, token) =>
                {
                    if (request.PluginId != "crs.xueqiu-watch") return Respond(request, token);
                    if (!firstToken.CanBeCanceled)
                    {
                        firstToken = token;
                        return blocked.Task;
                    }
                    if (fail) return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version, request.RequestId, "Forbidden"));
                    var query = JsonDocument.Parse(request.Payload!).RootElement;
                    var op = query.GetProperty("operation").GetString();
                    object data = op == "mention-index"
                        ? supportsIndex
                            ? new { mentionIndex = query.GetProperty("filter").GetProperty("days").GetInt32() == 30
                                ? Array.Empty<object>() : new object[] { new { key="港股:00700", people=1, names=new[]{"甲"}, latest="2027-03-20T12:00:00Z" } } }
                            : new { error = "未知的观点追踪操作。" }
                        : op == "author-directory"
                        ? new { authorDirectory = new { authors = new[] { new { account = "a", name = "甲", archived = false } } } }
                        : new { detail = new { total = 0, rows = Array.Empty<object>() },
                            mentions = new { total = 2, rows = new[] { "1", "2" }.Select(url =>
                                new { account = "a", url, publishedAt = "2027-03-20T12:00:00Z" }) } };
                    return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version, request.RequestId, "Ok",
                        Payload: JsonSerializer.Serialize(data)));
                });
                var page = new ScreeningPage(client, CancellationToken.None);
                host.Content = page;
                host.UpdateLayout();
                Check(page.VoiceStocks.Columns.Select(x=>x.Header.ToString()).SequenceEqual(
                    ["代码","名称","作者数","提及作者","最近提及（北京）","操作"]) &&
                    page.VoicePosts.Columns[2].Header.ToString()=="原文摘录","提及优先，立场留在明细");
                async Task Until(Func<bool> condition)
                {
                    for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(20);
                    if (!condition()) throw new Exception("提及人数未按预期刷新");
                }
                StockView Row() => (StockView)page.Stocks.Items[0];
                await Until(() => firstToken.CanBeCanceled);
                Check(page.Workspace.IsEnabled && Row().Voice == "统计中…", "异步统计不锁定清单");
                page.Market.SelectedIndex = 1;
                blocked.SetResult(new BackgroundResponse(WorkerProtocol.Version, Guid.NewGuid(), "Forbidden"));
                await Until(() => Row().Voice == "1 人提及");
                Check(firstToken.IsCancellationRequested && Row().Row.Code == "HK.00700" && !page.VoiceTab.IsSelected,
                    "切换市场取消旧请求，无需点击即可看到同一作者去重人数");
                var row = Row();
                page.VoiceDays.SelectedIndex = 0;
                await Until(() => Row().Voice == "0 人提及");
                Check(ReferenceEquals(row, page.Stocks.SelectedItem), "变更统计区间原位更新并保留选中行");
                supportsIndex = true;
                page.VoiceDays.SelectedIndex = 1;
                await Until(() => Row().Voice == "1 人提及");
                page.VoiceTab.IsSelected = true;
                await Until(() => page.VoiceStocks.Items.Count == 1 && page.Workspace.IsEnabled);
                Check(page.VoiceStocks.SelectedItem==null && !page.VoiceOverlay.IsVisible,
                    "汇总不自动选择或弹出个股详情");
                page.VoiceStocks.SelectedIndex=0;
                await Task.Delay(200);
                Check(page.VoicePosts.Items.Count==0 && !page.VoiceOverlay.IsVisible,"只选择汇总行不拉原文");
                Click(page.VoiceSingle);
                Check(page.VoiceOverlay.IsVisible && !page.Workspace.IsEnabled,"显式查看打开覆盖层");
                Click(page.VoiceBack);
                await Task.Delay(160);
                Check(!page.VoiceOverlay.IsVisible && page.VoicePosts.Items.Count==0 && page.Workspace.IsEnabled,
                    "关闭后取消请求，迟到结果不可覆盖");
                Click(page.VoiceSingle);
                await Until(() => page.VoicePosts.Items.Count == 2);
                Check(page.VoicePosts.SelectedIndex == 0 && page.VoiceHeading.Text.Contains("HK.00700") &&
                    page.VoiceScope.Text.Contains("90 天"),"原文按时间排序，显示证券和历史范围");
                Click(page.VoiceBack);
                Check(page.VoiceStocks.SelectedIndex==0 && page.VoiceExport.IsEnabled && page.VoicePosts.Items.Count==0,
                    "返回保留汇总选择与完整导出入口");
                page.VoiceDays.SelectedIndex = 0;
                await Until(() => page.Workspace.IsEnabled && page.VoiceHint.Text.Contains("未见追踪作者提及"));
                Check(page.VoiceStocks.Items.Count == 0 && page.VoicePosts.Items.Count == 0 && !page.VoiceExport.IsEnabled,
                    "零提及不展示空股票，不残留上一时段明细");
                fail = true;
                Click(page.Refresh);
                await Until(() => Row().Voice == "暂不可用");
                Check(page.Workspace.IsEnabled, "无权读取不误报为零人");
            }
            catch (Exception ex) { error = ex; }
            finally { frame.Continue = false; }
        }
        host.Dispatcher.InvokeAsync(Verify);
        Dispatcher.PushFrame(frame);
        if (error != null) throw error;
    }

    private static async Task CheckVoiceIndexAsync(string path)
    {
        var stocks = Enumerable.Range(1,205).Select(i => First with { Code = $"HK.{i:00000}" }).ToArray();
        var run = Summary with { Total=205, Eligible=205 };
        int pages=0, batches=0, details=0;
        var client = new ScreeningClient((request,token) =>
        {
            Task<BackgroundResponse> Ok(object data) => Task.FromResult(new BackgroundResponse(WorkerProtocol.Version,
                request.RequestId,"Ok",Payload:JsonSerializer.Serialize(data,ScreeningProtocol.Json)));
            if (request.PluginId != "crs.xueqiu-watch")
            {
                var q=JsonSerializer.Deserialize<ScreeningRequest>(request.Payload!,ScreeningProtocol.Json)!;
                pages++;
                return Ok(new Reply<RowPage>(1,new(run.RunId,q.Offset,205,stocks.Skip(q.Offset).Take(q.Limit).ToArray())));
            }
            var query=JsonDocument.Parse(request.Payload!).RootElement;
            var filter=query.GetProperty("filter");
            switch(query.GetProperty("operation").GetString())
            {
                case "mention-index":
                    batches++;
                    var keys=filter.GetProperty("stockKeys").EnumerateArray().Select(x=>x.GetString()).ToArray();
                    return Ok(new { mentionIndex=keys.Where(k=>k is "港股:00001" or "港股:00205")
                        .Select(key=>new {key,people=1,names=new[]{"甲"},latest="2027-05-05T01:00:00Z"}) });
                case "author-directory":
                    return Ok(new {authorDirectory=new {authors=new[]{new {account="123",name="甲",archived=false}}}});
                case "detail":
                    details++;
                    return Ok(new {detail=new {total=0,rows=Array.Empty<object>()}});
                case "mentions":
                    var code=filter.GetProperty("security").GetProperty("code").GetString();
                    return Ok(new {mentions=new {total=1,rows=new[]{new {account="123",url="https://xueqiu.com/123/1",
                        publishedAt="2027-05-05T01:00:00Z",excerpt="原文"+code}}}});
                default: throw new InvalidDataException();
            }
        });
        var report=await client.VoicesAsync(run,null,90,(_,_)=>{},default,indexOnly:true);
        var visible=report.VisibleRows(false);
        Check(pages==5 && batches==5 && details==0 && report.Rows.Length==205 && visible.Length==2 &&
            visible.All(x=>x.People==1 && x.Discussed=="甲"),"205 只港股只读 5 页清单和 5 批汇总，仅显示有提及的两只");
        var first=(await client.VoicesAsync(run,visible[0].Stock,90,(_,_)=>{},default)).Rows.Single();
        var full=await client.CompleteVoiceReportAsync(run,report with {Rows=visible},
            new() { [first.Stock.Code]=first },(_,_)=>{},default);
        await ScreeningCsv.WriteVoicesAsync(full,path,default);
        var text=File.ReadAllText(path);
        Check(details==2 && text.Contains("原文00001") && text.Contains("原文00205"),
            "导出复用已读详情，补齐未打开股票的原文");
    }

    private static async Task CheckVoices(string path)
    {
        await CheckVoiceIndexAsync(path);
        var hk = false;
        Task<BackgroundResponse> Source(BackgroundRequest request,CancellationToken token)
        {
            if(request.PluginId!="crs.xueqiu-watch") return Respond(request,token);
            if(request.Command!=WorkerProtocol.PrivatePluginData) throw new Exception("雪球通道错误");
            var query=JsonDocument.Parse(request.Payload!).RootElement;
            var filter=query.GetProperty("filter");
            int offset=filter.GetProperty("offset").GetInt32();
            Task<BackgroundResponse> Ok(object data)=>Task.FromResult(new BackgroundResponse(WorkerProtocol.Version,
                request.RequestId,"Ok",Payload:JsonSerializer.Serialize(data)));
            if(query.GetProperty("operation").GetString()=="author-directory")
                return Ok(new {authorDirectory=new {authors=new[]{new {account="123",name="作者甲",archived=false},
                    new {account="456",name="作者乙",archived=false}}}});
            var security=filter.GetProperty("security");
            if(hk && (security.GetProperty("code").GetString()!="00700" || security.GetProperty("market").GetString()!="港股")) throw new Exception("市场错误");
            object Post(string account,int id,string time,int stance=1,int attribution=0)=>new {
                account,url=$"https://xueqiu.com/{account}/{id}",publishedAt=time,security,stance,attribution,
                excerpt="回复//@读者:我推荐$招行(SH600036)$",evidence="=持有"};
            if(query.GetProperty("operation").GetString()=="detail")
            {
                if(offset==0) return Ok(new {detail=new{total=4,rows=new[]{
                    Post("123",1,"2027-05-06T16:01:00Z"), Post("123",2,"2027-05-06T15:59:00Z",3)}}});
                return Ok(new {detail=new{total=4,rows=new[]{Post("456",3,"2027-05-05T12:00:00Z",1,2),Post("123",4,"2027-04-02T12:00:00Z")}}});
            }
            return Ok(new {mentions=new{total=3,rows=new[]{Post("123",2,"2027-05-06T15:59:00Z"),Post("456",3,"2027-05-06T15:59:30Z"),
                Post("456",5,"2026-10-01T12:00:00Z")}}});
        }
        var client=new ScreeningClient(Source);
        var report=await client.VoicesAsync(Summary,null,90,(_,_)=>{},default);
        var stock=report.Rows[0];
        Check(report.Rows.Length==2 && stock.People==2 && stock.Lines.Length==3 && stock.Neutral=="作者甲" &&
            stock.Bullish=="" && stock.Lines.Any(x=>x.Kind=="历史看多") && stock.Lines.Any(x=>x.Kind=="转引提及"),
            "雪球批量翻页、北京截止日、中性覆盖旧看多、引文和同帖去重");
        Check(stock.Discussed=="作者乙、作者甲" && stock.LatestTime=="2027-05-06 23:59" &&
            stock.Lines[0].Kind=="转引提及" && stock.Lines[0].Source.Contains("回复//@读者") &&
            stock.DetailHeading.Contains("已标中性 作者甲") && !stock.DetailHeading.Contains("已标看多") &&
            new VoiceStock(stock.Stock,[]).LatestTime=="—","最新提及优先于旧标注，空方向不占位");
        Check(VoiceLine.Clue("我推荐$招行(SH600036)$","600036","招商银行")=="推荐措辞待核"
            && VoiceLine.Clue("我不推荐招商银行","600036","招商银行")=="提及"
            && VoiceLine.Clue("如果便宜我推荐招商银行","600036","招商银行")=="条件措辞"
            && !ScreeningPage.IsVoiceSource(stock.Lines[0] with { Url="https://xueqiu.com/999/101" }),
            "推荐措辞待核、否定与条件隔离、原帖账号校验");
        await ScreeningCsv.WriteVoicesAsync(report,path,default);
        Check(File.ReadAllText(path).Contains("'=持有"),"雪球导出防公式注入");
        hk=true;
        Check((await client.VoicesAsync(Summary,First with { Code="HK.00700" },30,(_,_)=>{},default)).Rows.Single().Lines.Length==2,
            "港股单股代码与30天窗口");
    }

    private static async Task ExportChecks(ScreeningClient client)
    {
        var path = Path.GetTempFileName();
        Task Export(CancellationToken token = default) => ScreeningCsv.ExportAsync(client, Summary,
            new(RowScope.Eligible), 2, path, _ => { }, token);
        try
        {
            await CheckVoices(path);
            var risks=await ScreeningCsv.RisksAsync(client,Summary,_=>{},default);
            await ScreeningCsv.WriteRisksAsync(Summary,risks,path,default);
            Check(risks.Length==10 && risks[0].Code==First.Code && risks[0].Fact.Result=="重点关注"
                && risks.Count(r=>r.Fact.Result=="待核")==9 && File.ReadAllText(path).Contains("'=测试"),"排雷导出覆盖全部入选股，隔离旧结果并防止公式注入");
            var reviewCount = await ScreeningCsv.ExportReviewsAsync(client, Summary, path, _ => { }, default);
            Check(reviewCount == 9 && File.ReadAllText(path).Contains("分红可持续"), "应用内批量生成检查表");
            var card = new Evidence("test","test",[new("R7", Outcome.Pass, .05m)],
                [new(new(2026, 5, 6),2,0), new(new(2026,6,1),1,1),new(new(2027,5,7),10,1)],[],[],10);
            var computed = ScreeningCsv.DividendReview(card, new DateOnly(2027,5,6));
            Check(computed.Contains("5.00%") && computed.Contains("一致") && computed.Contains("1 笔"), "R7 送转、开区间及未来除息");
            await Export();
            var original = File.ReadAllText(path);
            Check(original.Contains("\"'=测试,\"\"银行\"\"\"") && original.Contains("6%") &&
                File.ReadAllLines(path).Length == 3, "全分页 CSV、公式防护与引号转义");
            wrongRun = true;
            try { await Export(); throw new Exception(); } catch (InvalidDataException) { }
            wrongRun = false;
            duplicate = true;
            try { await Export(); throw new Exception(); } catch (InvalidDataException) { }
            duplicate = false;
            try { await Export(new(true)); throw new Exception(); } catch (OperationCanceledException) { }
            Check(File.ReadAllText(path) == original && Directory.GetFiles(Path.GetDirectoryName(path)!,
                Path.GetFileName(path) + ".*.tmp").Length == 0, "跨批次、重复行、取消均保留原文件");
        }
        finally { File.Delete(path); }
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new Exception(label);
        Console.WriteLine("PASS 价值红利前台 · " + label);
    }
}
