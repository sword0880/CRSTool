namespace CRS.Application;

/// <summary>保留逐账户原币事实，年度汇总可用同一组输入重新计算税额。</summary>
internal static class AnnualTaxCalculation
{
    internal static (TaxSummary Summary, TaxCalculationInputs Inputs) Calculate(
        ImportData data, int year, IReadOnlyList<Match> matches, List<Issue> issues, Func<int, string, decimal> rate)
    {
        var income = ReadIncome(data, year);
        var payments = WithholdingReview.FromCash(data.Cash, year);
        var withholding = WithholdingReview.ReviewAndTotal(payments, issues);
        // 零收入不要求配置汇率。原币税款仍独立参与复核和折算。
        var taxable = income.Where(row => row.Dividend != 0 || row.Interest != 0).ToList();
        var summary = TaxEngine.Calculate(taxable, matches, withholding, year, rate);
        var inputs = new TaxCalculationInputs(1, TaxEngine.PolicyVersion, taxable, payments, data.Broker);
        return (summary, inputs);
    }

    private static List<Income> ReadIncome(ImportData data, int year)
    {
        if (data.Broker == "FUTU")
            return data.AnnualIncome.Where(row => row.Year == year)
                .Select(row => new Income(row.Account, row.Year, row.Currency, row.Dividend, row.Interest))
                .ToList();

        return data.Cash.Where(row => row.Date.Year == year)
            .GroupBy(row => (row.Account, row.Currency))
            .Select(group => new Income(group.Key.Account, year, group.Key.Currency,
                group.Where(row => row.Type == "Dividends").Sum(row => row.Amount),
                group.Where(row => row.Type is "Broker Interest Received" or "Bond Interest Received")
                    .Sum(row => row.Amount)))
            .ToList();
    }
}
