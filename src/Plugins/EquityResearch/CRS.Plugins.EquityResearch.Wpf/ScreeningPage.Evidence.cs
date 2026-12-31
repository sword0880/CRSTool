using System.Windows;
using System.Windows.Controls;

namespace CRS.Plugins.EquityResearch.Wpf;

internal partial class ScreeningPage
{
    private sealed record CheckView(CheckGuide Guide, ManualCheck? Saved)
    {
        public string Badge => Display.Verdict(Saved?.Decision);
        public string Tone => Display.Tone(Badge);
    }

    // 草稿只在当前证据卡内保留，不能跨股票或运行复用。
    private readonly Dictionary<CheckItem, (int Verdict, string Note)> drafts = [];
    private CheckView? editing;

    private void SetEvidenceColumns()
    {
        SetColumns(Rules, ("规则", "Rule"), ("结论", "Badge"), ("原值", "Value"), ("判断依据与原因", "Reason"));
        SetColumns(Events, ("除息日", "Date"), ("每股现金（元）", "Cash"), ("每股送转（股）", "Bonus"));
        SetColumns(Reports, ("财年", "FiscalYear"), ("经营现金流", "Flow"), ("资本开支", "Capex"),
            ("自由现金流", "Free"), ("基本 EPS（元）", "Eps"), ("扣非 ROE", "Roe"),
            ("归母净利润", "Profit"), ("营业收入", "Income"), ("应收账款", "Receivable"),
            ("货币资金", "Cash"), ("负债", "Debt"), ("分配股利、利润及利息支出", "Paid"));
        Reports.FrozenColumnCount = 1;
        SetColumns(Checklist, ("项目", "Guide.Name"), ("结论", "Badge"));
        SetColumns(RiskRows, ("证券代码","Code"), ("名称","Name"), ("项目","Fact.Item"), ("提示","Fact.Result"),
            ("识别依据","Fact.Detail"), ("页码","Page"), ("任务状态","State"));
        SetColumns(FilingRows, ("核实字段","Fact.Item"), ("结果","Fact.Result"), ("比对依据","Fact.Detail"),
            ("披露日","Date"), ("页码","Page"), ("公告","Fact.Title"));
        Verdict.ItemsSource = Enum.GetValues<Decision>().Select(d => Display.Verdict(d)).ToArray();
    }

    private async void OpenClick(object sender, RoutedEventArgs e)
    {
        var fromHolding = sender == Holdings || sender == OpenHolding;
        var view = fromHolding ? Holdings.SelectedItem is HoldingView holding ? new StockView(holding.Row) : null
            : Stocks.SelectedItem as StockView;
        var id = fromHolding ? portfolio?.RunId : run?.RunId;
        if (id is null || view is null) return;
        await ExecuteAsync("正在读取证据卡…", async token =>
        {
            var sourceRun = run?.RunId == id ? run : await client.RunAsync(id, token);
            if (sourceRun.RunId != id) throw new System.IO.InvalidDataException();
            var evidence = await client.SecurityAsync(id, view.Row.Code, token);
            evidenceCard = evidence;
            FilingRows.ItemsSource=null;
            FilingHint.Text="";
            openedFromHolding = fromHolding;
            EventTab.Visibility = ReportTab.Visibility = HongKong ? Visibility.Collapsed : Visibility.Visible;
            var checks = evidence.Checks.ToDictionary(c => c.Item);
            SecurityTitle.Text = $"{view.Row.Name}   {view.Row.Code}    ·    {view.Industry}";
            Valuation.Text = $"截至 {sourceRun.AsOf:yyyy-MM-dd}    上市 {evidence.ListDate?.ToString("yyyy-MM-dd") ?? "—"}    " +
                $"收盘价 {Display.Number(evidence.Close)}    PE {view.Pe}    PB {view.Pb}    股息率 {view.Yield}    折价 {view.Discount}";
            if (HongKong)
                Valuation.Text = $"报价 {view.Updated}（香港）    价格 {Display.Number(evidence.Close)} 港元    上市 {evidence.ListDate?.ToString("yyyy-MM-dd") ?? "—"}    股息率 {view.Yield}";
            RuleSummary.Text = string.Join("      ", evidence.Rules.GroupBy(r => r.Outcome)
                .Where(g => g.Key != Outcome.NotApplicable).Select(g => $"{Display.Result(g.Key)}  {g.Count()} 项"));
            Rules.ItemsSource = evidence.Rules.Select(r => new
            {
                Rule = Display.Rule(r.RuleId),
                Tone = Display.Tone(Display.Result(r.Outcome)),
                Badge = r.RuleId switch
                {
                    "H6" or "H7" => "人工检查",
                    "H11" when !view.Row.IsFinancial => "仅展示",
                    "R11" when !view.Row.IsFinancial => "仅展示",
                    "R13" when !view.Row.IsFinancial => "人工检查",
                    _ => Display.Result(r.Outcome)
                },
                Value = Display.Value(r), Reason = Display.Basis(r, view.Row.IsFinancial, sourceRun.Parameters)
            }).ToArray();
            EventHint.Text = ScreeningCsv.DividendReview(evidence, sourceRun.AsOf);
            Events.ItemsSource = evidence.Events.OrderByDescending(c => c.ExDate).Select(c => new
            {
                Date = c.ExDate.ToString("yyyy-MM-dd") + (c.ExDate > sourceRun.AsOf ? " · 未到期" : ""), Cash = Display.Number(c.DividendPerShare, "0.#######"),
                Bonus = Display.Number(c.BonusPerShare, "0.#######")
            }).ToArray();
            ReportHint.Text = evidence.Reports.Length == 0 ? "暂无年报记录。" :
                $"金额单位为元，缺失以 — 表示。R10 对照 {sourceRun.AsOf.Year - 4}–{sourceRun.AsOf.Year - 2} 财年，含利息支出项仅供参考。";
            Reports.ItemsSource = evidence.Reports.OrderByDescending(r => r.FiscalYear).Select(r => new
            {
                r.FiscalYear, Flow = Display.Number(r.OperatingCashFlow), Capex = Display.Number(r.CapitalExpenditure),
                Free = Display.Number(r.OperatingCashFlow - r.CapitalExpenditure), Eps = Display.Number(r.BasicEps, "0.####"),
                Roe = r.DeductedRoePercent is null ? "—" : Display.Number(r.DeductedRoePercent) + "%",
                Profit = Display.Number(r.ParentNetProfit), Income = Display.Number(r.OperatingIncome),
                Receivable = Display.Number(r.AccountsReceivable), Cash = Display.Number(r.Cash),
                Debt = Display.Number(r.TotalDebt), Paid = Display.Number(r.DividendInterestCash)
            }).ToArray();
            editing = null;
            drafts.Clear();
            Checklist.Items.Clear();
            foreach (var guide in CheckGuide.For(view.Row))
            {
                var reference = ScreeningCsv.Reference(view.Row, evidence, guide.Item, sourceRun.AsOf);
                Checklist.Items.Add(new CheckView(guide with { Guide = (guide.Guide + " " + reference).Trim() },
                    checks.GetValueOrDefault(guide.Item)));
            }
            Checklist.SelectedIndex = 0;
            UpdateCheckProgress();
            EvidenceTabs.SelectedIndex = 0;
            Overview.Visibility = Visibility.Collapsed;
            Detail.Visibility = Visibility.Visible;
            Message(view.Row.CycleReview ? "R15 已标记周期复核，请查看人工检查中的压力情景。" :
                "人工检查结论与自动筛选结果分开记录。");
        });
    }

