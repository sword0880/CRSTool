using CRS.Plugins.EquityResearch.Core;

internal static partial class Program
{
    private static string Code(int n) => FormattableString.Invariant($"{600000 + n}.SH");
    private static string[] Codes(int count) => Enumerable.Range(1, count).Select(Code).ToArray();
    private static SecurityInput Stock(int n, decimal pb = 1m, string? industry = null) => Sample with
    {
        Security = Sample.Security with { Code = Code(n), Industry = industry ?? Code(n) },
        Valuation = Sample.Valuation with { PbMrq = pb }
    };
    private static SecurityInput[] Stocks(int count, Func<int, SecurityInput>? make = null) =>
        Enumerable.Range(1, count).Select(make ?? (n => Stock(n))).ToArray();

    private static void Portfolios()
    {
        var p1 = ValueDividendScreen.Run(Input(Stocks(18)) with { CurrentHoldings = [Code(2), Code(1)] });
        Check(!p1.PortfolioBuilt && p1.Changes.Count == 0 && p1.Portfolio.SequenceEqual(Codes(2)), "P1 不足最低数量保留旧组合");

        var concentrated = ValueDividendScreen.Run(Input(Stocks(35, n => Stock(n, 1m, "A"))));
        Check(!concentrated.PortfolioBuilt && concentrated.Portfolio.Count == 0 && concentrated.Changes.Count == 0,
            "行业封顶后不足最低数量，不建组合");

        static string Group(int n) => ((char)('A' + (n - 1) / 5)).ToString();
        var p2 = ValueDividendScreen.Run(Input(Stocks(40, n => Stock(n, 1m, Group(n))).Reverse().ToArray()));
        Check(p2.PortfolioBuilt && p2.Portfolio.SequenceEqual(Codes(30)) &&
            p2.Changes.SequenceEqual(Codes(30).Select(c => new PortfolioChange(c, "Add", "补入"))), "P2 按名次补满 30 只");

        var p3 = ValueDividendScreen.Run(Input(Stocks(40, n => n <= 10
            ? Stock(n, 0.88m, "A") : Stock(n, 1m, Group(n - 5)))));
        Check(p3.PortfolioBuilt && p3.Portfolio.SequenceEqual(Codes(6).Concat(Codes(34).Skip(10))), "P3 单行业最多 6 只");

        static ScreeningResult Swap(decimal pb) => ValueDividendScreen.Run(Input(Stocks(31,
            n => Stock(n, n == 31 ? pb : 1.15m, Group(n)))) with { CurrentHoldings = Codes(30).Reverse().ToArray() });
        var keep = Codes(30).Select(c => new PortfolioChange(c, "Keep", "")).ToArray();
        var p4 = Swap(0.88m);
        Check(p4.Portfolio.SequenceEqual(Codes(29).Prepend(Code(31))) &&
            p4.Changes.Take(30).SequenceEqual(keep) && p4.Changes.Count == 32 &&
            p4.Changes[30].Action == "Add" && p4.Changes[30].Reason.StartsWith($"替换 {Code(30)}，折价 ") &&
            p4.Changes[31].Action == "Replace" && p4.Changes[31].Reason.StartsWith($"被 {Code(31)} 替换，折价 ") &&
            p4.Changes[31].Reason.Contains("% → ") && p4.Changes[31].Reason.Contains("门槛 15 个百分点"),
            "P4 跨过换股缓冲，折价相同时替换名次靠后者");
        var p5 = Swap(0.92m);
        Check(p5.Portfolio.SequenceEqual(Codes(30)) && p5.Changes.SequenceEqual(keep), "P5 未跨过换股缓冲");

        var p6 = ValueDividendScreen.Run(Input(Stocks(31)) with { CurrentHoldings = [.. Codes(29), Code(99)] });
        Check(p6.Portfolio.SequenceEqual(Codes(30)) && p6.Changes[^2] == new PortfolioChange(Code(99), "Remove", "不在本次证券范围") &&
            p6.Changes[^1] == new PortfolioChange(Code(30), "Add", "补入"), "P6 证券范围变动");
        var p7 = ValueDividendScreen.Run(Input(Stocks(31, n => n == 30
            ? Stock(n) with { Valuation = new(16m, 1m) } : Stock(n))) with { CurrentHoldings = Codes(30) });
        Check(p7.Portfolio.SequenceEqual(Codes(29).Append(Code(31))) &&
            p7.Changes[^2] == new PortfolioChange(Code(30), "Remove", "不再满足规则：R5") &&
            p7.Changes[^1] == new PortfolioChange(Code(31), "Add", "补入"), "P7 规则淘汰与补位");
        var p8 = ValueDividendScreen.Run(Input(Stocks(60)) with { CurrentHoldings = [.. Codes(29), Code(50)] });
        Check(p8.Portfolio.SequenceEqual(Codes(30)) && p8.Changes[^2] == new PortfolioChange(Code(50), "Remove", "排名低于 45") &&
            p8.Changes[^1] == new PortfolioChange(Code(30), "Add", "补入"), "P8 排名越过保留线");

        var settings = new ScreeningParameters(PortfolioSize: 2, MinPortfolioSize: 2, MaxPerIndustry: 1);
        var pair = Input(Stock(1, 1.2m, "A"), Stock(2, 1.4m, "B"), Stock(3, 0.7m, "A"), Stock(4, 0.8m, "B"))
            with { CurrentHoldings = Codes(2), Parameters = settings };
        var blocked = ValueDividendScreen.Run(pair);
        Check(blocked.Portfolio.SequenceEqual([Code(4), Code(1)]) && blocked.Changes.Count == 4,
            "换出后核对行业上限，跳过的候选不重复参选");
        var repeated = ValueDividendScreen.Run(pair with { Securities = Stocks(4, n => Stock(n, n <= 2 ? 1.4m : 0.8m)) });
        Check(repeated.Portfolio.SequenceEqual([Code(3), Code(4)]) && repeated.Changes.Count == 6 &&
            repeated.Changes[3].Code == Code(2) && repeated.Changes[5].Code == Code(1), "连续替换重算最低折价");
        var groups = ValueDividendScreen.Run(Input(Stocks(4, n => n <= 2
            ? Bank(Stock(n, 1m, "")) : Stock(n, 1m, ""))) with { Parameters = settings with { PortfolioSize = 4 } });
        Check(groups.Portfolio.SequenceEqual([Code(1), Code(3), Code(4)]), "未知行业仅金融股合并限额");
    }
}
