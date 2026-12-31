namespace CRS.Application;

/// <summary>由已完成的年度核算与对账结果生成统一输出。此处不再读取文件或请求新汇率。</summary>
internal sealed class AnnualResultBuilder(ImportData data, PreparedAnnualInput prepared, int year,
    bool openingZero, bool scopeConfirmed, string? recalculatedFromSnapshotId)
{
    internal CalculationResult Build(FifoEngine engine, List<Match> matches,
        (TaxSummary Summary, TaxCalculationInputs Inputs) tax,
        (List<PnlReconciliation> Pnl, List<CashReconciliation> Cash, bool HasEvidence) checks,
        IEnumerable<AppliedRate> rates, bool positionReconciled,
        bool provisional, (string Json, string Digest) input, bool replayable)
    {
        var (summary, taxInputs) = tax;
        var (pnlChecks, cashChecks, hasReconciliationEvidence) = checks;
        var finalIssues = prepared.Issues.Distinct().ToList();
        var (calculationStatus, completeness, reconciliation, usage, estimated) = ResultStatusPolicy.Evaluate(
            finalIssues, scopeConfirmed, positionReconciled, cashChecks, pnlChecks, provisional, rates,
            summary, hasReconciliationEvidence);
        summary = summary with { EstimatedTopUpCny = estimated };
        return new CalculationResult
        {
            Year = year,
            Broker = data.Broker,
            RecalculatedFromSnapshotId = recalculatedFromSnapshotId,
            ImportProvenance = TaxImportProvenance.Merge(data.ImportProvenance ?? []),
            ImportedTradeCount = data.Trades.Count(t => t.Time.Year == year),
            AccountPeriods = data.AccountPeriods.Count == 0 ? null :
                (SnapshotList<AccountPeriodEvidence>)data.AccountPeriods.OrderBy(p => p.Account, StringComparer.Ordinal).ToList(),
            AccountCoverage = Coverage(data, prepared, provisional, finalIssues),
            SessionTrades = FifoOrdering.Trades(data.Trades.Where(t => t.Time.Year == year)).ToList(),
            AnnualIncome = data.AnnualIncome,
            FundMovements = data.FundMovements.Where(f => f.Date.Year == year).ToList(),
            TradeAmountChecks = data.TradeAmountChecks.Where(c =>
                data.Trades.Any(t => t.Id == c.TradeId && t.Time.Year == year)).ToList(),
            SecurityMovements = data.SecurityMovements,
            Summary = summary,
            TaxInputs = taxInputs,
            Matches = matches,
            Issues = finalIssues,
            Warnings = data.Warnings,
            CashChecks = cashChecks,
            PnlChecks = pnlChecks,
            Rates = rates.OrderBy(r => r.Currency).ToList(),
            Sources = data.Sources,
            EndingLots = engine.EndingLots,
            EndingRounding = engine.EndingRounding,
            OpeningZero = openingZero,
            ScopeConfirmed = scopeConfirmed,
            Provisional = provisional,
            Reconciled = reconciliation == ReconciliationStatus.Matched,
            CarryEligible = positionReconciled && engine.Uncertain.Count == 0 && !provisional
                && !data.AccountPeriods.Any(p => p.Closed is { } close && close <= prepared.End)
                && !finalIssues.Any(ResultStatusPolicy.BlocksCarry),
            CalculationStatus = calculationStatus,
            DataCompleteness = completeness,
            ReconciliationStatus = reconciliation,
            UsageLabel = usage,
            CoveredAccounts = prepared.Accounts.ToList(),
            UnknownGainCount = finalIssues.Count(i => i.Code == "MISSING_COST"),
            EstimatedTopUpCny = estimated,
            InputRecoveryMode = replayable ? InputRecoveryMode.CanonicalLocalSnapshot : InputRecoveryMode.ReimportOriginalFiles,
            CanonicalInputDigest = input.Digest,
            CanonicalInputJson = input.Json,
            IsReplayable = replayable
        };
    }

    private static SnapshotList<AccountCoverage>? Coverage(ImportData data, PreparedAnnualInput prepared,
        bool provisional, List<Issue> issues)
    {
        if (data.AccountPeriods.Count == 0) return null;
        return prepared.Accounts.Select(account =>
        {
            var window = AccountPeriodPolicy.Window(data, account, prepared.Begin, prepared.End);
            var fullYear = window.Start == prepared.Begin && window.End == prepared.End;
            var kind = provisional ? "Provisional" : fullYear ? "CalendarYear" : "AccountActivity";
            var complete = !issues.Any(i => i.Code == "INCOMPLETE_PERIOD" && i.Account == account);
            return new AccountCoverage(account, window.Start, window.End, kind, complete);
        }).ToList();
    }
}
