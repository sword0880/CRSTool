using System.Globalization;

namespace CRS.Plugins.EquityResearch.Wpf;

internal static class Display
{
    public static readonly string[] Names = ["上市时长", "风险警示", "估算总市值", "日均成交额", "市盈率",
        "市净率", "股息率", "连续分红", "扣非加权 ROE", "自由现金流扣除分红", "现金减负债合计", "应收与营收增速差",
        "人工排查", "利润派息率", "低谷股息率"];

    public static string Rule(string id) =>
        id switch
        {
            "H1" => "H1   报价与交易状态", "H2" => "H2   上市时长", "H3" => "H3   总市值",
            "H4" => "H4   市盈率 TTM", "H5" => "H5   股息率 TTM", "H6" => "H6   市净率",
            "H7" => "H7   当日成交额", "H8" => "H8   连续分红", "H9" => "H9   盈利",
            "H10" => "H10  自由现金流覆盖股息", "H11" => "H11  现金减有息借款", "H12" => "H12  应收与营收增速差",
            "H13" => "H13  商誉与存货", "H14" => "H14  利润派息率", "H15" => "H15  低谷股息率",
            _ => id.StartsWith('R') && int.TryParse(id.AsSpan(1), out var n) && n >= 1 && n <= Names.Length
            ? $"{id}   {Names[n - 1]}" : id
        };

    public static string Number(decimal? value, string format = "#,##0.00") =>
        value?.ToString(format, CultureInfo.InvariantCulture) ?? "—";
    public static string Percent(decimal? value) => Number(value, "0.00%");
    public static string Time(DateTimeOffset? value) => value?.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm") ?? "—";
    public static string Industry(StockRow row) => row.Code.StartsWith("HK.", StringComparison.Ordinal) ? "港股 · HKD" :
        (row.Industry ?? "行业未知") + (row.IsFinancial ? " · 金融" : "");
    public static string Conclusion(StockRow row) => row.Code.StartsWith("HK.", StringComparison.Ordinal)
        ? row.Eligible ? "初筛通过" : row.Reason?.StartsWith("缺数据", StringComparison.Ordinal) == true ? "待补数据" : "未通过" : row.Eligible ? row.Rank is null ? "入选 · 未排名" : "入选" : "未入选";

    public static string Value(RuleFact fact) => fact.Value is null ? "—" : fact.RuleId switch
    {
        "H1" or "H3" or "H7" => Number(fact.Value) + " 港元",
        "H5" or "H13" or "H14" or "H15" => Percent(fact.Value),
        "H8" => Number(fact.Value, "0") + " 年",
        "H9" => Number(fact.Value) + "%",
        "H12" => Number(fact.Value * 100m) + " 个百分点",
        "R3" or "R4" or "R10" or "R11" => Number(fact.Value) + " 元",
        "R7" or "R14" or "R15" => Percent(fact.Value),
        "R9" => Number(fact.Value) + "%",
        "R12" => Number(fact.Value * 100m) + " 个百分点",
        _ => Number(fact.Value)
    };

