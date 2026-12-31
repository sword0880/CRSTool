namespace CRS.Domain;

/// <summary>集中判定运行的四维状态，目录重整阶段沿用现有准入规则。</summary>
public static class ResultStatusPolicy
{
    public static UsageLabel Usage(CalculationStatus status, DataCompleteness completeness,
        ReconciliationStatus reconciliation, bool provisional, bool evidenceConfirmed)
    {
        if (provisional) return UsageLabel.Provisional;
        return status == CalculationStatus.Completed && completeness == DataCompleteness.Confirmed
            && reconciliation == ReconciliationStatus.Matched && evidenceConfirmed
            ? UsageLabel.ReviewReady : UsageLabel.ReviewOnly;
    }

    public static bool BlocksCarry(Issue issue) => issue.AffectsCost || issue.Code is
        "INCOMPLETE_PERIOD" or "OPENING_UNCONFIRMED" or "SCOPE_UNCONFIRMED" or "UNSUPPORTED_POSITION"
        or "MISSING_END_POSITIONS" or "MISSING_COST" or "POSITION_MISMATCH" or "UNSUPPORTED_TRANSFER"
        or "OPENING_CONFLICT" or "FUTU_UPGRADE_COST_GAP" or "AMBIGUOUS_FIFO_ORDER"
        or "DUPLICATE_CONFLICT" or "LOT_OVERLAP" or "XML_INVALID";

    public static bool Confirmed(AppliedRate rate) => rate.SourceConfirmed && !rate.Provisional && rate.Value > 0;

    /// <summary>根据已有问题、对账和汇率信息计算状态；税务证据规则另按整改工单完善。</summary>
    public static (CalculationStatus calculationStatus, DataCompleteness completeness,
        ReconciliationStatus reconciliation, UsageLabel usage, decimal? estimated) Evaluate(
        List<Issue> finalIssues, bool scopeConfirmed, bool positionReconciled,
        List<CashReconciliation> cashChecks, List<PnlReconciliation> pnlChecks,
        bool provisional, IEnumerable<AppliedRate> appliedRates, TaxSummary summary, bool hasReconciliationEvidence = true)
    {
        var completenessCodes = new[] { "INCOMPLETE_PERIOD", "OPENING_UNCONFIRMED", "SCOPE_UNCONFIRMED", "MISSING_END_POSITIONS",
            "MISSING_COST", "POSITION_MISMATCH", "UNSUPPORTED_TRANSFER", "UNSUPPORTED_SECTION", "CASH_REPORT_MISMATCH",
            "MISSING_TRADE_FILE", "MISSING_CASH_FLOWS", "MISSING_ACCOUNT_INCOME", "INCOME_ACCOUNT_UNCONFIRMED", "OPENING_CONFLICT",
            "FUTU_CASH_EVIDENCE", "FUND_TRADE_EVIDENCE", "FUND_POSITION_EVIDENCE", "FUTU_UPGRADE_COST_GAP" };
        var incomplete = finalIssues.Any(i => completenessCodes.Contains(i.Code)) || !scopeConfirmed;
        var hardBlocked = finalIssues.Any(i => i.Code is "DUPLICATE_CONFLICT" or "LOT_OVERLAP" or "XML_INVALID");
        var reconciliation = cashChecks.Count == 0 && pnlChecks.Count == 0 && !positionReconciled ? ReconciliationStatus.NotVerifiable
            : cashChecks.Any(c => c.Status != "一致") || pnlChecks.Any(p => p.Status != "一致") || !positionReconciled
                ? ReconciliationStatus.Differences : cashChecks.Count == 0 || !hasReconciliationEvidence ? ReconciliationStatus.NotVerifiable : ReconciliationStatus.Matched;
        var calculationStatus = hardBlocked ? CalculationStatus.Blocked : finalIssues.Count == 0 ? CalculationStatus.Completed : CalculationStatus.Partial;
        var completeness = incomplete ? DataCompleteness.Incomplete : finalIssues.Count == 0 ? DataCompleteness.Confirmed : DataCompleteness.Unconfirmed;
        var usage = Usage(calculationStatus, completeness, reconciliation, provisional, appliedRates.All(Confirmed));
        var estimated = usage == UsageLabel.ReviewReady ? (decimal?)summary.SupplementTax : null;
        return (calculationStatus, completeness, reconciliation, usage, estimated);
    }
}
