using static CRS.Plugins.EquityResearch.Core.RuleOutcome;

namespace CRS.Plugins.EquityResearch.Core;

internal sealed class SecurityRules
{
    private readonly ScreeningParameters p;
    private readonly SecurityInput stock;
    private readonly DateOnly asOf;
    private readonly HashSet<DateOnly> days;
    private readonly int year;
    private readonly int fiscal;
    private readonly decimal? close;
    private readonly CashEvent[] events;
    private bool Financial => stock.Security.IsFinancial;

    internal SecurityRules(ScreeningInput input, SecurityInput security, HashSet<DateOnly> recentDays)
    {
        stock = security;
        p = input.Parameters;
        asOf = input.AsOf;
        year = asOf.Year - 1;
        fiscal = asOf.Month >= 5 ? year : year - 1;
        days = recentDays;
        close = stock.Bars.FirstOrDefault(b => b.Date == asOf)?.Close;
        events = stock.Events.Where(e => e.ExDate <= asOf).OrderBy(e => e.ExDate)
            .ThenBy(e => e.DividendPerShare).ThenBy(e => e.BonusPerShare).ToArray();
    }

    internal bool PassesPrefilter() =>
        Listed().Outcome == Pass && Risk().Outcome == Pass && Turnover().Outcome == Pass &&
        Pe().Outcome == Pass && Pb().Outcome is Pass or NotApplicable &&
        Yield().Outcome == Pass && Continuity().Outcome == Pass;

    internal SecurityResult Evaluate()
    {
        var yield = Yield();
        var payout = Payout();
        var trough = TroughYield(payout.Value);
        var latest = Report(fiscal);
        RuleResult[] rules =
        [
            Listed(), Risk(), MarketCap(), Turnover(), Pe(), Pb(), yield, Continuity(), Roe(), CashCoverage(),
            new("R11", NotApplicable, latest?.Cash - latest?.TotalDebt, null), Receivables(),
            new("R13", NotApplicable, null, null), payout, trough
        ];
        var eligible = rules.Take(14).All(r => r.Outcome is Pass or NotApplicable);
        return new(stock.Security.Code, rules, eligible, Discount(), yield.Value, null, trough.Outcome == Flag);
    }

    private AnnualReport? Report(int n) => stock.Reports.FirstOrDefault(r => r.FiscalYear == n);

    private decimal? Shares(int n)
    {
        if (Report(n) is not { ParentNetProfit: { } profit, BasicEps: { } eps } || Math.Abs(eps) < 0.1m)
            return null;
        var shares = profit / eps;
        return shares > 0m ? shares : null;
    }

    // 同日现金按送转前的股数派发，因而要计入同一天的送转。
    private decimal Adjustment(DateOnly date)
    {
        var factor = 1m;
        foreach (var e in events)
            if (e.ExDate >= date) factor *= 1m + e.BonusPerShare;
        return factor;
    }

    private decimal? AdjustedEps(int n) => Report(n)?.BasicEps / Adjustment(new(n, 12, 31));
    private decimal AdjustedCash(CashEvent e) => e.DividendPerShare / Adjustment(e.ExDate);

    private RuleResult Listed() => stock.Security.ListDate switch
    {
        null => new("R1", Missing, null, "上市日期为空"),
        { } d when d.AddYears(3) > asOf => new("R1", Fail, null, "上市未满 3 年"),
        _ => new("R1", Pass, null, null)
    };

    private RuleResult Risk()
    {
        var name = stock.Security.Name;
        return name.StartsWith("ST", StringComparison.Ordinal) || name.StartsWith("*ST", StringComparison.Ordinal) ||
            name.StartsWith("S*ST", StringComparison.Ordinal) || name.StartsWith("SST", StringComparison.Ordinal) ||
            name.Contains('退') ? new("R2", Fail, null, "名称含风险警示标记") : new("R2", Pass, null, null);
    }

    private RuleResult MarketCap()
    {
        if (close is null) return new("R3", Missing, null, "筛选日无收盘价");
        if (Shares(fiscal) is not { } shares) return new("R3", Missing, null, "股本无法估算");
        var cap = shares * close.Value;
        return cap < p.MinMarketCap ? new("R3", Fail, cap, "市值低于门槛") : new("R3", Pass, cap, null);
    }

    private RuleResult Turnover()
    {
        if (days.Count < 20) return new("R4", Missing, null, "交易日历不足");
        var mean = stock.Bars.Where(b => days.Contains(b.Date)).Sum(b => b.Turnover) / 20m;
        return mean < p.MinTurnover ? new("R4", Fail, mean, "成交额低于门槛") : new("R4", Pass, mean, null);
    }

    private RuleResult Pe() => stock.Valuation.PeTtm switch
    {
        null => new("R5", Missing, null, "PE 为空"),
        { } pe when pe <= 0m => new("R5", Fail, pe, "亏损"),
        { } pe when pe > p.MaxPe => new("R5", Fail, pe, "PE 高于上限"),
        var pe => new("R5", Pass, pe, null)
    };

