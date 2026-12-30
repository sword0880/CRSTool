using System.Globalization;
using System.IO;
using System.Text;

namespace CRS.Plugins.EquityResearch.Wpf;

internal static partial class ScreeningCsv
{
    // 对照冻结证据卡与 R7，未来除息事件只提示，既不计现金也不参与送转调整。
    internal static string DividendReview(Evidence card, DateOnly day)
    {
        var events = card.Events.Where(x => x.ExDate <= day && x.ExDate > day.AddYears(-1)).ToArray();
        var cash = events.Sum(e => e.DividendPerShare / events.Where(a => a.ExDate >= e.ExDate)
            .Aggregate(1m, (factor, a) => factor * (1 + a.BonusPerShare)));
        var pending = card.Events.Count(x => x.ExDate > day);
        var hint = pending == 0 ? "" : $" 另有 {pending} 笔尚未除息，已排除。";
        if (card.Events.Length >= 30 && card.Events.Min(e => e.ExDate) > day.AddYears(-1))
            return "证据卡事件已达 30 条上限，需核对完整记录。" + hint;
        if (card.Close is not > 0 || card.Events.Length == 0) return "缺少收盘价或分红记录，暂不能复算。" + hint;
        var rate = cash / card.Close.Value;
        var check = card.Rules.FirstOrDefault(r => r.RuleId == "R7")?.Value;
        var result = check is null ? "原规则无数值" : Math.Abs(check.Value - rate) < 0.000001m ? "与 R7 一致" : "与 R7 有差异，请核对";
        return $"截至 {day:yyyy-MM-dd} 近一年每股现金 {Display.Number(cash, "0.######")} 元（已调整送转），复算股息率 {Display.Percent(rate)}，{result}。" + hint;
    }

    internal static string Reference(StockRow row, Evidence card, CheckItem item, DateOnly day)
    {
        if (row.Code.StartsWith("HK.", StringComparison.Ordinal))
            return item switch
            {
                CheckItem.Dividend => $"富途 TTM 股息率 {Display.Percent(row.DividendYield)}，待核普通及特别股息。",
                CheckItem.Valuation => $"PE TTM {Display.Number(row.PeTtm)}，PB {Display.Number(row.PbMrq)}，市值 {Display.Number(row.MarketCap / 1e8m)} 亿港元。",
                CheckItem.Liquidity => $"当日成交额 {Display.Number(row.Turnover / 1e4m)} 万港元，报价时间 {Display.Time(row.Updated)}。",
                _ => ""
            };
        var year = day.Year - (day.Month >= 5 ? 1 : 2);
        var report = card.Reports.FirstOrDefault(r => r.FiscalYear == year);
        var previous = card.Reports.FirstOrDefault(r => r.FiscalYear == year - 1);
        return item switch
        {
            CheckItem.Dividend => DividendReview(card, day),
            CheckItem.Inventory when previous?.OperatingIncome > 0 && report?.OperatingIncome != null =>
                $"{year} 年营收同比 {Display.Percent(report.OperatingIncome / previous.OperatingIncome - 1m)}，待与年报存货增速比较。",
            CheckItem.RestrictedCash when report?.Cash != null =>
                $"{year} 年货币资金 {Display.Number(report.Cash / 1e8m)} 亿元，待扣除受限部分。",
            CheckItem.OneOff when report?.ParentNetProfit != null =>
                $"{year} 年归母净利润 {Display.Number(report.ParentNetProfit / 1e8m)} 亿元，待核扣非差额。",
            CheckItem.Cycle => ScreeningPage.Stress(card, day),
            _ => ""
        };
    }

    public static async Task<int> ExportReviewsAsync(ScreeningClient client, RunSummary run, string path,
        Action<int> progress, CancellationToken token)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var codes = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        try
        {
            await using (var writer = new StreamWriter(new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None),
                new UTF8Encoding(true)))
            {
                await writer.WriteLineAsync("筛选日,市场,批次,名次,代码,名称,项目,人工结论,检查依据及出处,检查时间（北京）,系统参考,待核内容");
                while (codes.Count < run.Eligible)
                {
                    var page = await client.RowsAsync(run.RunId, new(RowScope.Eligible), codes.Count, token);
                    if (page.Total != run.Eligible) throw new InvalidDataException();
                    foreach (var row in page.Rows)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!row.Eligible || !codes.Add(row.Code)) throw new InvalidDataException();
                        var card = await client.SecurityAsync(run.RunId, row.Code, token);
                        var saved = card.Checks.ToDictionary(c => c.Item);
                        foreach (var guide in CheckGuide.For(row))
                        {
                            var check = saved.GetValueOrDefault(guide.Item);
                            await writer.WriteLineAsync(string.Join(",", run.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                                row.Code.StartsWith("HK.", StringComparison.Ordinal) ? "港股" : "沪深A股", Cell(run.RunId),
                                row.Rank?.ToString(CultureInfo.InvariantCulture), Cell(row.Code), Cell(row.Name), Cell(guide.Name),
                                Display.Verdict(check?.Decision), Cell(check?.Note), Cell(Display.Time(check?.CheckedAt)),
                                Cell(Reference(row, card, guide.Item, run.AsOf)), Cell(guide.Guide)));
                            count++;
                        }
                        progress(codes.Count);
                        if (codes.Count < run.Eligible) await Task.Delay(180, token);
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
            return count;
        }
        finally { File.Delete(temp); }
    }
}
