using System.Windows;

namespace CRS.Plugins.EquityResearch.Wpf;

internal partial class ScreeningPage
{
    private ShadowPortfolio? portfolio;
    private Evidence? evidenceCard;
    private bool openedFromHolding;
    private string PortfolioName => HongKong ? "港股影子组合" : "A 股影子组合";

    private async Task RefreshPortfolioAsync(CancellationToken token)
    {
        try { ShowPortfolio(await client.PortfolioAsync(HongKong, token)); }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            Portfolio.Text = "读取失败";
            PortfolioHint.Text = $"无法读取{PortfolioName}，请刷新或检查后台插件版本。";
        }
    }

    private sealed record HoldingView(StockRow Row, HoldingExit? Exit, string Weight)
    {
        public string Industry => Row.Industry ?? "—";
        public string Yield => Display.Percent(Row.DividendYield);
        public string State => Exit?.Reason switch
        {
            null => "持有", ExitReason.RiskWarning => "剔除 · 风险警示",
            ExitReason.DividendCancelled => "剔除 · 取消分红", ExitReason.DividendCut => "剔除 · 大幅削减分红",
            _ => "剔除 · 重大问题"
        };
        public string Time => Display.Time(Exit?.RecordedAt);
        public string Reason => Exit?.Evidence ?? "—";
    }

    private void ShowPortfolio(ShadowPortfolio? data)
    {
        portfolio = data;
        if (data is null || data.Holdings.Length == 0)
        {
            Portfolio.Text = "暂未建立";
            PortfolioHint.Text = HongKong
                ? "港股初筛通过至少 20 只时，按 TTM 股息率排名选取前 30 只等权建仓。"
                : "暂无 A 股影子组合。";
            return;
        }
        var count = data.Holdings.Count(h => h.Exit is null);
        var initial = data.Holdings.Length;
        Portfolio.Text = $"持有 {count} 只";
        PortfolioHint.Text = $"{PortfolioName} · {data.AsOf:yyyy-MM-dd} 等权建仓 {initial} 只，持有 {count} 只，已剔除 {initial - count} 只。持有期内不补仓。"
            + (HongKong ? "按初筛股息率排名，分红及财务风险待复核。" : "");
        if (run?.RunId != data.RunId) ChangeHint.Text = $"本次未调仓。当前持仓见 {data.AsOf:yyyy-MM-dd} 建立的{PortfolioName}。";
        Holdings.ItemsSource = data.Holdings.Select(h => new HoldingView(h.Stock, h.Exit, Display.Percent(1m / initial))).ToArray();
        Holdings.SelectedIndex = 0;
    }

    private bool CanRemove() =>
        editing?.Saved is { Decision: Decision.Fail } saved && Verdict.SelectedIndex == (int)Decision.Fail &&
        Note.Text == saved.Note && evidenceCard is { } card && portfolio?.RunId == card.RunId &&
        portfolio.Holdings.Any(h => h.Stock.Code == card.Code && h.Exit is null);

    private void UpdateExitControls() =>
        ExitControls.Visibility = CanRemove() ? Visibility.Visible : Visibility.Collapsed;

    private async void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (!CanRemove() || portfolio is not { } current || evidenceCard is not { } card ||
            editing?.Saved is not { } check || ExitKind.SelectedItem is not string label) return;
        var reason = label switch
        {
            "取消分红" => ExitReason.DividendCancelled,
            "大幅削减分红" => ExitReason.DividendCut,
            _ => ExitReason.MajorFinding
        };
        if (MessageBox.Show(Window.GetWindow(this),
            $"确认因“{label}”从{PortfolioName}剔除 {SecurityTitle.Text}？\n依据：{check.Note}\n本期不再补仓，不会执行真实交易。",
            "确认剔除", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await ExecuteAsync("正在记录剔除依据…", async token =>
        {
            var exit = await client.RemoveAsync(card.RunId, card.Code, new(reason, check.Item, check.CheckedAt), token);
            if (exit.Reason != reason || exit.Evidence != check.Note)
                throw new ScreeningException("剔除回执与检查依据不符，请刷新组合核对。");
            ShowPortfolio(current with { Holdings = current.Holdings.Select(h =>
                h.Stock.Code == card.Code ? h with { Exit = exit } : h).ToArray() });
            UpdateExitControls();
            Message($"已从影子组合剔除 {card.Code}，原始建仓记录已保留。");
        });
    }

    // 与规则引擎使用相同的年报截止点和送转口径，情景值只辅助人工复核。
    internal static string Stress(Evidence evidence, DateOnly asOf)
    {
        var fiscal = asOf.Year - (asOf.Month >= 5 ? 1 : 2);
        if (evidence.Close is not > 0 ||
            evidence.Reports.FirstOrDefault(r => r.FiscalYear == fiscal)?.BasicEps is not { } eps)
            return "缺少收盘价或年报 EPS，情景待核。";
        foreach (var action in evidence.Events.Where(x => x.ExDate >= new DateOnly(fiscal, 12, 31) && x.ExDate <= asOf))
            eps /= 1m + action.BonusPerShare;
        var yield = Math.Max(0m, eps) * 0.8m * 0.4m / evidence.Close.Value;
        return $"以 {fiscal} 年送转调整后 EPS {Display.Number(eps, "0.####")} 元为基准，情景股息率 {Display.Percent(yield)}" +
            (yield >= 0.03m ? "，达到 3%。" : "，低于 3%。");
    }
}
