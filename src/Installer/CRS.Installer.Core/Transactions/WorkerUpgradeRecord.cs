namespace CRS.Installer.Core.Transactions;

/// <summary>
/// Format-1 journal contract shared with CRS.Worker.Service/WorkerUpgradeJournal.
/// Property names intentionally retain the existing PascalCase JSON wire format.
/// </summary>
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
}
