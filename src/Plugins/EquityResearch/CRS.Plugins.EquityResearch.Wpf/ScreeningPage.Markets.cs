using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace CRS.Plugins.EquityResearch.Wpf;

internal partial class ScreeningPage
{
    private bool HongKong { get; set; }

    private void SetStockColumns()
    {
        Stocks.FrozenColumnCount = 0;
        Stocks.Columns.Clear();
        if (HongKong)
            SetColumns(Stocks, ("名次", "Row.Rank"), ("代码", "Row.Code"), ("名称", "Row.Name"), ("筛选状态", "Badge"),
                ("股息率 TTM", "Yield"), ("PE TTM", "Pe"), ("PB", "Pb"), ("人工检查", "Review"), ("原因", "Reason"),
                ("市值（亿港元）", "Cap"), ("当日成交（万港元）", "Turnover"), ("报价时间（香港）", "Updated"));
        else
            SetColumns(Stocks, ("名次", "Row.Rank"), ("代码", "Row.Code"), ("名称", "Row.Name"),
                ("筛选状态", "Badge"), ("原因", "Reason"), ("折价", "Discount"), ("股息率", "Yield"),
                ("人工检查", "Review"), ("行业", "Industry"), ("PE TTM", "Pe"), ("PB MRQ", "Pb"),
                ("派息率", "Payout"), ("低谷股息率", "Trough"));
        Stocks.Columns.Insert(4, new DataGridTemplateColumn
        {
            Header = "雪球观点", CellTemplate = (DataTemplate)Resources["VoiceButton"], MinWidth = 95
        });
        Stocks.FrozenColumnCount = 3;
        Holdings.Columns.Clear();
        SetColumns(Holdings, ("代码", "Row.Code"), ("名称", "Row.Name"),
            HongKong ? ("建仓股息率 TTM", "Yield") : ("行业", "Industry"), ("状态", "State"),
            ("初始权重", "Weight"), ("建仓排名", "Row.Rank"), ("剔除时间（北京）", "Time"), ("剔除依据", "Reason"));
    }

    private void SwitchMarket()
    {
        // Ctrl 单击可能取消 ListBox 的单选，保持上一个有效市场及其筛选条件。
        if (Market.SelectedIndex is not (0 or 1))
        {
            Market.SelectedIndex = HongKong ? 1 : 0;
            return;
        }
        if (HongKong == (Market.SelectedIndex == 1)) return;
        HongKong = Market.SelectedIndex == 1;
        run = null;
        // 在两个市场间对照持仓或调仓记录时，保留当前页签。
        if (!PortfolioTab.IsSelected && !ChangeTab.IsSelected) Sections.SelectedIndex = 0;
        Scope.IsEnabled = true;
        Scope.SelectedIndex = 0;
        SetFailedRules();
        FailedRule.Visibility = Visibility.Collapsed;
        CycleOnly.IsChecked = false;
        RunScreen.Content = HongKong ? "同步并筛选" : "运行筛选";
        RunScreen.ToolTip = HongKong ? "同步并筛选港股" : "运行 A 股筛选";
        SearchText.Text = "";
        search = null;
        MarketTitle.Text = HongKong ? "港元股票共" : "共";
        EligibleTitle.Text = HongKong ? "行情初筛" : "入选";
        SetStockColumns();
        RefreshData();
    }

    // 只列会淘汰证券的自动规则。港股 H6、H7、H11 仅列示，H15 只标记复核。
    private void SetFailedRules()
    {
        FailedRule.SelectionChanged -= FilterChanged;
        FailedRule.Items.Clear();
        FailedRule.Items.Add(new ComboBoxItem { Content = "所有淘汰规则" });
        var rules = HongKong ? new[] { 1, 2, 3, 4, 5, 8, 9, 10, 12, 13, 14 }.Select(i => $"H{i}")
            : Enumerable.Range(1, 14).Except([11, 13]).Select(i => $"R{i}");
        foreach (var id in rules) FailedRule.Items.Add(new ComboBoxItem { Content = Display.Rule(id), Tag = id });
        FailedRule.SelectedIndex = 0;
        FailedRule.SelectionChanged += FilterChanged;
    }

