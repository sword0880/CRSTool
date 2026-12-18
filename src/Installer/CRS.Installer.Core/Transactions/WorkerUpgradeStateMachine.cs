namespace CRS.Installer.Core.Transactions;

public sealed record UpgradeHealthEvidence(
    bool WorkerRunning,
    bool ExpectedPluginsStarted,
    bool StorageMigrationsRequired,
    bool StorageMigrationReceiptVerified);

/// <summary>
/// Enforces the existing Worker format-1 transaction order and persists each transition.
/// Starting is the irreversible boundary: it sets NewFactsPossible before the Worker can open storage.
/// </summary>
public sealed class WorkerUpgradeStateMachine(WorkerUpgradeJournalStore journal)
{
    public async Task<WorkerUpgradeRecord> AdvanceAsync(
        WorkerUpgradeRecord current,
        string nextStage,
        CancellationToken cancellationToken = default)
    {
        if (nextStage == "Starting")
        {
            RequireStage(current, "Switched");
            var starting = current with
            {
                Stage = "Starting",
                NewFactsPossible = true,
                StorageMigrationReceiptHash = null,
                UpdatedUtc = DateTimeOffset.UtcNow
            };
            await journal.WriteAsync(starting, cancellationToken);
            return starting;
        }

        if (nextStage == "BackedUp")
        {
            RequireStage(current, "Prepared");
            if (current.BackupManifestHash is null)
                throw new InvalidOperationException("A durable snapshot manifest hash is required before recording BackedUp.");
        }
        else if (nextStage == "Staged") RequireStage(current, "BackedUp");
        else if (nextStage == "Switched")
        {
            RequireStage(current, "Staged");
            if (current.BackupManifestHash is null)
                throw new InvalidOperationException("A verified backup manifest is required before switching program generations.");
        }
        else if (nextStage == "Healthy")
            throw new InvalidOperationException("Use MarkHealthyAsync with explicit health evidence.");
        else if (nextStage == "Committed") RequireStage(current, "Healthy");
        else if (nextStage == "RollingBack")
        {
            if (current.NewFactsPossible)
                throw new InvalidOperationException("Rollback is prohibited after NewFactsPossible becomes true.");
            if (current.Stage is "Committed" or "RolledBack")
                throw new InvalidOperationException("A terminal transaction cannot enter rollback.");
        }
        else if (nextStage == "RolledBack")
        {
            RequireStage(current, "RollingBack");
            if (current.NewFactsPossible)
                throw new InvalidOperationException("Rollback is prohibited after NewFactsPossible becomes true.");
        }
        else if (nextStage == "NeedsManualRepair")
        {
            if (current.Stage is "Committed" or "RolledBack")
                throw new InvalidOperationException("A terminal transaction cannot be rewritten as NeedsManualRepair.");
        }
        else
            throw new ArgumentOutOfRangeException(nameof(nextStage), nextStage, "Unknown Worker upgrade stage.");

        var updated = current with { Stage = nextStage, UpdatedUtc = DateTimeOffset.UtcNow };
        await journal.WriteAsync(updated, cancellationToken);
        return updated;
    }

    public async Task<WorkerUpgradeRecord> MarkHealthyAsync(
        WorkerUpgradeRecord current,
        UpgradeHealthEvidence evidence,
        CancellationToken cancellationToken = default)
    {
        RequireStage(current, "Starting");
        if (!current.NewFactsPossible || !evidence.WorkerRunning || !evidence.ExpectedPluginsStarted)
            throw new InvalidOperationException("Worker and all expected plugins must be healthy before confirming the candidate.");
        if (evidence.StorageMigrationsRequired &&
            (current.StorageMigrationReceiptHash is null || !evidence.StorageMigrationReceiptVerified))
            throw new InvalidOperationException("A verified storage migration receipt is required before confirming the candidate.");
        if (!evidence.StorageMigrationsRequired && current.StorageMigrationReceiptHash is not null)
            throw new InvalidOperationException("A storage migration receipt exists although the candidate declares no storage migrations.");
        var healthy = current with { Stage = "Healthy", UpdatedUtc = DateTimeOffset.UtcNow };
        await journal.WriteAsync(healthy, cancellationToken);
        return healthy;
    }

    private static void RequireStage(WorkerUpgradeRecord record, string expected)
    {
        if (!string.Equals(record.Stage, expected, StringComparison.Ordinal))
            throw new InvalidOperationException($"Invalid Worker upgrade transition: {record.Stage} -> {expected}.");
    }
}