    public static string Parameter(string key, decimal value) => key.ToLowerInvariant() switch
    {
        "minhkdcap" => $"市值 ≥ {Number(value / 1e8m)} 亿港元",
        "minmarketcap" => $"市值 ≥ {Number(value / 1e8m)} 亿元",
        "minturnover" => $"日均成交额 ≥ {Number(value / 10000m)} 万元",
        "maxpe" => $"PE ≤ {value}", "maxpb" => $"PB ≤ {value}",
        "minyield" => $"股息率 ≥ {Percent(value)}", "minpayout" => $"派息率 ≥ {Percent(value)}",
        "minpayoutfinancial" => $"金融股派息率 ≥ {Percent(value)}",
        "maxreceivablegap" => $"应收增速差 ≤ {Number(value * 100m, "0.##")} 个百分点",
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

    // 只解释这次运行的参数，不用当前默认值补写历史阈值。
    public static string Basis(RuleFact rule, bool financial, IReadOnlyDictionary<string, decimal> parameters)
    {
        if (!string.IsNullOrWhiteSpace(rule.Reason)) return rule.Reason;
        if (rule.Outcome == Outcome.NotCollected) return "预筛已排除，未采集此项数据";
        if (financial && rule.Outcome == Outcome.NotApplicable) return "金融股不适用";
        string Limit(string key, string fallback)
        {
            foreach (var (name, value) in parameters)
                if (name.Equals(key, StringComparison.OrdinalIgnoreCase)) return Parameter(name, value);
            return fallback;
        }
        return rule.RuleId switch
        {
            "R1" => "截至筛选日上市满 3 年",
            "R2" => "按证券名称识别风险警示和退市标记",
            "R3" => Limit("MinMarketCap", "收盘价 × 年报估算股本"),
            "R4" => "近 20 个交易日 · " + Limit("MinTurnover", "日均成交额"),
            "R5" => "PE TTM 为正 · " + Limit("MaxPe", "按本次市盈率上限核对"),
            "R6" => "PB MRQ 为正 · " + Limit("MaxPb", "按本次市净率上限核对"),
            "R7" => "近 12 个月已除息 · " + Limit("MinYield", "按送转换算每股现金"),
            "R8" => "近 3 个完整自然年每年均有现金分红",
            "R9" => "最近年报扣非加权 ROE > 0",
            "R10" => "三年自由现金流合计 ≥ 对应现金分红合计",
            "R11" => "年报现金减负债合计（同花顺无有息负债分项，不是净现金），仅作参考",
            "R12" => Limit("MaxReceivableGap", "应收账款增速减营业收入增速"),
            "R13" => "在人工检查中核对商誉、存货、受限资金和质押",
            "R14" => Limit(financial ? "MinPayoutFinancial" : "MinPayout", "三年每股现金分红与对应每股收益之比"),
            "R15" => Limit("TroughYieldFlag", "按五年最低每股收益估算") + "，仅提示复核",
            _ => "—"
        };
    }
    public static string Verdict(Decision? value) => value switch
    {
        Decision.Pass => "通过", Decision.Fail => "不通过", Decision.Uncertain => "存疑", _ => "待检查"
    };

    public static string Tone(string label) => label switch
    {
        "通过" or "入选" => "Good",
        "不通过" or "未入选" => "Failed",
        "入选 · 复核" or "周期复核" or "数据缺失" or "存疑" => "Review",
        _ => "Neutral"
    };
}

internal sealed class StockView(StockRow row) : System.ComponentModel.INotifyPropertyChanged
{
    public StockRow Row { get; private set; } = row;
    public string EvidenceHint => $"{Row.Name}（{Row.Code}）· 双击或按 Enter 查看证据卡";
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public string Voice { get; private set; } = "统计中…";
    public string VoiceTip { get; private set; } = $"查看{row.Name}的雪球观点";
    public void SetVoice(int? people, int days, bool failed = false)
    {
        Voice = people.HasValue ? $"{people} 人提及" : failed ? "暂不可用" : "统计中…";
        VoiceTip = $"{Row.Name} · 截至筛选日近 {days} 天 · {Voice}，点击查看雪球观点";
        PropertyChanged?.Invoke(this, new(nameof(Voice)));
        PropertyChanged?.Invoke(this, new(nameof(VoiceTip)));
    }

