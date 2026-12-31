namespace CRS.Domain;

public static class TaxEngine
{
    // 逐账户核对现金覆盖期间，旧年度事实不可与当前口径混合汇总。
    public const string PolicyVersion = "V4-2026-12";
    // 此处迁移既有测算口径；规则是否适用于实际申报仍由独立复核确认。
    /// <summary>迁移年度收入、资本收益与净预扣税的现有测算规则；亏损不产生资本收益税。</summary>
    public static TaxSummary Calculate(IEnumerable<Income> income, IEnumerable<Match> matches,
        IReadOnlyDictionary<string, decimal> withholding, int year, Func<int, string, decimal> rate)
    {
        decimal dividend = 0, interest = 0, paid = 0;
        foreach (var i in income.Where(i => i.Year == year))
        {
            dividend += AmountPrecision.Round(i.Dividend * rate(year, i.Currency));
            interest += AmountPrecision.Round(i.Interest * rate(year, i.Currency));
        }
        foreach (var (currency, value) in withholding) paid += AmountPrecision.Round(value * rate(year, currency));
        var incomeTax = AmountPrecision.Round((dividend + interest) * .20m);
        var credit = Math.Max(Math.Min(paid, incomeTax), 0);
        var gain = matches.Where(m => m.SellDate.Year == year).Sum(m => m.GainCny);
        var gainTax = AmountPrecision.Round(Math.Max(gain, 0) * .20m);
        return new(dividend, interest, gain, incomeTax, gainTax, credit, Math.Max(incomeTax - credit, 0) + gainTax);
    }
}