    private string? search;
    private void SearchKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        SearchClick(sender, e);
    }

    private async void SearchClick(object sender, RoutedEventArgs e)
    {
        if (run is null) return;
        await ExecuteAsync("查找证券…", async token =>
        {
            search = string.IsNullOrWhiteSpace(SearchText.Text) ? null : SearchText.Text.Trim();
            ResetRows();
            await LoadAsync(0, token);
        });
    }

    private async void RunScreenClick(object sender, RoutedEventArgs e) =>
        await ExecuteAsync("正在提交筛选任务…", async token =>
        {
            if (!await client.RunScreenAsync(HongKong, token))
            {
                // 上次失败后的重试也占用同一任务，未到重试时间不会立即执行。
                Message("该任务已在执行或等待重试，本次未重新提交。可在任务中心查看；需要立即执行时，先取消该任务再运行。", true);
                return;
            }
            Message(HongKong ? "已提交港股行情同步，任务中心可查看进度。完成后运行“同步港股年报与分红并复筛”，再点击刷新。" :
                "已按已下载数据提交 A 股筛选，任务完成后请刷新。");
        });

    private async Task RefreshHongKongAsync(CancellationToken token)
    {
        var state = await client.HongKongAsync(token);
        var message = state?.Status switch
        {
            null => "尚无港股数据，请点击右上角的运行图标同步并筛选港股。",
            "AuthorizationFailed" or "NotConfigured" or "PermissionDenied" =>
                "富途行情未授权或未启用。请在设置核对 AppKey、公钥和 quote:read 权限后重新同步。",
            "Running" => $"港股同步中，已请求 {state.Processed} / {state.Securities} 只。",
            "Succeeded" => "按富途 TTM 股息率降序排列。财报规则已判定的项目不再列入人工检查，其余项目和流动性仍需核对。",
            "RateLimited" => "来源限流，待冷却后再同步。",
            "InsufficientCoverage" or "MissingFields" => "同日报价覆盖不足或缺少估值字段，未生成新清单。",
            _ => $"本次同步未完成（{state.Status}），请检查任务中心。"
        };
        CoverageHint.Text = message;
        if (state != null)
        {
            Datasets.ItemsSource = new[]
            {
                new { Dataset = "港交所 · 港元股票", LastSuccess = "—", Rows = state.Securities, Missing = "—", Progress = $"尝试于 {Display.Time(state.Attempted)}" },
                new { Dataset = "富途 · 已处理代码", LastSuccess = state.Status == "Succeeded" ? Display.Time(state.Attempted) : "—",
                    Rows = state.Processed, Missing = "—", Progress = state.Status }
            };
        }
        if (state?.Run is not { } summary)
        {
            PortfolioHint.Text = "当前没有可用的港股筛选批次，尚未读取影子组合。";
            Empty.Text = message;
            Message(message, state != null);
            return;
        }
        if (!summary.RunId.StartsWith("HK-", StringComparison.Ordinal)) throw new System.IO.InvalidDataException();
        ShowSummary(summary);
        var catalog = summary.RuleVersion == "hk-directory";
        if (catalog || summary.Eligible == 0) Scope.SelectedIndex = 2;
        Scope.IsEnabled = !catalog;
        run = summary;
        Filters.IsEnabled = true;
        if (catalog)
        {
            Eligible.Text = Missing.Text = "—";
            EligibleRate.Text = "";
            AsOf.Text = $"目录获取日 {summary.AsOf:yyyy-MM-dd}    ·    港股    ·    未筛选";
            Counts.ItemsSource = null;
        }
        MarketNote.Text = "港元主板与创业板 · 上市满 3 年 · PB 和当日成交额仅列示" +
            (summary.RuleVersion == "hk-value-v1" ? " · 本批次未含财报规则" : " · 财报规则只淘汰“不通过”，缺数据转人工");
        if (state.Status != "Succeeded")
        {
            Notice.Visibility = Visibility.Visible;
            Preview.Text = (catalog ? "仅展示目录。 " : "保留上次清单。 ") + message;
        }
        await LoadAsync(0, token);
        await RefreshPortfolioAsync(token);
        if (catalog) ListHint.Text = "仅展示港元股票目录，尚未筛选。";
        else if (state.Status == "Succeeded") ListHint.Text = message;
        if (state.Status != "Succeeded") Message(message, state.Status != "Running");
    }

    private void UpdateReviewRow(string id, string code)
    {
        if (run?.RunId != id || Stocks.ItemsSource is not StockView[] items) return;
        var index = Array.FindIndex(items, item => item.Row.Code == code);
        if (index < 0) return;
        var saved = Checklist.Items.Cast<CheckView>().Where(item => item.Saved != null).ToArray();
        items[index].UpdateReview(saved.Length, saved.Count(item => item.Saved!.Decision != Decision.Pass));
    }

    private async void ExportChecksClick(object sender, RoutedEventArgs e)
    {
        if (run is not { Eligible: > 0 } current) return;
        var dialog = new SaveFileDialog { Filter = "CSV 文件|*.csv",
            FileName = $"价值红利复核-{(HongKong ? "港股" : "A股")}-{current.AsOf:yyyyMMdd}.csv" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        await ExecuteAsync("正在读取入选股检查依据…", async token =>
        {
            var count = await ScreeningCsv.ExportReviewsAsync(client, current, dialog.FileName,
                done => Message($"已读取 {done} / {current.Eligible} 只入选股…"), token);
            Message($"已导出 {current.Eligible} 只证券的 {count} 项检查记录。");
        }, export: true);
    }
}
