namespace CRS.Plugins.EquityResearch.Jobs.Sync;

/// <summary>单只港股的财报与分红原始投影，随批次冻结，便于复现。</summary>
internal sealed record HongKongFacts(HongKongYear[] Years, FutuDividend[] Dividends, DateTimeOffset Retrieved);

/// <summary>
/// 港股财报规则 H8–H15，对应 A 股 R8–R15 的思路，按富途年报和已实施分红计算。
/// 比较只在同一报告币种内进行；股息与 EPS 币种不同（如人民币报表、港币派息）时派息率记为缺失，不做汇率换算。
/// </summary>
internal static class HongKongRules
{
    internal const decimal MinPayout = 0.50m, MinPayoutFinancial = 0.30m, MaxReceivableGap = 0.20m,
        TroughYieldFlag = 0.03m, MaxGoodwill = 0.30m, MaxInventoryGap = 0.20m;
    internal static readonly string[] Ids = ["H8", "H9", "H10", "H11", "H12", "H13", "H14", "H15"];

    internal sealed record Result(RuleFact[] Rules, bool Collected, bool Financial, bool Cycle,
        decimal? Payout, decimal? Trough, CheckItem[] Automated);

    public static Result NotCollected(string reason) =>
        new(Ids.Select(id => new RuleFact(id, Outcome.NotCollected, null, reason)).ToArray(), false, false, false, null, null, []);

