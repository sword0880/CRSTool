namespace CRS.Application;

/// <summary>核验富途自动投影提供的年度范围、交易金额与逐账户逐币种余额。</summary>
internal static class FutuAnnualEvidence
{
    internal static bool HasAnnualScope(ImportData data, int year)
    {
        if (data.Broker != "FUTU" || !TaxImportProvenance.UsesFutuAutomaticProjection(data.ImportProvenance)) return false;
        var begin = new DateOnly(year, 1, 1);
        var end = new DateOnly(year, 12, 31);
        var activity = data.Sources.Where(s => s.Purpose == "AnnualActivity" && s.Start == begin && s.End == end)
            .Select(s => s.Account).ToHashSet(StringComparer.Ordinal);
        var income = data.AnnualIncome.Where(i => i.Year == year).Select(i => i.Account);
        return activity.Count > 0 && activity.SetEquals(income);
    }

    internal static bool HasReconciliationEvidence(ImportData data, DateOnly begin, DateOnly end, string[] accounts,
        List<Match> matches, List<CashReconciliation> cashChecks, List<Issue> issues)
    {
        // 旧规范化快照继续使用其冻结的核对规则。
        if (!TaxImportProvenance.UsesFutuAutomaticProjection(data.ImportProvenance)) return false;

        var reports = data.Sources.Where(s => s.Purpose == "AnnualActivity" && s.Start <= begin && s.End >= end).ToArray();
        if (reports.Length == 0) return false;
        var trades = data.Trades.Where(t => t.Time.Year == end.Year).ToArray();
        var checkIds = data.TradeAmountChecks.Where(c => c.Status == "一致" && c.ReportedGross.HasValue && c.ReportedNet.HasValue)
            .Select(c => (c.Account, c.TradeId)).ToHashSet();
        var matchedQuantities = matches.ToLookup(m => (m.Key, m.SellId));
        var balances = cashChecks.Where(c => c.Start <= begin && c.End >= end).ToLookup(c => (c.Account, c.Currency));
        var expectedCash = ExpectedCurrencies(data, trades, begin, end);
        foreach (var pair in expectedCash.Where(pair => !balances.Contains(pair)))
            issues.Add(new("FUTU_CASH_EVIDENCE", "缺少该币种的券商期初或期末现金余额。", pair.Account, Currency: pair.Currency));
        var accountsWithBalances = balances.Select(group => group.Key.Account).ToHashSet();
        foreach (var account in accounts.Where(a => !accountsWithBalances.Contains(a) && !expectedCash.Any(p => p.Account == a)))
            issues.Add(new("FUTU_CASH_EVIDENCE", "缺少该账户的券商资金总览余额。", account));

        return accounts.All(a => reports.Any(s => s.Account == a && s.HasTrades && s.HasCash && s.HasPositions) &&
                accountsWithBalances.Contains(a)) &&
            expectedCash.All(balances.Contains) &&
            cashChecks.All(c => c.Starting.HasValue && c.ReportedEnding.HasValue) &&
            trades.All(t => checkIds.Contains((t.Key.Account, t.Id)) &&
                (t.Side != "SELL" || matchedQuantities[(t.Key, t.Id)].Sum(m => m.Quantity) == t.Quantity)) &&
            !issues.Any(BlocksReconciliation);
    }

    // 按原顺序合并所有可能产生余额的来源，保持缺失提示的顺序。
    private static (string Account, string Currency)[] ExpectedCurrencies(
        ImportData data, Trade[] trades, DateOnly begin, DateOnly end) =>
        trades.Select(t => (t.Key.Account, t.Key.Currency))
            .Concat(data.Cash.Where(c => c.Date.Year == end.Year).Select(c => (c.Account, c.Currency)))
            .Concat(data.Positions.Where(p => p.Date == end).Select(p => (p.Key.Account, p.Key.Currency)))
            .Concat(data.BeginningPositions.Where(p => p.Date == begin || p.Date == begin.AddDays(-1)).Select(p => (p.Key.Account, p.Key.Currency)))
            .Concat(data.AnnualIncome.Where(i => i.Year == end.Year).Select(i => (i.Account, i.Currency)))
            .Distinct().ToArray();

    private static bool BlocksReconciliation(Issue issue) =>
        issue.AffectsCost || issue.Code is "UNSUPPORTED_ASSET" or "UNSUPPORTED_POSITION" or "POSITION_PERIOD" or
            "FUND_POSITION_EVIDENCE" or "MISSING_ACCOUNT_INCOME" or "INCOME_ACCOUNT_UNCONFIRMED" or
            "INCOMPLETE_PERIOD" or "OPENING_UNCONFIRMED";
}
