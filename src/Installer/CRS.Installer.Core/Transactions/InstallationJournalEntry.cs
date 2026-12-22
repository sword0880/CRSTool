namespace CRS.Installer.Core.Transactions;

/// <summary>
/// Platform-neutral representation of a durable install/upgrade transaction.
/// Secrets and secret material must never be stored in this record.
/// </summary>
public sealed record InstallationJournalEntry(
    int SchemaVersion,
    Guid TransactionId,
    string Product,
    string PreviousVersion,
    string CandidateVersion,
    string PreviousManifestSha256,
    string CandidateManifestSha256,
    InstallationStage Stage,
    bool NewFactsPossible,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? FailureCode = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsRepair { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RepairBackupManifestSha256 { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsDisasterRecovery { get; init; }
}
