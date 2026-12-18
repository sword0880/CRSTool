namespace CRS.Installer.Core.Transactions;

/// <summary>与 Worker 共用的格式 1 事务记录，保留已有 JSON 字段名。</summary>
public sealed record WorkerUpgradeRecord(
    int Format,
    string Id,
    string PreviousReleaseHash,
    string CandidateReleaseHash,
    string PreviousVersion,
    string CandidateVersion,
    string Stage,
    bool NewFactsPossible,
    DateTimeOffset UpdatedUtc,
    string? BackupManifestHash = null)
{
    public string? StorageMigrationReceiptHash { get; init; }
    public int? ProgramLayout { get; init; }
}
