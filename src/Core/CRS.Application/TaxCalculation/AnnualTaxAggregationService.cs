using System.Text.Json;

namespace CRS.Application;

/// <summary>把已独立完成的账户结果聚合到同一纳税人年度范围，不参与 FIFO 库存匹配。</summary>
public sealed class AnnualTaxAggregationService
{
    /// <summary>按纳税人范围合并多个账户结果，并向上传递最保守的完整性和对账状态。</summary>
    public CalculationResult Aggregate(string taxpayerScopeId, int year, IReadOnlyCollection<CalculationResult> results)
    {
        var prepared = AnnualAggregationInputs.Prepare(taxpayerScopeId, year, results);
        var inputs = prepared.Facts;
        var income = inputs.SelectMany(i => i.Income).ToList();
        var foreignTax = inputs.SelectMany(i => i.ForeignTax).ToList();
        var matches = results.SelectMany(r => r.Matches).ToList();
        var issues = results.SelectMany(r => r.Issues).ToList();
        var withholding = WithholdingReview.ReviewAndTotal(foreignTax, issues);
        // 汇总原币收入、净税款与已匹配收益后，只执行一次年度算法；不相加账户税额。
        var summary = TaxEngine.Calculate(income, matches, withholding, year, prepared.Rate);
        var factsMissing = inputs.Count != results.Count;
        var decision = AnnualAggregationStatus.Evaluate(results, factsMissing, issues);
        var estimated = decision.Usage == UsageLabel.ReviewReady ? (decimal?)summary.SupplementTax : null;
        summary = summary with { EstimatedTopUpCny = estimated };

        // 混合券商的原币事实不能用单一券商标识表达。
        var combined = !factsMissing && inputs.Select(i => i.Broker).Distinct().Count() == 1
            ? new TaxCalculationInputs(1, TaxEngine.PolicyVersion, income, foreignTax, inputs[0].Broker) : null;
        var result = BuildResult(taxpayerScopeId, year, results, prepared, matches, summary, combined, decision);
        return FreezeWithSources(result);
    }

    private static CalculationResult BuildResult(string taxpayerScopeId, int year,
        IReadOnlyCollection<CalculationResult> results, AnnualAggregationInputs prepared, List<Match> matches,
        TaxSummary summary, TaxCalculationInputs? combined, AnnualAggregationStatus decision)
    {
        return new CalculationResult
        {
            SnapshotId = Guid.NewGuid().ToString("N"),
            Year = year,
            TaxpayerScopeId = taxpayerScopeId,
            Broker = results.Select(r => r.Broker).Distinct().Count() == 1 ? results.First().Broker : "MULTI",
            CoveredAccounts = prepared.Accounts.Distinct().Order().ToList(),
            AggregationSources = results.OrderBy(r => r.SnapshotId, StringComparer.Ordinal)
                .Select(r => new AggregationSource(r.SnapshotId, r.Broker, r.Year,
                    r.CoveredAccounts.Order(StringComparer.Ordinal).ToArray())).ToList(),
            ImportedTradeCount = results.All(r => r.ImportedTradeCount is not null)
                ? results.Sum(r => r.ImportedTradeCount!.Value) : null,
            AnnualIncome = results.SelectMany(r => r.AnnualIncome).ToList(),
            FundMovements = results.SelectMany(r => r.FundMovements).ToList(),
            TradeAmountChecks = results.SelectMany(r => r.TradeAmountChecks).ToList(),
            SecurityMovements = results.SelectMany(r => r.SecurityMovements).ToList(),
            Summary = summary,
            TaxInputs = combined,
            Matches = matches,
            Issues = decision.Issues,
            Warnings = results.SelectMany(r => r.Warnings).Distinct().ToList(),
            CashChecks = results.SelectMany(r => r.CashChecks).ToList(),
            PnlChecks = results.SelectMany(r => r.PnlChecks).ToList(),
            Rates = prepared.Rates,
            Sources = results.SelectMany(r => r.Sources).ToList(),
            ImportProvenance = TaxImportProvenance.Merge(results.SelectMany(r => r.ImportProvenance ?? [])),
            OpeningZero = results.All(r => r.OpeningZero),
            ScopeConfirmed = results.All(r => r.ScopeConfirmed),
            Provisional = decision.Provisional,
            Reconciled = decision.Reconciliation == ReconciliationStatus.Matched,
            CalculationStatus = decision.Status,
            DataCompleteness = decision.Completeness,
            ReconciliationStatus = decision.Reconciliation,
            UsageLabel = decision.Usage,
            UnknownGainCount = results.Sum(r => r.UnknownGainCount),
            EstimatedTopUpCny = summary.EstimatedTopUpCny,
            EndingLots = [],
            EndingRounding = [],
            CarryEligible = false,
            InputRecoveryMode = InputRecoveryMode.Unavailable,
            IsReplayable = false
        };
    }

    private static CalculationResult FreezeWithSources(CalculationResult result)
    {
        var sourceIds = result.AggregationSources.Select(r => r.SnapshotId).Where(id => id != "").ToArray();
        // 聚合快照只记录父运行编号和状态，账户原始快照仍保持不可变并可单独追溯。
        result.SnapshotJson = JsonSerializer.Serialize(new
        {
            result.SnapshotId, result.TaxpayerScopeId, result.Year, parentSnapshotIds = sourceIds,
            aggregationSources = result.AggregationSources, policy = TaxEngine.PolicyVersion,
            result.CalculationStatus, result.DataCompleteness, result.ReconciliationStatus, result.UsageLabel,
            createdUtc = CRS.Timing.BeijingClock.Now
        });
        return result.Freeze();
    }
}