    public static Result Evaluate(HongKongFacts facts, DateOnly asOf, decimal? quoteYield)
    {
        // 最近完整财年：截止日已披露的最新年报。富途年报期 date_time 为报告期末。
        var years = facts.Years.Where(y => y.Year <= asOf.Year - 1).OrderByDescending(y => y.Year).ToArray();
        var last = years.FirstOrDefault();
        var financial = years.Any(y => y.Financial);
        var paid = HongKongFundamentals.Paid(facts.Dividends, asOf);
        var Y = asOf.Year - 1;
        HongKongYear? Of(int year) => years.FirstOrDefault(y => y.Year == year);
        static Outcome Test(bool? ok) => ok switch { null => Outcome.Missing, true => Outcome.Pass, false => Outcome.Fail };
        var rules = new List<RuleFact>();
        var automated = new List<CheckItem>();

        // H8 连续分红：近 3 个完整自然年每年至少一次已实施现金除息。
        var exYears = paid.Select(p => p.Ex.Year).ToHashSet();
        var incomplete = facts.Dividends.Length == 0 || facts.Dividends.Any(d =>
        {
            if (d.Process == "Plan" || d.PerShare == 0) return false;
            if (HongKongFundamentals.Date(d.ExDate) is not { } date) return true;
            return date.Year >= Y - 2 && date.Year <= Y &&
                (d.Process != "Implementation" || d.PerShare is null or < 0 || string.IsNullOrWhiteSpace(d.Currency));
        });
        var count = exYears.Count(y => y >= Y - 2 && y <= Y);
        bool? h8 = count == 3 ? true : incomplete ? null : false;
        rules.Add(new("H8", Test(h8), h8 is null ? null : count, h8 switch
        {
            true => "近 3 个完整自然年每年均有现金除息",
            false => $"{Y - 2}–{Y} 年存在无现金除息的年份",
            null => "缺少完整的已实施现金除息记录，待核对"
        }));

        // H9 盈利：最近年报 ROE > 0，缺 ROE 时用归母利润 > 0。
        var roe = last?.Roe;
        var h9 = roe is not null ? roe > 0 : last?.ParentProfit is { } p0 ? p0 > 0 : (bool?)null;
        rules.Add(new("H9", Test(h9), roe,
            last is null ? "无截止日前年报" : roe is not null ? $"{last.Year} 年 ROE {(roe > 0 ? "为正" : "不为正")}" :
            h9 is null ? $"{last.Year} 年缺 ROE 和归母利润" : $"{last.Year} 年缺 ROE，按归母利润{(h9 == true ? "为正" : "不为正")}判断"));
        if (h9 is not null) automated.Add(CheckItem.Profitability);

        // H10 现金流覆盖：近 3 年（经营现金流 − 资本开支）合计 ≥ 已付股息合计，同一币种。金融股不适用。
        var three = Enumerable.Range(Y - 2, 3).Select(Of).ToArray();
        if (financial) rules.Add(new("H10", Outcome.NotApplicable, null, "金融股不适用"));
        else
        {
            var ok = three.All(y => y is { OperatingCashFlow: not null, Capex: not null, DividendsPaid: not null }) &&
                !string.IsNullOrWhiteSpace(three[0]!.Currency) && three.Select(y => y!.Currency).Distinct().Count() == 1;
            decimal? free = ok ? three.Sum(y => y!.OperatingCashFlow!.Value - y.Capex!.Value) : null;
            decimal? cash = ok ? three.Sum(y => y!.DividendsPaid!.Value) : null;
            rules.Add(new("H10", Test(free is null ? null : free >= cash), free is null ? null : free - cash,
                free is null ? "三年经营现金流、资本开支或已付股息缺失，或币种不一" : $"三年自由现金流减已付股息（{three[0]!.Currency}）"));
            if (free is not null) automated.Add(CheckItem.CashFlow);
        }

        // H11 净现金（现金 − 有息借款），只展示。富途有借款合计时才计算，不能用负债合计替代。
        decimal? net = last is { Cash: { } c, Borrowings: { } b } ? c - b : null;
        rules.Add(new("H11", Outcome.NotApplicable, net, financial ? "金融股不适用" :
            net is null ? "缺少现金或有息借款，人工核对" : $"{last!.Year} 年现金减有息借款（{last.Currency}），仅展示"));

        // H12 应收增速 − 营收增速 ≤ 20 个百分点，非金融。
        var prev = last is null ? null : Of(last.Year - 1);
        var comparable = !string.IsNullOrWhiteSpace(last?.Currency) && last.Currency == prev?.Currency;
        decimal? gap = !financial && comparable && last is { Receivables: { } r1, Revenue: { } v1 } && prev is { Receivables: > 0, Revenue: > 0 }
            ? (r1 / prev.Receivables!.Value - 1) - (v1 / prev.Revenue!.Value - 1) : null;
        rules.Add(financial ? new("H12", Outcome.NotApplicable, null, "金融股不适用")
            : new("H12", Test(gap is null ? null : gap <= MaxReceivableGap), gap,
                gap is null ? "缺少连续两年应收或营收" : "应收增速减营收增速 ≤ 20 个百分点"));
        if (gap is not null) automated.Add(CheckItem.Receivables);

        // H13 商誉与存货：商誉 ≤ 归母权益 30%；存货增速 − 营收增速 ≤ 20 个百分点。均通过才算通过，非金融。
        if (financial) rules.Add(new("H13", Outcome.NotApplicable, null, "金融股不适用"));
        else
        {
            decimal? goodwill = last is { Equity: > 0 } ? last.Goodwill / last.Equity : null;
            decimal? stock = comparable && last is { Inventory: { } i1, Revenue: { } v2 } && prev is { Inventory: > 0, Revenue: > 0 }
                ? (i1 / prev.Inventory!.Value - 1) - (v2 / prev.Revenue!.Value - 1) : null;
            // 任一已有证据超限即可判失败。两项都有证据才允许通过，缺失项单独留给人工。
            bool? ok = goodwill > MaxGoodwill || stock > MaxInventoryGap ? false :
                goodwill is not null && stock is not null ? true : null;
            var goodwillText = goodwill is null ? "商誉或归母权益待核" : $"商誉占归母权益 {goodwill:P1}";
            rules.Add(new("H13", Test(ok), goodwill, goodwillText +
                (stock is null ? "，存货增速差待核" : $"，存货增速差 {stock * 100:0.#} 个百分点")));
            if (goodwill is not null) automated.Add(CheckItem.Goodwill);
            if (stock is not null) automated.Add(CheckItem.Inventory);
        }

        // H14 利润派息率：Y−2…Y 除息的每股现金 ÷ 财年 Y−3…Y−1 的基本 EPS，同币种，金融 30%。
        var cashYears = paid.Where(p => p.Ex.Year >= Y - 2 && p.Ex.Year <= Y).ToArray();
        var epsYears = Enumerable.Range(Y - 3, 3).Select(Of).ToArray();
        var currency = epsYears.FirstOrDefault()?.Currency;
        decimal? payout = null;
        string reason;
        if (incomplete || cashYears.Length == 0 || epsYears.Any(y => y?.Eps is null)) reason = "缺少三年分红或对应 EPS";
        else if (cashYears.Any(p => p.Currency != currency) || epsYears.Any(y => y!.Currency != currency))
            reason = $"派息币种与报表币种（{currency}）不一致，未换算，人工核对";
        else
        {
            var eps = epsYears.Sum(y => y!.Eps!.Value);
            payout = eps > 0 ? cashYears.Sum(p => p.Cash) / eps : -1;
            reason = eps > 0 ? $"三年每股派息 ÷ 对应财年 EPS（{currency}）" : "对应财年 EPS 合计不为正";
        }
        var minimum = financial ? MinPayoutFinancial : MinPayout;
        rules.Add(new("H14", Test(payout is null ? null : payout >= minimum), payout is < 0 ? null : payout, reason));
        if (payout is not null) automated.Add(CheckItem.Payout);

        // H15 低谷股息率：假设股息随 EPS 同比例变化，用“当前股息率 × 五年最低 EPS ÷ 最近 EPS”估算。
        // 这样不需要把港币股价和人民币 EPS 换算到同一币种。仅标记周期复核，不淘汰。
        var five = years.Take(5).ToArray();
        decimal? trough = null;
        if (five.Length == 5 && five[0].Year - five[^1].Year == 4 && five.Select(y => y.Year).Distinct().Count() == 5 &&
            five.All(y => y.Eps is not null) && !string.IsNullOrWhiteSpace(last?.Currency) && five.All(y => y.Currency == last.Currency) &&
            last?.Eps is > 0 && quoteYield is > 0)
            trough = Math.Max(0, five.Min(y => y.Eps!.Value)) / last.Eps!.Value * quoteYield.Value;
        var cycle = trough is null ? false : trough < TroughYieldFlag || five.Min(y => y.Eps!.Value) <= 0;
        rules.Add(new("H15", trough is null ? Outcome.Missing : cycle ? Outcome.Flag : Outcome.Pass, trough,
            trough is null ? "缺少五年同币种 EPS 或当前股息率" : "五年最低 EPS ÷ 最近 EPS × 当前股息率，低于 3% 标记周期复核，不淘汰"));

        return new(rules.ToArray(), true, financial, cycle, payout is < 0 ? null : payout, trough, automated.ToArray());
    }
}
