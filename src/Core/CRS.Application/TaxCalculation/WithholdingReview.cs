namespace CRS.Application;

internal static class WithholdingReview
{
    // 每次导入属于一个券商。账户内年度净额既是复核依据，也是年度汇总的原币事实。
    public static List<ForeignTaxPayment> FromCash(IEnumerable<CashEvent> cash, int year) =>
        cash.Where(c => c.Date.Year == year && c.Type == "Withholding Tax")
            .GroupBy(c => (c.Account, c.Currency))
            .Select(g => new ForeignTaxPayment(g.Key.Account, year, g.Key.Currency, -g.Sum(c => c.Amount)))
            .ToList();

    public static Dictionary<string, decimal> ReviewAndTotal(
        IReadOnlyCollection<ForeignTaxPayment> payments, List<Issue> issues)
    {
        // 汇总时不同券商可能使用相同账户号。逐份检查，不能跨账户或跨券商抵消复核条件。
        foreach (var refund in payments.Where(p => p.Amount < 0))
            issues.Add(new("NET_TAX_REFUND", "账户存在年度净退税，需核对原扣税年度；抵免不会为负数。",
                refund.Account, Currency: refund.Currency));

        if (payments.Any(p => p.Amount != 0))
            issues.Add(new("TAX_CREDIT_UNVERIFIED",
                "境外预扣税需按全年账户范围核对国家／地区、所得项目和缴税凭证；请在历史任务导入抵免明细。"));

        // 只有辅助公式使用按币种汇总的净税款。
        return payments.GroupBy(p => p.Currency).ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
    }
}