    private void UpdateCheckProgress()
    {
        var done = Checklist.Items.Cast<CheckView>().Count(c => c.Saved is not null);
        CheckProgress.Text = $"人工检查   {done} / {Checklist.Items.Count}  已完成";
    }

    private void CheckSelected(object sender, SelectionChangedEventArgs e)
    {
        RememberDraft();
        editing = Checklist.SelectedItem as CheckView;
        Editor.IsEnabled = Checklist.SelectedItem is CheckView;
        if (editing is not { } item) return;
        ExitKind.ItemsSource = item.Guide.Item == CheckItem.Dividend
            ? new[] { "取消分红", "大幅削减分红", "重大问题" } : new[] { "重大问题" };
        ExitKind.SelectedIndex = 0;
        CheckTitle.Text = item.Guide.Name;
        Guide.Text = item.Guide.Guide;
        Verdict.SelectedIndex = item.Saved is null ? -1 : (int)item.Saved.Decision;
        Note.Text = item.Saved?.Note ?? "";
        CheckedAt.Text = item.Saved is null ? "尚未检查" : $"上次核对 {Display.Time(item.Saved.CheckedAt)}（北京时间）";
        if (drafts.TryGetValue(item.Guide.Item, out var draft))
        {
            Verdict.SelectedIndex = draft.Verdict;
            Note.Text = draft.Note;
            CheckedAt.Text += " · 有未保存的修改";
        }
        UpdateExitControls();
    }

    private void RememberDraft()
    {
        if (editing is null) return;
        var saved = editing.Saved;
        if (Verdict.SelectedIndex == (saved is null ? -1 : (int)saved.Decision) && Note.Text == (saved?.Note ?? ""))
            drafts.Remove(editing.Guide.Item);
        else
            drafts[editing.Guide.Item] = (Verdict.SelectedIndex, Note.Text);
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        if (evidenceCard is not { } card || Checklist.SelectedItem is not CheckView item) return;
        if (Verdict.SelectedIndex < 0 || string.IsNullOrWhiteSpace(Note.Text))
        {
            Message("请选择结论并填写核对依据。", true);
            return;
        }
        var index = Checklist.SelectedIndex;
        var input = new CheckInput(item.Guide.Item, (Decision)Verdict.SelectedIndex, Note.Text.Trim());
        await ExecuteAsync("正在保存检查结论…", async token =>
        {
            var saved = await client.SaveAsync(card.RunId, card.Code, input, token);
            editing = null;
            drafts.Remove(item.Guide.Item);
            Checklist.Items[index] = item with { Saved = saved };
            Checklist.SelectedIndex = index;
            UpdateCheckProgress();
            UpdateReviewRow(card.RunId, card.Code);
            Message($"已保存“{item.Guide.Name}”的检查结论。");
        });
    }

    private void BackClick(object sender, RoutedEventArgs e)
    {
        RememberDraft();
        if (drafts.Count > 0 && MessageBox.Show(Window.GetWindow(this),
            $"有 {drafts.Count} 项人工检查尚未保存。放弃这些修改并返回清单？", "人工检查",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        drafts.Clear();
        editing = null;
        Detail.Visibility = Visibility.Collapsed;
        Overview.Visibility = Visibility.Visible;
        (openedFromHolding ? Holdings : Stocks).Focus();
        Message("");
    }
}