    private RuleResult Pb()
    {
        var pb = stock.Valuation.PbMrq;
        if (Financial) return new("R6", NotApplicable, pb, null);
        if (pb is null) return new("R6", Missing, null, "PB 为空");
        if (pb <= 0m) return new("R6", Fail, pb, "净资产为负");
        return pb > p.MaxPb ? new("R6", Fail, pb, "PB 高于上限") : new("R6", Pass, pb, null);
    }

    private RuleResult Yield()
    {
        if (close is null) return new("R7", Missing, null, "筛选日无收盘价");
        var start = asOf.AddYears(-1);
        var cash = events.Where(e => e.ExDate > start).Sum(AdjustedCash);
        if (cash == 0m) return new("R7", Fail, 0m, "近 12 个月无现金分红");
        var value = cash / close.Value;
        return value < p.MinYield ? new("R7", Fail, value, "股息率低于门槛") : new("R7", Pass, value, null);
    }

    private RuleResult Continuity()
    {
        for (int y = year - 2; y <= year; y++)
            if (!events.Any(e => e.ExDate.Year == y && e.DividendPerShare > 0m))
                return new("R8", Fail, null, FormattableString.Invariant($"{y} 年无现金分红"));
        return new("R8", Pass, null, null);
    }

    private RuleResult Roe() => Report(fiscal)?.DeductedRoePercent switch
    {
        null => new("R9", Missing, null, "扣非 ROE 为空"),
        { } roe when roe <= 0m => new("R9", Fail, roe, "扣非 ROE 不为正"),
        var roe => new("R9", Pass, roe, null)
    };

    private RuleResult CashCoverage()
    {
        if (Financial) return new("R10", NotApplicable, null, null);
        decimal free = 0m, dividends = 0m;
        for (int n = year - 3; n < year; n++)
        {
            if (Report(n) is not { OperatingCashFlow: { } flow, CapitalExpenditure: { } capex } ||
                Shares(n) is not { } shares)
                return new("R10", Missing, null, "现金流或股本缺失");
            free += flow - capex;
            dividends += events.Where(e => e.ExDate.Year == n + 1).Sum(e => e.DividendPerShare) * shares;
        }
        var value = free - dividends;
        return value < 0m ? new("R10", Fail, value, "自由现金流不足以覆盖分红") : new("R10", Pass, value, null);
    }

    private RuleResult Receivables()
    {
        if (Financial) return new("R12", NotApplicable, null, null);
        if (Report(fiscal) is not { AccountsReceivable: { } ar, OperatingIncome: { } income } ||
            Report(fiscal - 1) is not { AccountsReceivable: { } oldAr, OperatingIncome: { } oldIncome } ||
            oldAr <= 0m || oldIncome <= 0m)
            return new("R12", Missing, null, "应收或营收缺失");
        var gap = (ar / oldAr - 1m) - (income / oldIncome - 1m);
        return gap > p.MaxReceivableGap ? new("R12", Fail, gap, "应收增速明显快于营收") : new("R12", Pass, gap, null);
    }

    private RuleResult Payout()
    {
        var eps = 0m;
        for (int n = year - 3; n < year; n++)
        {
            if (AdjustedEps(n) is not { } value) return new("R14", Missing, null, "每股收益缺失");
            eps += value;
        }
        if (eps <= 0m) return new("R14", Fail, null, "利润合计不为正");
        var payout = events.Where(e => e.ExDate.Year >= year - 2 && e.ExDate.Year <= year).Sum(AdjustedCash) / eps;
        return payout < (Financial ? p.MinPayoutFinancial : p.MinPayout)
            ? new("R14", Fail, payout, "派息率低于门槛") : new("R14", Pass, payout, null);
    }

    private RuleResult TroughYield(decimal? payout)
    {
        if (close is null) return new("R15", Missing, null, "筛选日无收盘价");
        if (payout is null) return new("R15", Missing, null, "每股收益缺失");
        var minimum = decimal.MaxValue;
        for (int n = fiscal - 4; n <= fiscal; n++)
        {
            if (AdjustedEps(n) is not { } eps) return new("R15", Missing, null, "每股收益缺失");
            minimum = Math.Min(minimum, eps);
        }
        if (minimum <= 0m) return new("R15", Flag, null, "5 年内有亏损年度");
        var value = minimum * Math.Min(payout.Value, 1m) / close.Value;
        return value < p.TroughYieldFlag ? new("R15", Flag, value, "低谷股息率低于门槛") : new("R15", Pass, value, null);
    }

    private decimal? Discount()
    {
        if (stock.Valuation.PbMrq is not { } pb || pb <= 0m) return null;
        var sum = 0m;
        for (int n = fiscal - 4; n <= fiscal; n++)
        {
            if (Report(n)?.DeductedRoePercent is not { } roe) return null;
            sum += roe;
        }
        var r = Math.Min(sum / 5m / 100m, p.RoeCap);
        if (r <= 0m) return null;
        static decimal Fifth(decimal v) => v * v * v * v * v;
        var reference = (Fifth(1m + r) - 1m) / (Fifth(1.1m) - 1m);
        return 1m - pb / reference;
    }
}
