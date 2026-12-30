using System.Globalization;

namespace CRS.Plugins.EquityResearch.Wpf;

internal static class Display
{
    public static readonly string[] Names = ["上市时长", "风险警示", "估算总市值", "日均成交额", "市盈率",
        "市净率", "股息率", "连续分红", "扣非加权 ROE", "自由现金流扣除分红", "现金减负债", "应收与营收增速差",
        "人工排查", "利润派息率", "低谷股息率"];

    public static string Rule(string id) =>
        id.StartsWith('R') && int.TryParse(id.AsSpan(1), out var n) && n >= 1 && n <= Names.Length
            ? $"{id}   {Names[n - 1]}" : id;

    public static string Number(decimal? value, string format = "#,##0.00") =>
        value?.ToString(format, CultureInfo.InvariantCulture) ?? "—";
    public static string Percent(decimal? value) => Number(value, "0.00%");
    public static string Time(DateTimeOffset? value) => value?.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm") ?? "—";
    public static string Industry(StockRow row) =>
        (row.Industry ?? "行业未知") + (row.IsFinancial ? " · 金融" : "");
    public static string Conclusion(StockRow row) => row.Eligible ? row.Rank is null ? "入选 · 未排名" : "入选" : "未入选";

    public static string Value(RuleFact fact) => fact.Value is null ? "—" : fact.RuleId switch
    {
        "R3" or "R4" or "R10" or "R11" => Number(fact.Value) + " 元",
        "R7" or "R14" or "R15" => Percent(fact.Value),
        "R9" => Number(fact.Value) + "%",
        "R12" => Number(fact.Value * 100m) + " 个百分点",
        _ => Number(fact.Value)
    };

    public static string Parameter(string key, decimal value) => key.ToLowerInvariant() switch
    {
        "minmarketcap" => $"市值 ≥ {Number(value / 1e8m)} 亿元",
        "minturnover" => $"日均成交额 ≥ {Number(value / 10000m)} 万元",
        "maxpe" => $"PE ≤ {value}", "maxpb" => $"PB ≤ {value}",
        "minyield" => $"股息率 ≥ {Percent(value)}", "minpayout" => $"派息率 ≥ {Percent(value)}",
        "minpayoutfinancial" => $"金融股派息率 ≥ {Percent(value)}",
        "maxreceivablegap" => $"应收增速差 ≤ {value * 100m} 个百分点",
        "troughyieldflag" => $"低谷股息率复核线 {Percent(value)}", "roecap" => $"ROE 上限 {Percent(value)}",
        "portfoliosize" => $"目标 {value} 只", "minportfoliosize" => $"至少 {value} 只",
        "maxperindustry" => $"单行业 ≤ {value} 只", "keeprank" => $"保留前 {value} 名",
        "swapgap" => $"换股差额 ≥ {value * 100m} 个百分点", _ => $"{key} = {value}"
    };

    public static string Result(Outcome value) => value switch
    {
        Outcome.Pass => "通过", Outcome.Fail => "不通过", Outcome.Flag => "周期复核",
        Outcome.Missing => "数据缺失", Outcome.NotCollected => "未采集", _ => "不适用"
    };
    public static string Verdict(Decision? value) => value switch
    {
        Decision.Pass => "通过", Decision.Fail => "不通过", Decision.Uncertain => "存疑", _ => "待检查"
    };

    public static string Tone(string label) => label switch
    {
        "通过" or "入选" => "Good",
        "不通过" or "未入选" => "Failed",
        "周期复核" or "数据缺失" or "存疑" => "Review",
        _ => "Neutral"
    };
}

internal sealed record StockView(StockRow Row)
{
    public string Industry => Display.Industry(Row);
    public string Badge => Row is { Eligible: true, CycleReview: true } ? "周期复核" : Display.Conclusion(Row);
    public string Tone => Display.Tone(Badge);
    public string Reason => Row.CycleReview ? "周期复核 · " + (Row.Reason ?? "见 R15") : Row.Reason ?? "—";
    public string Discount => Display.Percent(Row.Discount);
    public string Yield => Display.Percent(Row.DividendYield);
    public string Payout => Display.Percent(Row.Payout);
    public string Trough => Display.Percent(Row.TroughYield);
    public string Pe => Display.Number(Row.PeTtm);
    public string Pb => Display.Number(Row.PbMrq);
}

internal sealed record CheckGuide(CheckItem Item, string Name, string Guide)
{
    public static IEnumerable<CheckGuide> For(StockRow row)
    {
        if (!row.IsFinancial)
        {
            yield return new(CheckItem.Goodwill, "商誉", "年报资产负债表 · 商誉是否不超过归母净资产的 30%？");
            yield return new(CheckItem.Inventory, "存货", "年报资产负债表 · 存货增速是否明显快于营收？");
            yield return new(CheckItem.RestrictedCash, "受限资金", "年报附注 · 记录受限比例，扣除后能否覆盖一年内到期的有息负债？");
            yield return new(CheckItem.Pledge, "大股东质押", "交易所公告、质押统计 · 控股股东质押比例是否不超过 50%？");
        }
        yield return new(CheckItem.Dividend, "分红可持续", "年报、分红公告 · 是否借款或融资分红？核对分红所属年度和 R8 除息年。");
        yield return new(CheckItem.OneOff, "一次性收益", "年报非经常性损益表 · 解释近三年扣非利润与归母利润的差异。");
        if (row.CycleReview)
            yield return new(CheckItem.Cycle, "周期股压力情景", "记录售价、单位成本、长协覆盖和扩产时间，区分披露值与假设。假设 EPS 再降 20%、派息率 40%，情景股息率能否达到 3%？请与 R7 分列。");
    }
}
