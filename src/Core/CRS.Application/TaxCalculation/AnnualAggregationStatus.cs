namespace CRS.Application;

/// <summary>年度汇总分别合并运行状态、资料完整性与对账结论，任何来源都不能由其他账户代为放行。</summary>
internal sealed record AnnualAggregationStatus(CalculationStatus Status, DataCompleteness Completeness,
    ReconciliationStatus Reconciliation, UsageLabel Usage, bool Provisional, List<Issue> Issues)
{
    internal static AnnualAggregationStatus Evaluate(IReadOnlyCollection<CalculationResult> results,
        bool factsMissing, List<Issue> issues)
    {
        if (factsMissing)
            issues.Add(new("TAX_FACTS_MISSING", "历史运行缺少可聚合收入或未限额税款事实，仅显示已有事实，年度预计补税保持为空。"));
        if (results.Any(r => r.CalculationStatus != CalculationStatus.Completed))
            issues.Add(new("AGGREGATION_INCOMPLETE", "纳入年度范围的账户结果存在未完成项，年度预计补税保持为空。"));
        issues = issues.Distinct().ToList();
        var status = MergeStatus(results, issues.Count);
        var completeness = MergeCompleteness(results, factsMissing);
        var decisions = results.Select(r => r.Trust).ToArray();
        var reconciliation = MergeReconciliation(decisions);
        var provisional = decisions.Any(r => r.Usage == UsageLabel.Provisional);
        var usage = ResultStatusPolicy.Usage(status, completeness, reconciliation, provisional,
            !factsMissing && decisions.All(r => r.Complete));
        return new(status, completeness, reconciliation, usage, provisional, issues);
    }

    private static CalculationStatus MergeStatus(IEnumerable<CalculationResult> results, int issueCount)
    {
        if (results.Any(r => r.CalculationStatus == CalculationStatus.Blocked))
            return CalculationStatus.Blocked;
        return issueCount == 0 && results.All(r => r.CalculationStatus == CalculationStatus.Completed)
            ? CalculationStatus.Completed : CalculationStatus.Partial;
    }

    private static DataCompleteness MergeCompleteness(IEnumerable<CalculationResult> results, bool factsMissing)
    {
        if (factsMissing || results.Any(r => r.DataCompleteness == DataCompleteness.Incomplete))
            return DataCompleteness.Incomplete;
        return results.All(r => r.DataCompleteness == DataCompleteness.Confirmed)
            ? DataCompleteness.Confirmed : DataCompleteness.Unconfirmed;
    }

    private static ReconciliationStatus MergeReconciliation(IEnumerable<ResultTrust> decisions)
    {
        if (decisions.Any(r => r.Reconciliation == ReconciliationStatus.Differences))
            return ReconciliationStatus.Differences;
        return decisions.All(r => r.Reconciliation == ReconciliationStatus.Matched)
            ? ReconciliationStatus.Matched : ReconciliationStatus.NotVerifiable;
    }
}
