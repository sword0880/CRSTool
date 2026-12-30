using System.Security.Cryptography;
using System.Text.Json;
using CRS.Plugins.EquityResearch.Core;
using static CRS.Plugins.EquityResearch.Core.RuleOutcome;

internal static partial class Program
{
    private static readonly DateOnly AsOf = new(2027, 5, 6);
    private static readonly DateOnly[] Days = Enumerable.Range(0, AsOf.DayNumber - new DateOnly(2026, 1, 1).DayNumber + 1)
        .Select(i => new DateOnly(2026, 1, 1).AddDays(i))
        .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).ToArray();
    private static readonly SecurityInput Sample = new(new("600001.SH", "测试样本", new(2010, 1, 1), false, "家电"),
        new(8m, 1m), Days.Select(d => new DailyBar(d, 10m, 100_000_000m)).ToArray(),
        Enumerable.Range(2024, 3).Select(y => new CashEvent(new(y, 7, 1), 0.6m, 0m)).ToArray(),
        Enumerable.Range(2022, 5).Select(y => new AnnualReport(y, 1e9m, 1m, y == 2026 ? 1.05e10m : 1e10m,
            y == 2026 ? 1.05e9m : 1e9m, 1.5e9m, 3e8m, 3e9m, 1e9m, 15m)).ToArray());

    private static ScreeningInput Input(params SecurityInput[] stocks) =>
        new(AsOf, ValueDividendScreen.RuleVersion, new(), Days, stocks, []);
    private static SecurityInput Reports(Func<AnnualReport, AnnualReport> change, int? year = null) =>
        Sample with { Reports = Sample.Reports.Select(r => year == null || r.FiscalYear == year ? change(r) : r).ToArray() };
    private static SecurityInput Cash(decimal perShare, int? year = null) =>
        Sample with { Events = Sample.Events.Select(e => year == null || e.ExDate.Year == year
            ? e with { DividendPerShare = perShare } : e).ToArray() };
    private static SecurityInput Bank(SecurityInput input) =>
        input with { Security = input.Security with { IsFinancial = true } };
    private static bool Equal(decimal? actual, decimal? expected) =>
        actual is null ? expected is null : decimal.Round(actual.Value, 4) == expected;
    private static bool Rule(SecurityResult row, int id, RuleOutcome outcome, decimal? value, string? reason = null)
    {
        var rule = row.Rules[id - 1];
        return rule.RuleId == $"R{id}" && rule.Outcome == outcome && Equal(rule.Value, value) && rule.Reason == reason;
    }
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS 价值红利：" + label);
    }

    private static void Case(string label, SecurityInput stock, bool prefilter, Func<SecurityResult, bool> expected)
    {
        var input = Input(stock);
        var row = ValueDividendScreen.Run(input).Securities.Single();
        var before = ValueDividendScreen.Prefilter(Input(stock with { Reports = [] }));
        Check(row.Rules.Select(r => r.RuleId).SequenceEqual(Enumerable.Range(1, 15).Select(i => $"R{i}")) &&
            row.Eligible == row.Rules.Take(14).All(r => r.Outcome is Pass or NotApplicable) &&
            row.DividendYield == row.Rules[6].Value && row.CycleReview == (row.Rules[14].Outcome == Flag) &&
            before.SequenceEqual(prefilter ? [stock.Security.Code] : Array.Empty<string>()) &&
            before.SequenceEqual(ValueDividendScreen.Prefilter(input)) && expected(row), label);
    }

    private static void Main()
    {
        Case("基准样本与 15 项规则顺序", Sample, true, r =>
            r.Eligible && !r.CycleReview && r.Rank == 1 && Equal(r.Discount, 0.3963m) &&
            Rule(r, 3, Pass, 1e10m) && Rule(r, 4, Pass, 1e8m) && Rule(r, 7, Pass, 0.06m) &&
            Rule(r, 10, Pass, 1.8e9m) && Rule(r, 11, NotApplicable, 2e9m) &&
            Rule(r, 12, Pass, 0m) && Rule(r, 14, Pass, 0.6m) && Rule(r, 15, Pass, 0.06m));
        Case("1 风险警示", Sample with { Security = Sample.Security with { Name = "*ST测试" } }, false,
            r => Rule(r, 2, Fail, null, "名称含风险警示标记"));
        Case("2 上市年限", Sample with { Security = Sample.Security with { ListDate = new(2025, 1, 1) } }, false,
            r => Rule(r, 1, Fail, null, "上市未满 3 年"));
        Case("3 低 EPS 不能估算股本", Reports(r => r with { BasicEps = 0.05m }, 2026), true,
            r => Rule(r, 3, Missing, null, "股本无法估算") && Rule(r, 15, Flag, 0.003m, "低谷股息率低于门槛"));
        Case("4 成交额不足", Sample with { Bars = Sample.Bars.Select(b => b with { Turnover = 1e7m }).ToArray() },
            false, r => Rule(r, 4, Fail, 1e7m, "成交额低于门槛"));
        Case("5 停牌按零计", Sample with { Bars = [.. Sample.Bars.SkipLast(16), Sample.Bars[^1]] }, false,
            r => Rule(r, 4, Fail, 25_000_000m, "成交额低于门槛"));
        Case("6 筛选日无收盘", Sample with { Bars = Sample.Bars.SkipLast(1).ToArray() }, false,
            r => new[] { 3, 7, 15 }.All(i => Rule(r, i, Missing, null, "筛选日无收盘价")));
        Case("7a PE 缺失", Sample with { Valuation = new(null, 1m) }, false, r => Rule(r, 5, Missing, null, "PE 为空"));
        Case("7b PE 为负", Sample with { Valuation = new(-3m, 1m) }, false, r => Rule(r, 5, Fail, -3m, "亏损"));
        Case("7c PE 超限", Sample with { Valuation = new(16m, 1m) }, false, r => Rule(r, 5, Fail, 16m, "PE 高于上限"));
        var highPb = Sample with { Valuation = new(8m, 1.6m) };
        Case("8 PB 超限仍计算折价", highPb, false, r => Rule(r, 6, Fail, 1.6m, "PB 高于上限") &&
            Equal(r.Discount, 0.0342m) && r.Rank is null);
        Case("9 金融股豁免与折价", Bank(highPb), true, r => r.Eligible && Equal(r.Discount, 0.0342m) &&
            new[] { 6, 10, 11, 12 }.All(i => r.Rules[i - 1].Outcome == NotApplicable));
        Case("10 股息率不足但派息率达标", Cash(0.3m, 2026), false,
            r => Rule(r, 7, Fail, 0.03m, "股息率低于门槛") && Rule(r, 14, Pass, 0.5m));
        Case("11 断红年份", Sample with { Events = [Sample.Events[0], Sample.Events[2]] }, false,
            r => Rule(r, 8, Fail, null, "2025 年无现金分红") && Rule(r, 7, Pass, 0.06m));
        Case("12 送转换算", Sample with { Events = [.. Sample.Events, new(new(2026, 9, 1), 0m, 0.5m)] }, true,
            r => Rule(r, 7, Pass, 0.04m) && Rule(r, 14, Pass, 0.6m) && Rule(r, 15, Pass, 0.04m));
        Case("13 最新 ROE 缺失", Reports(r => r with { DeductedRoePercent = null }, 2026), true,
            r => Rule(r, 9, Missing, null, "扣非 ROE 为空") && r is { Discount: null, Rank: null, Eligible: false });
        Case("14 扣非亏损", Reports(r => r with { DeductedRoePercent = -1m }, 2026), true,
            r => Rule(r, 9, Fail, -1m, "扣非 ROE 不为正"));
        Case("15 现金流不足", Reports(r => r with { CapitalExpenditure = 1e9m }), true,
            r => Rule(r, 10, Fail, -3e8m, "自由现金流不足以覆盖分红"));
        Case("16 应收增速过快", Reports(r => r with { AccountsReceivable = 1.3e9m }, 2026), true,
            r => Rule(r, 12, Fail, 0.25m, "应收增速明显快于营收"));
        Case("17 金融股派息率", Bank(Cash(0.4m)), true, r => Rule(r, 7, Pass, 0.04m) && Rule(r, 14, Pass, 0.4m));
        Case("18 非金融股派息率", Cash(0.4m), true, r => Rule(r, 14, Fail, 0.4m, "派息率低于门槛"));
        Case("19 周期复核不淘汰", Reports(r => r with { BasicEps = 0.3m }, 2023), true,
            r => Rule(r, 14, Pass, 0.7826m) && Rule(r, 15, Flag, 0.0235m, "低谷股息率低于门槛") && r.Eligible && r.CycleReview);
        Case("20 历史亏损", Reports(r => r with { BasicEps = -0.2m }, 2022), true,
            r => Rule(r, 15, Flag, null, "5 年内有亏损年度") && r.Eligible);
        Case("21 ROE 封顶", Reports(r => r with { DeductedRoePercent = 32m }), true, r => Equal(r.Discount, 0.7024m));
        Case("22 ROE 折价", Reports(r => r with { DeductedRoePercent = 20m }), true, r => Equal(r.Discount, 0.5898m));
        Determinism();
        Portfolios();
        Boundaries();
    }

    private static void Determinism()
    {
        var first = Sample with { Events = [.. Sample.Events, new(new(2026, 7, 1), 0.6m, 0.1m)] };
        var other = Stock(2);
        var input = Input(first, other) with { CurrentHoldings = [Code(1), Code(2)] };
        var reversed = input with
        {
            Securities = input.Securities.Reverse().Select(s => s with
            {
                Bars = s.Bars.Reverse().ToArray(), Events = s.Events.Reverse().ToArray(),
                Reports = s.Reports.Reverse().ToArray()
            }).ToArray(), CurrentHoldings = [Code(2), Code(1)]
        };
        var snapshot = JsonSerializer.SerializeToUtf8Bytes(reversed);
        var a = ValueDividendScreen.Run(input);
        var b = ValueDividendScreen.Run(reversed);
        Check(a.InputSha256 == Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input))) &&
            a.InputSha256 == b.InputSha256 && JsonSerializer.SerializeToUtf8Bytes(a).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(b)) &&
            snapshot.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(reversed)), "23 规范化摘要与结果逐字节一致，输入未修改");
    }
}
