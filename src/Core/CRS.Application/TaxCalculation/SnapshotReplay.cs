using CRS.Application.Abstractions;
using System.Text.Json.Nodes;

namespace CRS.Application;

/// <summary>同一历史任务的重放前校验与结果封存。重放不能读取当前汇率或替换原任务。</summary>
internal sealed class SnapshotReplay(CalculationResult snapshot, ICalculationEvidence evidence)
{
    internal (ImportData Data, CanonicalConfirmations Confirmations, CarryDocument? Carry, ReplayExecutionContext Context)
        Prepare(CancellationToken cancellation)
    {
        VerifyBuild();
        cancellation.ThrowIfCancellationRequested();
        if (!snapshot.IsReplayable || snapshot.InputRecoveryMode != InputRecoveryMode.CanonicalLocalSnapshot)
            throw new CrsException("该历史结果未保存可重放的规范化快照。");

        var document = CanonicalInputReader.ReadFull(snapshot);
        var context = ReplayExecutionContext.Read(snapshot);
        var data = document.ToImportData();
        data.ImportProvenance = snapshot.ImportProvenance?.ToList();
        cancellation.ThrowIfCancellationRequested();
        return (data, document.Confirmations, document.Carry, context);
    }

    private void VerifyBuild()
    {
        RunEvidenceSeal.Verify(snapshot);
        if (snapshot.EvidenceSeal is not { } seal) return;
        if (seal.ApplicationSha256 != RunEvidenceSeal.AssemblyHash(typeof(CalculationService).Assembly.Location)
            || seal.DomainSha256 != RunEvidenceSeal.AssemblyHash(typeof(FifoEngine).Assembly.Location)
            || seal.InfrastructureSha256 != evidence.InfrastructureAssemblyHash)
            throw new CrsException("历史执行构建与当前版本不同，不能用新程序冒充原版本复算；仍可查看冻结结果。");
    }

    internal CalculationResult Complete(CalculationResult replay)
    {
        if (replay.CanonicalInputDigest != snapshot.CanonicalInputDigest)
            throw new CrsException("重放后的输入摘要不一致，历史结果不能被静默替换。");
        // 全量业务输出一致才允许作为复算结果；时间、运行编号和父运行不参与金额比对。
        ReplayResultComparison.Verify(snapshot, replay);
        replay.ParentSnapshotId = snapshot.SnapshotId;
        var audit = JsonNode.Parse(replay.SnapshotJson)!.AsObject();
        audit["parentSnapshotId"] = snapshot.SnapshotId;
        replay.SnapshotJson = audit.ToJsonString();
        replay.SealForPersistence(evidence.InfrastructureAssemblyHash);
        return replay.Freeze();
    }
}
