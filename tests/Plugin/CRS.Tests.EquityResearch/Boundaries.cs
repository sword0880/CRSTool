using CRS.Plugins.EquityResearch.Core;
using static CRS.Plugins.EquityResearch.Core.RuleOutcome;

internal static partial class Program
{
    private static void Boundaries()
    {
        var exact = Sample with
        {
            Security = Sample.Security with { ListDate = AsOf.AddYears(-3) },
            Valuation = new(15m, 1.5m),
            Bars = Sample.Bars.Select(b => b with { Turnover = 30_000_000m }).ToArray(),
            Reports = Reports(r => r with { ParentNetProfit = 5e8m, AccountsReceivable = 1.25e9m }, 2026).Reports
        };
        Case("上市年限、市值、流动性、估值、应收差恰好达标", exact, true, r =>
            r.Eligible && Rule(r, 3, Pass, 5e9m) && Rule(r, 12, Pass, 0.20m));
        Case("低谷股息率等于复核线不标记", Reports(r => r with { BasicEps = 0.5m }, 2022), true,
            r => Rule(r, 15, Pass, 0.03m) && !r.CycleReview);
        Case("EPS 绝对值正好 0.1 仍可估算股本", Reports(r => r with { BasicEps = 0.1m }, 2026), true,
            r => Rule(r, 3, Pass, 1e11m));
        Case("同一报表年度缺失依次记录各项原因", Sample with { Reports = Sample.Reports.Where(r => r.FiscalYear != 2025).ToArray() },
            true, r => Rule(r, 10, Missing, null, "现金流或股本缺失") && Rule(r, 12, Missing, null, "应收或营收缺失") &&
                Rule(r, 14, Missing, null, "每股收益缺失") && Rule(r, 15, Missing, null, "每股收益缺失"));
        Case("同日送转计入换算，窗口左开右闭", Sample with
        {
            Events = [Sample.Events[0], Sample.Events[1], new(AsOf.AddYears(-1), 2m, 0m),
                new(AsOf, 0.6m, 0m), new(AsOf, 0m, 0.5m), new(AsOf.AddDays(1), 1m, 1m)]
        }, true, r => Rule(r, 7, Pass, 0.04m));
        Case("股息为零与未取得价格分列", Cash(0m), false, r => Rule(r, 7, Fail, 0m, "近 12 个月无现金分红"));
        Case("历史 EPS 缺失只影响低谷复核", Reports(r => r with { BasicEps = null }, 2022), true,
            r => r.Eligible && r.Rank == 1 && !r.CycleReview && Rule(r, 15, Missing, null, "每股收益缺失"));
        Case("历史 ROE 缺失仍可通过但不排名", Reports(r => r with { DeductedRoePercent = null }, 2022), true,
            r => r is { Eligible: true, Rank: null, Discount: null });
        Case("派息率超过 100% 时仅 R15 封顶", Bank(Cash(1.2m)), true,
            r => Rule(r, 14, Pass, 1.2m) && Rule(r, 15, Pass, 0.1m));
        Case("利润合计非正", Reports(r => r with { BasicEps = -2m }, 2023), true,
            r => Rule(r, 14, Fail, null, "利润合计不为正") && Rule(r, 15, Missing, null, "每股收益缺失"));
        Case("上年应收为零", Reports(r => r with { AccountsReceivable = 0m }, 2025), true,
            r => Rule(r, 12, Missing, null, "应收或营收缺失"));
        Case("历史股本不可估算", Reports(r => r with { BasicEps = 0.05m }, 2025), true,
            r => Rule(r, 10, Missing, null, "现金流或股本缺失"));
        Case("净现金缺项不当作零", Reports(r => r with { TotalDebt = null }, 2026), true,
            r => Rule(r, 11, NotApplicable, null) && r.Eligible);

        static SecurityResult At(DateOnly date)
        {
            var s = Reports(r => r with { DeductedRoePercent = 12m }, 2025);
            return ValueDividendScreen.Run(Input(s) with { AsOf = date }).Securities.Single();
        }
        Check(Rule(At(new(2027, 4, 30)), 9, Pass, 12m) && Rule(At(new(2027, 5, 1)), 9, Pass, 15m), "5 月 1 日切换年报");
        var shortCalendar = Input(Sample) with { TradingDays = [.. Days.TakeLast(19), AsOf.AddDays(1)] };
        Check(Rule(ValueDividendScreen.Run(shortCalendar).Securities.Single(), 4, Missing, null, "交易日历不足") &&
            ValueDividendScreen.Prefilter(shortCalendar).Count == 0, "未来交易日不能补足日历");
        var sorted = Input(Stock(3), Stock(2) with { Events = Cash(0.7m).Events }, Stock(1));
        Check(ValueDividendScreen.Run(sorted).Securities.Select(s => s.Rank).SequenceEqual([2, 1, 3]) &&
            ValueDividendScreen.Prefilter(sorted).SequenceEqual(Codes(3)), "同折价按股息率、代码排序，预筛按代码输出");
        var financial = Bank(Sample with { Valuation = new(8m, null) });
        var holding = ValueDividendScreen.Run(Input(financial, Stock(2)) with
        {
            Parameters = new(MinPortfolioSize: 1), CurrentHoldings = Codes(1)
        });
        Check(holding.Changes[0] == new PortfolioChange(Code(1), "Remove", "无法排名") &&
            holding.Portfolio.SequenceEqual([Code(2)]), "金融股 PB 缺失不排名");
    }
}