    public void UpdateReview(int reviewed, int concerns)
    {
        Row = Row with { Reviewed = reviewed, Concerns = concerns };
        PropertyChanged?.Invoke(this, new(nameof(Review)));
    }
    public string Review => $"{Row.Reviewed}/{CheckGuide.For(Row).Count()}" + (Row.Concerns > 0 ? $" · {Row.Concerns} 项关注" : "");
    public string Cap => Display.Number(Row.MarketCap / 100000000m);
    public string Turnover => Display.Number(Row.Turnover / 10000m);
    public string Updated => Display.Time(Row.Updated);
    public string Industry => Display.Industry(Row);
    public string Badge => Row is { Eligible: true, CycleReview: true } ? "入选 · 复核" : Display.Conclusion(Row);
    public string Tone => Display.Tone(Badge);
    public string Reason => Row.CycleReview && !Row.Eligible ? "周期复核 · " + (Row.Reason ?? "见 R15") : Row.Reason ?? "—";
    public string Discount => Display.Percent(Row.Discount);
    public string Yield => Display.Percent(Row.DividendYield);
    public string Payout => Display.Percent(Row.Payout);
    public string Trough => Display.Percent(Row.TroughYield);
    public string Pe => Display.Number(Row.PeTtm);
    public string Pb => Display.Number(Row.PbMrq);
}

internal sealed record CheckGuide(CheckItem Item, string Name, string Guide)
{
    // 港股财报规则已给出结论的项目不再列入人工检查，结论见证据卡的 H8–H15。
    public static IEnumerable<CheckGuide> For(StockRow row) =>
        All(row).Where(g => row.Automated is not { } done || !done.Contains(g.Item));

    private static IEnumerable<CheckGuide> All(StockRow row)
    {
        if (row.Code.StartsWith("HK.", StringComparison.Ordinal))
        {
            yield return new(CheckItem.Valuation, "估值与口径", "核对行业、报表币种、股份类别及 PB。非金融股参考 PB 不高于 1.5 倍，金融股注明适用口径。");
            yield return new(CheckItem.Liquidity, "成交额", "快照只列当日成交额。请另核 20 个交易日平均成交额及停牌记录。");
            yield return new(CheckItem.Profitability, "盈利质量", "核实扣除非经常性项目后的盈利和净资产回报率，核对会计年度。");
            yield return new(CheckItem.CashFlow, "现金流覆盖", "核对三年经营净现金流减资本开支与实际股息，金融企业说明适用性。");
            yield return new(CheckItem.NetDebt, "净现金", "核对受限存款和全部有息债务，统一报告币种，不能用负债合计替代。");
            yield return new(CheckItem.Receivables, "应收款项", "比较应收账款与营收增速，核对应收账龄及减值。");
            yield return new(CheckItem.Payout, "派息率与低谷", "核对三年普通派息率、五年最低 EPS 和特别股息，区分不同币种。");
        }
        if (!row.IsFinancial)
        {
            yield return new(CheckItem.Goodwill, "商誉", "年报资产负债表 · 商誉是否不超过归母净资产的 30%？");
            yield return new(CheckItem.Inventory, "存货", "年报资产负债表 · 存货增速是否明显快于营收？");
            yield return new(CheckItem.RestrictedCash, "受限资金", "年报附注 · 记录受限比例，扣除后能否覆盖一年内到期的有息负债？");
            yield return new(CheckItem.Pledge, "大股东质押", "交易所公告、质押统计 · 控股股东质押比例是否不超过 50%？");
        }
        yield return new(CheckItem.Dividend, "分红可持续", row.Code.StartsWith("HK.", StringComparison.Ordinal)
            ? "核对近三个完整自然年除息、普通与特别股息、股息币种、汇率及资金来源。记录披露易公告日期和出处。"
            : "年报、分红公告 · 是否借款或融资分红？核对分红所属年度和 R8 除息年。");
        yield return new(CheckItem.OneOff, "一次性收益", "年报非经常性损益表 · 解释近三年扣非利润与归母利润的差异。");
        if (row.CycleReview)
            yield return new(CheckItem.Cycle, "周期股压力情景", "记录售价、单位成本、长协覆盖和扩产时间，区分披露值与假设。假设 EPS 再降 20%、派息率 40%，情景股息率能否达到 3%？请与 R7 分列。");
    }
}
