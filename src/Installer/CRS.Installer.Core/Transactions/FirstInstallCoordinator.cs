using CRS.Installer.Core.Abstractions;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Packages;

namespace CRS.Installer.Core.Transactions;

/// <summary>首次安装保留现有数据库和失败现场，并拒绝覆盖活动程序目录。</summary>
public sealed class FirstInstallCoordinator(
    WorkerPackageVerifier verifier,
    IInstallationJournal journal,
    IFirstInstallPlatform platform,
    InstallerLog log, InstallationProgress? progress = null)
{
    public async Task<InstallationJournalEntry> InstallAsync(
        string packageDirectory,
        string trustedManifestSha256,
        string programDirectory,
        string dataDirectory,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(InstallationProgressStage.Verifying);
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
        }

        if (InstallationStateDetector.PathExists(UpgradeFiles.Child(data, "maintenance/cold-recovery.json")))
            throw new InvalidOperationException("存在冷恢复标记，不能以重装绕过停写状态。");
        var legacy = await new LegacyUpgradeJournalReader().ReadAsync(data, cancellationToken);
        if (legacy is not null)
        {
            if (legacy.Stage is not ("Committed" or "RolledBack"))
                throw new InvalidOperationException($"An unresolved legacy Worker upgrade transaction exists: {legacy.Id}/{legacy.Stage}.");
            var confirmedHash = legacy.Stage == "RolledBack" ? legacy.PreviousReleaseHash : legacy.CandidateReleaseHash;
            if (!string.Equals(confirmedHash, verification.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A retained legacy Worker journal only permits reinstalling its confirmed release generation.");
        }
        else if (previous is not null && !UpgradeFiles.Equal(previous.CandidateManifestSha256, verification.ManifestSha256))
        {
            throw new InvalidOperationException("保留的安装日志仅允许重装同一已确认发行。");
        }

        if (await platform.ServiceExistsAsync(cancellationToken))
            throw new InvalidOperationException("CRSBackgroundService already exists. First-install refuses to replace an existing service.");
        if (await platform.ProgramDirectoryExistsAsync(program, cancellationToken))
            throw new InvalidOperationException("The Worker program directory already exists. First-install refuses to mix releases.");

        progress?.ReportVersions(string.Empty, verification.Manifest.Version);

        var now = DateTimeOffset.UtcNow;
        var record = new InstallationJournalEntry(
            1, Guid.NewGuid(), "CRS.Worker.Service", string.Empty, verification.Manifest.Version,
            string.Empty, verification.ManifestSha256, InstallationStage.Prepared, false, now, now);

        await journal.WriteAsync(record, cancellationToken);
        try
        {
            await WriteLogAsync(log, "Information", "FirstInstallPrepared", record.TransactionId,
                new Dictionary<string, object?> { ["version"] = record.CandidateVersion }, cancellationToken);
            progress?.Report(InstallationProgressStage.Staging);
            await platform.PrepareDirectoriesAsync(program, data, cancellationToken);
            await platform.CopyVerifiedPackageAsync(verification, program, cancellationToken);
            progress?.Report(InstallationProgressStage.VerifyingPayload);
            var copied = await verifier.VerifyAsync(program, record.CandidateManifestSha256, cancellationToken);
            if (!copied.IsValid)
                throw new InvalidDataException("Copied Worker package failed verification: " + string.Join("; ", copied.Errors));
            record = await AdvanceAsync(record, InstallationStage.Staged, journal, log, cancellationToken);

            var executable = Path.Combine(program, "CRS.Worker.Service.exe");
            progress?.Report(InstallationProgressStage.Registering);
            await platform.RegisterServiceAsync(executable, cancellationToken);
            await platform.ApplyDirectorySecurityAsync(program, data, cancellationToken);
            await platform.VerifyServiceRegistrationAsync(executable, cancellationToken);
            record = await AdvanceAsync(record, InstallationStage.Switched, journal, log, cancellationToken);

            record = await AdvanceAsync(record with { NewFactsPossible = true }, InstallationStage.Starting, journal, log, cancellationToken);
            progress?.Report(InstallationProgressStage.StartingService);
            await platform.StartServiceAsync(TimeSpan.FromSeconds(45), cancellationToken);
            progress?.Report(InstallationProgressStage.CheckingHealth);
            await platform.WaitForHealthAsync(executable, TimeSpan.FromSeconds(45), cancellationToken);
            record = await AdvanceAsync(record, InstallationStage.Healthy, journal, log, cancellationToken);
            progress?.Report(InstallationProgressStage.Finalizing);
            record = await AdvanceAsync(record, InstallationStage.Committed, journal, log, cancellationToken);
            await WriteLogAsync(log, "Information", "FirstInstallCommitted", record.TransactionId,
                new Dictionary<string, object?> { ["version"] = record.CandidateVersion }, cancellationToken);
            return record;
        }
        catch (Exception error)
        {
            try { await platform.StopAndDisableServiceAsync(TimeSpan.FromSeconds(30), CancellationToken.None); }
            catch (Exception stopError)
            {
                await WriteLogAsync(log, "Error", "FirstInstallServiceQuiesceFailed", record.TransactionId,
                    new Dictionary<string, object?> { ["errorType"] = stopError.GetType().Name }, CancellationToken.None);
            }

            var failed = record with
            {
                Stage = InstallationStage.NeedsManualRepair,
                FailureCode = error.GetType().Name,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await journal.WriteAsync(failed, CancellationToken.None);
            await WriteLogAsync(log, "Error", "FirstInstallNeedsManualRepair", record.TransactionId,
                new Dictionary<string, object?> { ["errorType"] = error.GetType().Name, ["stage"] = record.Stage.ToString() },
                CancellationToken.None);
            throw;
        }
    }

    public async Task<InstallationJournalEntry> RepairAsync(string packageDirectory, string trustedManifestSha256,
        string programDirectory, string dataDirectory, CancellationToken cancellationToken = default)
    {
        progress?.Report(InstallationProgressStage.Verifying);
        var source = await verifier.VerifyAsync(packageDirectory, trustedManifestSha256, cancellationToken);
        var program = Path.GetFullPath(programDirectory);
        var data = Path.GetFullPath(dataDirectory);
        UpgradeFiles.RejectLinks(program);
        UpgradeFiles.RejectLinks(data);
        var relative = Path.GetRelativePath(program, Path.GetFullPath(packageDirectory));
        if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            throw new InvalidDataException("Repair source must be outside the active program tree.");
        await using var maintenanceLock = await platform.AcquireMaintenanceLockAsync(data, cancellationToken);
        if (InstallationStateDetector.PathExists(UpgradeFiles.Child(data, "maintenance/cold-recovery.json")))
            throw new InvalidOperationException("Cold recovery hold is active.");
        var previous = await journal.ReadAsync(cancellationToken);
        var upgrade = await new WorkerUpgradeJournalStore(data).ReadAsync(cancellationToken);
        progress?.Report(InstallationProgressStage.RepairingInstallation);
        var record = InstallationRepairCoordinator.BeginWorkerRepair(previous, upgrade, source, program, data);
        if (await platform.ServiceExistsAsync(cancellationToken))
            await platform.VerifyServiceRegistrationAsync(UpgradeFiles.Child(program, "CRS.Worker.Service.exe"),
                cancellationToken, requireAutomatic: false);
        await journal.WriteAsync(record, cancellationToken);
        await WriteLogAsync(log, "Information", "WorkerRepairPrepared", record.TransactionId,
            new Dictionary<string, object?> { ["version"] = record.CandidateVersion }, cancellationToken);
        return await RecoverLockedAsync(program, data, record.TransactionId, record.Stage, packageDirectory,
            trustedManifestSha256, cancellationToken);
    }
    /// <summary>Resume only the same first-install generation. Never restore or replace live data.</summary>
    public async Task<InstallationJournalEntry> RecoverAsync(
        string programDirectory, string dataDirectory, Guid expectedTransactionId, InstallationStage expectedStage,
        string? packageDirectory = null, string? trustedManifestSha256 = null, CancellationToken cancellationToken = default)
    {
        progress?.Report(InstallationProgressStage.Recovering);
        var program = Path.GetFullPath(programDirectory);
        var data = Path.GetFullPath(dataDirectory);
        UpgradeFiles.RejectLinks(program);
        UpgradeFiles.RejectLinks(data);
        await using var maintenanceLock = await platform.AcquireMaintenanceLockAsync(data, cancellationToken);
        return await RecoverLockedAsync(program, data, expectedTransactionId, expectedStage,
            packageDirectory, trustedManifestSha256, cancellationToken);
    }

    private async Task<InstallationJournalEntry> RecoverLockedAsync(string program, string data,
        Guid expectedTransactionId, InstallationStage expectedStage, string? packageDirectory,
        string? trustedManifestSha256, CancellationToken cancellationToken)
    {
        var record = await journal.ReadAsync(cancellationToken) ?? throw new InvalidOperationException("No first-install journal.");
        if (record.TransactionId != expectedTransactionId || record.Stage != expectedStage)
            throw new InvalidOperationException("First-install recovery selection is stale; refresh diagnostics.");
        if (!CanRecover(record))
            throw new InvalidOperationException("This journal is not an unresolved Worker first-install transaction.");
        if (record.IsRepair) progress?.Report(InstallationProgressStage.RepairingInstallation);
        progress?.ReportVersions(record.IsRepair ? record.PreviousVersion : string.Empty, record.CandidateVersion);
        if (InstallationStateDetector.PathExists(UpgradeFiles.Child(data, "maintenance/cold-recovery.json")))
            throw new InvalidOperationException("Cold recovery hold is active.");
        UpgradeFiles.RejectLinks(UpgradeFiles.Child(data, "maintenance/upgrade.json"));
        var upgrade = await new LegacyUpgradeJournalReader().ReadAsync(data, cancellationToken);
        if (upgrade is not null && (upgrade.Stage is not ("Committed" or "RolledBack") ||
            !UpgradeFiles.Equal(record.CandidateManifestSha256,
                upgrade.Stage == "RolledBack" ? upgrade.PreviousReleaseHash : upgrade.CandidateReleaseHash)))
            throw new InvalidOperationException("A conflicting Worker upgrade journal prevents first-install recovery.");

        PackageVerificationResult? source = null;
        if (packageDirectory is not null)
        {
            if (!UpgradeFiles.Equal(trustedManifestSha256, record.CandidateManifestSha256))
                throw new InvalidDataException("The supplied setup is not the original first-install release.");
            var relative = Path.GetRelativePath(program, Path.GetFullPath(packageDirectory));
            if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                throw new InvalidDataException("Recovery source must be outside the active program tree.");
            source = await VerifyCandidateAsync(packageDirectory, record, cancellationToken);
        }
        else if (trustedManifestSha256 is not null)
            throw new ArgumentException("A trusted digest requires a package directory.");

        var serviceExists = await platform.ServiceExistsAsync(cancellationToken);
        var programExists = await platform.ProgramDirectoryExistsAsync(program, cancellationToken);
        PackageVerificationResult? installed = programExists
            ? await verifier.VerifyAsync(program, record.CandidateManifestSha256, cancellationToken) : null;
        var valid = installed is { IsValid: true, Manifest: { Development: false } manifest } &&
            manifest.Version == record.CandidateVersion;
        if (!valid && (source is null || (serviceExists && !record.IsRepair)))
            throw new InvalidDataException("The installed Worker payload is incomplete or invalid. Rerun the original trusted setup for repair; preserve the files and data if the installation cannot be verified.");

        var executable = UpgradeFiles.Child(program, "CRS.Worker.Service.exe");
        // A same-name service may not belong to CRS. Verify its binary/account/type before any mutation.
        if (serviceExists)
            await platform.PrepareExistingServiceForRecoveryAsync(executable, cancellationToken);

        var canQuiesce = serviceExists;
        try
        {
            using var owner = record.IsRepair ? new FileStream(UpgradeFiles.Child(data, "owner.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;
            if (!valid)
            {
                progress?.Report(InstallationProgressStage.Staging);
                // A trusted rerun may resume a pre-registration copy. Preserve the incomplete program
                // tree rather than overlaying or deleting it. Never relocate the data directory.
                if (programExists)
                {
                    _ = UpgradeFiles.Inventory(program, live: false, cancellationToken);
                    var evidence = UpgradeFiles.TransactionProgramRoot(program, record.TransactionId);
                    Directory.CreateDirectory(evidence);
                    DirectoryActivation.Move(Path.GetDirectoryName(program)!, program, UpgradeFiles.Child(evidence, "incomplete-" + Guid.NewGuid().ToString("N")), progress, InstallationProgressStage.Staging, cancellationToken);
                }
                await platform.PrepareDirectoriesAsync(program, data, cancellationToken);
                await platform.CopyVerifiedPackageAsync(source!, program, cancellationToken);
                progress?.Report(InstallationProgressStage.VerifyingPayload);
                await VerifyCandidateAsync(program, record, cancellationToken);
            }
            record = await AdvanceAsync(record, InstallationStage.Staged, journal, log, cancellationToken);
            progress?.Report(InstallationProgressStage.Registering);
            if (!serviceExists)
            {
                await platform.RegisterServiceAsync(executable, cancellationToken);
                canQuiesce = true;
            }
            await platform.ApplyDirectorySecurityAsync(program, data, cancellationToken);
            await VerifyCandidateAsync(program, record, cancellationToken);
            await platform.VerifyServiceRegistrationAsync(executable, cancellationToken, requireAutomatic: false);
            record = await AdvanceAsync(record, InstallationStage.Switched, journal, log, cancellationToken);
            record = await AdvanceAsync(record with { NewFactsPossible = true }, InstallationStage.Starting, journal, log, cancellationToken);
            owner?.Dispose();
            progress?.Report(InstallationProgressStage.StartingService);
            await platform.StartServiceAsync(TimeSpan.FromSeconds(45), cancellationToken);
            progress?.Report(InstallationProgressStage.CheckingHealth);
            await platform.WaitForHealthAsync(executable, TimeSpan.FromSeconds(45), cancellationToken);
            record = await AdvanceAsync(record, InstallationStage.Healthy, journal, log, cancellationToken);
            progress?.Report(InstallationProgressStage.Finalizing);
            return await AdvanceAsync(record with { FailureCode = null }, InstallationStage.Committed, journal, log, cancellationToken);
        }
        catch (Exception error)
        {
            if (canQuiesce)
            {
                try { await platform.StopAndDisableServiceAsync(TimeSpan.FromSeconds(30), CancellationToken.None); }
                catch (Exception stopError)
                {
                    await WriteLogAsync(log, "Error", "FirstInstallRecoveryQuiesceFailed", record.TransactionId,
                        new Dictionary<string, object?> { ["errorType"] = stopError.GetType().Name }, CancellationToken.None);
                }
            }
            await journal.WriteAsync(record with { Stage = InstallationStage.NeedsManualRepair,
                FailureCode = error.GetType().Name, UpdatedAt = DateTimeOffset.UtcNow }, CancellationToken.None);
            await WriteLogAsync(log, "Error", "FirstInstallRecoveryFailed", record.TransactionId,
                new Dictionary<string, object?> { ["errorType"] = error.GetType().Name }, CancellationToken.None);
            throw;
        }
    }

    public static bool CanRecover(InstallationJournalEntry record) =>
        record.Product == "CRS.Worker.Service" &&
        (record.IsRepair ? record.PreviousVersion == record.CandidateVersion &&
            UpgradeFiles.Equal(record.PreviousManifestSha256, record.CandidateManifestSha256) :
            string.IsNullOrEmpty(record.PreviousVersion) && string.IsNullOrEmpty(record.PreviousManifestSha256)) &&
        record.Stage is InstallationStage.Prepared or InstallationStage.Staged or InstallationStage.Switched
            or InstallationStage.Starting or InstallationStage.Healthy or InstallationStage.NeedsManualRepair;

    private async Task<PackageVerificationResult> VerifyCandidateAsync(string path, InstallationJournalEntry record, CancellationToken token)
    {
        var result = await verifier.VerifyAsync(path, record.CandidateManifestSha256, token);
        if (!result.IsValid || result.Manifest is not { Development: false } ||
            result.Manifest.Version != record.CandidateVersion)
            throw new InvalidDataException("First-install candidate does not match the recorded release: " + string.Join("; ", result.Errors));
        return result;
    }

    // The atomic journal is authoritative. A full disk or inaccessible diagnostic log must
    // not turn an already committed install into a repair transaction, or hide its original failure.
    private static async Task WriteLogAsync(InstallerLog log, string level, string eventName, Guid transactionId,
        IReadOnlyDictionary<string, object?> properties, CancellationToken cancellationToken)
    {
        try { await log.WriteAsync(level, eventName, transactionId, properties, cancellationToken); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException ||
            error is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            System.Diagnostics.Trace.TraceWarning("First-install diagnostic log unavailable: {0}", error.GetType().Name);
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
        await WriteLogAsync(log, "Information", "InstallStageChanged", current.TransactionId,
            new Dictionary<string, object?> { ["from"] = current.Stage.ToString(), ["to"] = stage.ToString() },
            cancellationToken);
        return next;
    }
}
