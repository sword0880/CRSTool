using CRS.Application;
using CRS.Domain;

internal static partial class CoreAmountChecks
{
    private static void CheckAggregationBoundaries()
    {
        var service = new AnnualTaxAggregationService();
        var rate = new AppliedRate(2025, "USD", 1, "synthetic", "", "", null, null, false, true);
        CalculationResult Source(string account, AppliedRate? fx, string? incomeAccount = null,
            bool legacy = false, bool blocked = false, bool temporary = false,
            ReconciliationStatus reconciliation = ReconciliationStatus.Matched) => new()
        {
            Year = 2025,
            SnapshotId = account,
            CoveredAccounts = [account],
            Rates = fx is null ? [] : [fx],
            TaxInputs = legacy ? null : new(1, TaxEngine.PolicyVersion,
                [new(incomeAccount ?? account, 2025, "USD", 10, 0)], []),
            Summary = new(10, 0, 0, 2, 0, 0, 2, 2),
            EstimatedTopUpCny = 2,
            CalculationStatus = blocked ? CalculationStatus.Blocked : CalculationStatus.Completed,
            DataCompleteness = DataCompleteness.Confirmed,
            ReconciliationStatus = reconciliation,
            Reconciled = reconciliation == ReconciliationStatus.Matched,
            UsageLabel = UsageLabel.ReviewReady,
            Provisional = temporary
        };

        void Reject(string reason, params CalculationResult[] sources)
        {
            try { service.Aggregate("LOCAL_USER", 2025, sources); }
            catch (CrsException e) when (e.Message.Contains(reason, StringComparison.Ordinal)) { return; }
            throw new Exception($"年度汇总未拒绝异常输入 {reason}");
        }

        var a = Source("A", rate);
        Reject("冻结汇率", Source("A", null));
        Reject("来源不一致", a, Source("B", rate with { Source = "another" }));
        Reject("错年度", Source("A", rate with { Year = 2024 }));
        Reject("超出运行范围", a, Source("B", rate, incomeAccount: "A"));
        // 同时存在重复账户与无效汇率，必须优先拒绝范围冲突。
        Reject("重复账户", a, Source("A", rate with { Value = 0 }));

        var missing = Source("B", rate, legacy: true, reconciliation: ReconciliationStatus.NotVerifiable);
        var blocked = Source("C", rate, blocked: true, reconciliation: ReconciliationStatus.Differences);
        var temporary = Source("D", rate, temporary: true);
        foreach (var sources in new[] { new[] { a, missing, blocked, temporary }, new[] { temporary, blocked, missing, a } })
        {
            var result = service.Aggregate("LOCAL_USER", 2025, sources);
            Equal(CalculationStatus.Blocked, result.CalculationStatus, "汇总阻断优先");
            Equal(DataCompleteness.Incomplete, result.DataCompleteness, "历史原币事实缺失");
            Equal(ReconciliationStatus.Differences, result.ReconciliationStatus, "差异优先于不可验证");
            Equal(UsageLabel.Provisional, result.UsageLabel, "保留临时标签");
            Equal(6m, result.Summary.SupplementTax, "只计算已知事实");
            Equal<decimal?>(null, result.Summary.EstimatedTopUpCny, "汇总摘要不得保留预计补税");
            Equal<decimal?>(null, result.EstimatedTopUpCny, "汇总任务不得保留预计补税");
            Equal(false, result.Trust.CanCarry, "年度汇总禁止结转");
            Rows(["TAX_FACTS_MISSING", "AGGREGATION_INCOMPLETE"], result.Issues.Select(i => i.Code).ToArray(), "汇总问题");
        }
        Console.WriteLine("年度汇总边界通过：5 项输入拒绝、复合状态正序与逆序。");
    }
}
