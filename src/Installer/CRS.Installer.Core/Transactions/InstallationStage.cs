namespace CRS.Installer.Core.Transactions;

/// <summary>Durable stages mirrored from the existing Worker upgrade journal.</summary>
public enum InstallationStage
{
    Prepared, Stopped, BackedUp, Staged, Switched, Starting, Healthy,
    Committed, RollingBack, RolledBack, NeedsManualRepair
}
