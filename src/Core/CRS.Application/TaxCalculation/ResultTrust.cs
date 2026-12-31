namespace CRS.Application;

/// <summary>只收紧冻结任务的使用资格，不能凭公式、人工备注或缺失字段恢复预计金额。</summary>
public readonly record struct ResultTrust(UsageLabel Usage, decimal? EstimatedTopUpCny, bool CanCarry,
    ReconciliationStatus Reconciliation)
{
    public bool Complete => EstimatedTopUpCny.HasValue;

    public static ResultTrust For(CalculationResult result)
    {
        var provisional = result.Provisional || result.UsageLabel == UsageLabel.Provisional ||
            result.Rates.Any(rate => rate.Provisional);
        var reconciliation = result.ReconciliationStatus;
        if (reconciliation == ReconciliationStatus.Matched)
        {
            if (result.CashChecks.Any(c => c.Status != "一致") || result.PnlChecks.Any(p => p.Status != "一致"))
                reconciliation = ReconciliationStatus.Differences;
            else if (!result.Reconciled || !HasAccountEvidence(result))
                reconciliation = ReconciliationStatus.NotVerifiable;
        }
        var confirmed = result.UsageLabel == UsageLabel.ReviewReady
            && result.Issues.Count == 0 && result.UnknownGainCount == 0
            && result.EstimatedTopUpCny is not null && result.ForeignCreditAssessment is null
            && result.Rates.All(rate => rate.Year == result.Year && ResultStatusPolicy.Confirmed(rate))
            && result.AccountCoverage?.Any(c => !c.PeriodComplete) != true
            && result.TaxInputs?.ForeignTax.Any(t => t.Amount != 0) != true;
        var usage = ResultStatusPolicy.Usage(result.CalculationStatus, result.DataCompleteness,
            reconciliation, provisional, confirmed);
        var canCarry = result.CarryEligible && !provisional && !result.IsAnnualAggregate && result.Broker != "MULTI"
            && result.CalculationStatus != CalculationStatus.Blocked && result.UnknownGainCount == 0
            && !result.Issues.Any(ResultStatusPolicy.BlocksCarry)
            && result.AccountPeriods?.Any(p => p.Closed is { } close && close.Year <= result.Year) != true;
        return new(usage, usage == UsageLabel.ReviewReady ? result.EstimatedTopUpCny : null, canCarry, reconciliation);
    }

    private static bool HasAccountEvidence(CalculationResult result)
    {
        // 汇总时保留各来源的资格，不能把不同券商同号账户的余额拼成一个完整年度。
        if (result.IsAnnualAggregate || result.Sources.Count == 0) return true;
        return result.CoveredAccounts.Count > 0 && result.CoveredAccounts.All(account =>
        {
            var period = result.AccountCoverage?.FirstOrDefault(p => p.Account == account);
            var start = period?.Start ?? new DateOnly(result.Year, 1, 1);
            var end = period?.End ?? new DateOnly(result.Year, 12, 31);
            return result.ScopeConfirmed && result.Sources.Any(s => !s.Opening && s.Account == account &&
                s.HasPositions && s.End == end) && CashCovered(result.CashChecks, account, start, end);
        });
    }

    internal static bool CashCovered(IEnumerable<CashReconciliation> rows, string account, DateOnly start, DateOnly end)
    {
        var next = start;
        foreach (var row in rows.Where(c => c.Account == account && c.Starting.HasValue &&
                     c.ReportedEnding.HasValue && c.Status == "一致").OrderBy(c => c.Start))
        {
            if (row.End < next) continue;
            if (row.Start > next) return false;
            if (row.End >= end) return true;
            next = row.End.AddDays(1);
        }
        return false;
    }
}
