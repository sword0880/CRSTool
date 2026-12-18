using CRS.Installer.Core.Abstractions;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Packages;

namespace CRS.Installer.Core.Transactions;

/// <summary>
/// First-install transaction. It never overwrites an existing program tree or database,
/// and deliberately preserves failed installation evidence for diagnosis.
/// </summary>
public sealed class FirstInstallCoordinator(
    WorkerPackageVerifier verifier,
    IInstallationJournal journal,
    IFirstInstallPlatform platform,
    InstallerLog log)
{
    public async Task<InstallationJournalEntry> InstallAsync(
        string packageDirectory,
        string trustedManifestSha256,
        string programDirectory,
        string dataDirectory,
        CancellationToken cancellationToken = default)
    {
        var verification = await verifier.VerifyAsync(packageDirectory, trustedManifestSha256, cancellationToken);
        if (!verification.IsValid || verification.Manifest is null)
            throw new InvalidDataException("Worker package verification failed: " + string.Join("; ", verification.Errors));
        if (verification.Manifest.Development)
            throw new InvalidDataException("Development Worker packages cannot be installed through the production installer.");

        var program = Path.GetFullPath(programDirectory);
        var data = Path.GetFullPath(dataDirectory);
        await using var maintenanceLock = await platform.AcquireMaintenanceLockAsync(data, cancellationToken);

        var previous = await journal.ReadAsync(cancellationToken);
        if (previous is not null)
        {
            if (previous.Stage is not (InstallationStage.Committed or InstallationStage.RolledBack))
                throw new InvalidOperationException($"An unresolved installer transaction exists: {previous.TransactionId:N}/{previous.Stage}.");
            if (!string.Equals(previous.CandidateManifestSha256, verification.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A retained C# installation journal only permits reinstalling the same confirmed release.");
        }

        var legacy = await new LegacyUpgradeJournalReader().ReadAsync(data, cancellationToken);
        if (legacy is not null)
        {
            if (legacy.Stage is not ("Committed" or "RolledBack"))
                throw new InvalidOperationException($"An unresolved legacy Worker upgrade transaction exists: {legacy.Id}/{legacy.Stage}.");
            var confirmedHash = legacy.Stage == "RolledBack" ? legacy.PreviousReleaseHash : legacy.CandidateReleaseHash;
            if (!string.Equals(confirmedHash, verification.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A retained legacy Worker journal only permits reinstalling its confirmed release generation.");
        }

        if (await platform.ServiceExistsAsync(cancellationToken))
            throw new InvalidOperationException("CRSBackgroundService already exists. First-install refuses to replace an existing service.");
        if (await platform.ProgramDirectoryExistsAsync(program, cancellationToken))
            throw new InvalidOperationException("The Worker program directory already exists. First-install refuses to mix releases.");

        var now = DateTimeOffset.UtcNow;
        var record = new InstallationJournalEntry(
            1, Guid.NewGuid(), "CRS.Worker.Service", string.Empty, verification.Manifest.Version,
            string.Empty, verification.ManifestSha256, InstallationStage.Prepared, false, now, now);

        await journal.WriteAsync(record, cancellationToken);
        try
        {
            await log.WriteAsync("Information", "FirstInstallPrepared", record.TransactionId,
                new Dictionary<string, object?> { ["version"] = record.CandidateVersion }, cancellationToken);
            await platform.PrepareDirectoriesAsync(program, data, cancellationToken);
            await platform.CopyVerifiedPackageAsync(verification, program, cancellationToken);
            var copied = await verifier.VerifyAsync(program, record.CandidateManifestSha256, cancellationToken);
            if (!copied.IsValid)
                throw new InvalidDataException("Copied Worker package failed verification: " + string.Join("; ", copied.Errors));
            record = await AdvanceAsync(record, InstallationStage.Staged, journal, log, cancellationToken);

            var executable = Path.Combine(program, "CRS.Worker.Service.exe");
            await platform.RegisterServiceAsync(executable, cancellationToken);
            await platform.ApplyDirectorySecurityAsync(program, data, cancellationToken);
            await platform.VerifyServiceRegistrationAsync(executable, cancellationToken);
            record = await AdvanceAsync(record, InstallationStage.Switched, journal, log, cancellationToken);

            record = await AdvanceAsync(record, InstallationStage.Starting, journal, log, cancellationToken);
            await platform.StartServiceAsync(TimeSpan.FromSeconds(45), cancellationToken);
            await platform.WaitForHealthAsync(executable, TimeSpan.FromSeconds(45), cancellationToken);
            record = await AdvanceAsync(record, InstallationStage.Healthy, journal, log, cancellationToken);
            record = await AdvanceAsync(record, InstallationStage.Committed, journal, log, cancellationToken);
            await log.WriteAsync("Information", "FirstInstallCommitted", record.TransactionId,
                new Dictionary<string, object?> { ["version"] = record.CandidateVersion }, cancellationToken);
            return record;
        }
        catch (Exception error)
        {
            try { await platform.StopAndDisableServiceAsync(TimeSpan.FromSeconds(30), CancellationToken.None); }
            catch (Exception stopError)
            {
                await log.WriteAsync("Error", "FirstInstallServiceQuiesceFailed", record.TransactionId,
                    new Dictionary<string, object?> { ["errorType"] = stopError.GetType().Name }, CancellationToken.None);
            }

            var failed = record with
            {
                Stage = InstallationStage.NeedsManualRepair,
                FailureCode = error.GetType().Name,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await journal.WriteAsync(failed, CancellationToken.None);
            await log.WriteAsync("Error", "FirstInstallNeedsManualRepair", record.TransactionId,
                new Dictionary<string, object?> { ["errorType"] = error.GetType().Name, ["stage"] = record.Stage.ToString() },
                CancellationToken.None);
            throw;
        }
    }

    private static async Task<InstallationJournalEntry> AdvanceAsync(
        InstallationJournalEntry current,
        InstallationStage stage,
        IInstallationJournal journal,
        InstallerLog log,
        CancellationToken cancellationToken)
    {
        var next = current with { Stage = stage, UpdatedAt = DateTimeOffset.UtcNow };
        await journal.WriteAsync(next, cancellationToken);
        await log.WriteAsync("Information", "InstallStageChanged", current.TransactionId,
            new Dictionary<string, object?> { ["from"] = current.Stage.ToString(), ["to"] = stage.ToString() },
            cancellationToken);
        return next;
    }
}
