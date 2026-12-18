namespace CRS.Installer.Core.Transactions;

/// <summary>
/// Durable stages mirrored from the existing Worker upgrade journal.
/// Do not reorder or collapse stages without an explicit journal migration.
/// </summary>
public enum InstallationStage
{
    Prepared,
    Stopped,
    BackedUp,
    Staged,
    Switched,
    Starting,
    Healthy,
    Committed,
    RolledBack,
    NeedsManualRepair
}
