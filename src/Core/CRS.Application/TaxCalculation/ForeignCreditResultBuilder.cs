using System.Text.Json;

namespace CRS.Application;

internal static class ForeignCreditResultBuilder
{
    /// <summary>生成派生任务，冻结新证据并保留原结果；尚未核对法定折算，不开放预计补税。</summary>
    internal static CalculationResult Create(CalculationResult source, ForeignCreditAssessment assessment)
    {
        var node = JsonSerializer.SerializeToNode(source)!.AsObject();
        var credit = assessment.CreditCny;
        if (credit > source.Summary.DividendInterestTax)
            throw new CrsException("国家分配的舍入与原收入税额存在差异，请核对分配及折算口径。");
        var summary = source.Summary with { ForeignCredit = credit,
            SupplementTax = Math.Max(source.Summary.DividendInterestTax - credit, 0) + source.Summary.GainTax, EstimatedTopUpCny = null };
        var snapshotId = Guid.NewGuid().ToString("N");
        node[nameof(CalculationResult.SnapshotId)] = snapshotId;
        node[nameof(CalculationResult.ParentSnapshotId)] = source.SnapshotId;
        node[nameof(CalculationResult.Summary)] = JsonSerializer.SerializeToNode(summary);
        node[nameof(CalculationResult.ForeignCreditAssessment)] = JsonSerializer.SerializeToNode(assessment);
        node[nameof(CalculationResult.EstimatedTopUpCny)] = null;
        var status = source.CalculationStatus == CalculationStatus.Blocked ? CalculationStatus.Blocked : CalculationStatus.Partial;
        node[nameof(CalculationResult.CalculationStatus)] = (int)status;
        node[nameof(CalculationResult.UsageLabel)] = (int)ResultStatusPolicy.Usage(status, source.DataCompleteness,
            source.Trust.Reconciliation, source.Trust.Usage == UsageLabel.Provisional, evidenceConfirmed: false);
        // 凭证复核属于新的输入类型，禁止沿用不含这些证据的旧重放快照。
        node[nameof(CalculationResult.IsReplayable)] = false;
        node[nameof(CalculationResult.InputRecoveryMode)] = (int)InputRecoveryMode.Unavailable;
        node[nameof(CalculationResult.CanonicalInputJson)] = "";
        node[nameof(CalculationResult.CanonicalInputDigest)] = "";
        var issues = source.Issues.Where(i => i.Code is not ("TAX_CREDIT_UNVERIFIED" or "TAX_CREDIT_REVIEW")).ToList();
        issues.Add(new("TAX_CREDIT_REVIEW", "国家分配及凭证摘要已登记；凭证真实性、税收协定、所得来源地与法定折算口径仍需人工核对。超限不自动结转，证券转让抵免未纳入。"));
        node[nameof(CalculationResult.Issues)] = JsonSerializer.SerializeToNode(issues);
        node[nameof(CalculationResult.SnapshotJson)] = JsonSerializer.Serialize(new
        {
            snapshotId, source.Year, source.Broker, parentSnapshotId = source.SnapshotId, createdUtc = CRS.Timing.BeijingClock.Now, policy = "FOREIGN_CREDIT_REVIEW_V1",
            assessment, originalSnapshot = source.SnapshotJson, summary
        });
        // 派生任务需重新封存；不能复制父运行摘要冒充本次结果。
        node[nameof(CalculationResult.EvidenceSeal)] = null;
        return node.Deserialize<CalculationResult>()!.Freeze();
    }
}
