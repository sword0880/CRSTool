using CRS.Installer.Core.Abstractions;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Diagnostics;

namespace CRS.Installer.Core.Transactions;

/// <summary>安装管理器独占维护锁并提交事务。Worker 写入 Starting 和 Healthy，恢复时保留现有数据。</summary>
public sealed class UpgradeCoordinator(IUpgradePlatform platform, WorkerPackageVerifier verifier, Action<string>? checkpoint = null,
    Action<PackageVerificationResult, WorkerUpgradeRecord?>? verifyPrevious = null, InstallationProgress? progress = null, TimeSpan? maintenanceLockTimeout = null,
    UpgradeSpacePreflight? spacePreflight = null)
{
    private static string Executable(string program) => UpgradeFiles.Child(program, "CRS.Worker.Service.exe");
    private static FileStream Lock(string data, string name) =>
        new(UpgradeFiles.Child(data, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    private static void ColdGate(string data)
    {
        if (File.Exists(UpgradeFiles.Child(data, "maintenance/cold-recovery.json")))
            throw new InvalidOperationException("Cold recovery hold is active.");
    }
    private static bool Terminal(WorkerUpgradeRecord r) => r.Stage is "Committed" or "RolledBack";
    private static string ActiveHash(WorkerUpgradeRecord r) => r.Stage == "RolledBack" ? r.PreviousReleaseHash : r.CandidateReleaseHash;
    private static void Require(bool condition, string reason) { if (!condition) throw new InvalidOperationException(reason); }
    private static void CheckTimeout(TimeSpan timeout) =>
        Require(timeout.TotalSeconds is >= 300 and <= 1800, "Startup timeout must be 300–1800 seconds.");

    private async Task<PackageVerificationResult> Verify(string path, string hash, CancellationToken ct, bool allowDevelopment = false, string role = "package")
    {
        Require(hash.Length == 64 && hash.All(char.IsAsciiHexDigit), "Trusted digest is required.");
        var package = await verifier.VerifyAsync(path, hash, ct);
        if (!package.IsValid || package.Manifest is null)
            throw new InvalidDataException($"Worker {role} verification failed: " + string.Join("; ", package.Errors));
        if (package.Manifest.Development && !allowDevelopment)
            throw new InvalidDataException(role == "installed baseline"
                ? $"Worker installed baseline {package.Manifest.Version} is a development release without an eligible confirmed legacy upgrade journal."
                : $"Worker {role} {package.Manifest.Version} is a development release; a formal release is required.");
        return package;
    }

    public async Task<WorkerUpgradeRecord> UpgradeAsync(string source, string digest, string program, string data,
        TimeSpan timeout, string? pluginId = null, CancellationToken ct = default)
    {
        progress?.Report(InstallationProgressStage.Checking);
        CheckTimeout(timeout);
        program = Path.GetFullPath(program); data = Path.GetFullPath(data); source = Path.GetFullPath(source);
        UpgradeFiles.RejectLinks(program); UpgradeFiles.RejectLinks(data); UpgradeFiles.RejectLinks(source);
        var relative = Path.GetRelativePath(program, source);
        Require(relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative), "Candidate must be outside the active directory.");
        if (!InstallationStateDetector.PathExists(UpgradeFiles.Child(program, "release.json")))
            throw new InvalidOperationException("Worker installed program or release manifest is missing. Use deploy with the original verified release to repair it before upgrading.");
        await platform.ValidateRegistrationAsync(program, true, ct);
        ColdGate(data);
        var firstBeforePause = await new JsonInstallationJournal(data).ReadAsync(ct);
        Require(firstBeforePause is null || firstBeforePause.Stage is InstallationStage.Committed or InstallationStage.RolledBack,
            "An unresolved first-install exists.");
        var beforePause = await new WorkerUpgradeJournalStore(data).ReadAsync(ct);
        Require(beforePause is null || Terminal(beforePause), "An unresolved upgrade exists.");
        progress?.Report(InstallationProgressStage.Verifying);
        var preflight = spacePreflight ?? new UpgradeSpacePreflight();
        var incoming = await Verify(source, digest, ct, role: "candidate");
        preflight.Check(program, data, incoming, ct);
        progress?.Report(InstallationProgressStage.PausingCleanup);
        await platform.PauseCleanupAsync(program, ct);
        using var operation = await InstallationLock.AcquireAsync(UpgradeFiles.Child(data, "maintenance.lock"), progress, maintenanceLockTimeout, ct);
        ColdGate(data);
        var firstInstall = await new JsonInstallationJournal(data).ReadAsync(ct);
        Require(firstInstall is null || firstInstall.Stage is InstallationStage.Committed or InstallationStage.RolledBack, "An unresolved first-install exists.");
        var journal = new WorkerUpgradeJournalStore(data);
        var existing = await journal.ReadAsync(ct);
        Require(existing is null || Terminal(existing), "An unresolved upgrade exists.");
        Require(beforePause == existing, "Maintenance generation changed while waiting for the lock; retry with the current release.");
        await platform.ValidateRegistrationAsync(program, true, ct);
        progress?.Report(InstallationProgressStage.Verifying);
        var candidate = await Verify(source, digest, ct, role: "candidate");
        var previousHash = existing is null ? UpgradeFiles.Hash(UpgradeFiles.Child(program, "release.json")) : ActiveHash(existing);
        // Legacy local deployments used development manifests. Only a full upgrade from
        // an already confirmed, hash-bound unsigned installation may migrate that baseline.
        // Never allow development candidates or independent plugin updates on this exception.
        var legacyConfirmed = pluginId is null && existing is not null && Terminal(existing) &&
            !File.Exists(UpgradeFiles.Child(program, "release.json.p7s"));
        var previous = await Verify(program, previousHash, ct, allowDevelopment: legacyConfirmed || verifyPrevious is not null,
            role: "installed baseline");
        if (previous.Manifest!.Development && legacyConfirmed)
        {
            var confirmedVersion = existing!.Stage == "RolledBack" ? existing.PreviousVersion : existing.CandidateVersion;
            Require(previous.Manifest.Version == confirmedVersion, "Installed development baseline version does not match the confirmed upgrade journal.");
        }
        verifyPrevious?.Invoke(previous, existing);
        ReleaseUpgradePolicy.Check(previous, candidate, pluginId);
        progress?.ReportVersions(previous.Manifest.Version, candidate.Manifest!.Version);
        var migrationTime = ReleaseUpgradePolicy.MigrationBudget(candidate);
        var programLayout = ReleaseUpgradePolicy.ProgramLayout(candidate);
        preflight.Check(program, data, candidate, ct);
        Directory.CreateDirectory(UpgradeFiles.Child(data, "maintenance"));
        if (existing is not null)
        {
            var archive = UpgradeFiles.Child(data, "maintenance/" + existing.Id + ".json");
            if (File.Exists(archive))
            {
                var archived = System.Text.Json.JsonSerializer.Deserialize<WorkerUpgradeRecord>(File.ReadAllBytes(archive));
                Require(archived == existing, "Previous journal archive conflicts.");
            }
            else UpgradeFiles.WriteNewJson(archive, existing);
        }
        var record = new WorkerUpgradeRecord(1, Guid.NewGuid().ToString("N"), previous.ManifestSha256, candidate.ManifestSha256,
            previous.Manifest!.Version, candidate.Manifest!.Version, "Prepared", false, DateTimeOffset.UtcNow)
        {
            ProgramLayout = programLayout
        };
        var machine = new WorkerUpgradeStateMachine(journal);
        if (pluginId is not null) PluginRecoveryScope.Create(data, record, pluginId, previous, candidate);
        await journal.WriteAsync(record, ct);
        var stopped = false;
        var startingCandidate = false;
        try
        {
            checkpoint?.Invoke("Prepared");
            progress?.Report(InstallationProgressStage.StoppingService);
            await platform.DisableAndStopAsync(ct);
            stopped = true;
            using (Lock(data, "owner.lock"))
            {
                checkpoint?.Invoke("Stopped");
                preflight.Check(program, data, candidate, ct);
                progress?.Report(InstallationProgressStage.BackingUp);
                record = UpgradeFiles.Snapshot(data, record, ct, progress);
                checkpoint?.Invoke("BackupCopied");
                record = await machine.AdvanceAsync(record, "BackedUp", ct);
                checkpoint?.Invoke("BackedUp");
                var paths = UpgradeFiles.Paths(program, record);
                progress?.Report(InstallationProgressStage.Staging);
                await platform.StageAsync(candidate, paths.Stage, paths.Active, ct);
                progress?.Report(InstallationProgressStage.VerifyingPayload);
                var staged = await Verify(paths.Stage, record.CandidateReleaseHash, ct);
                ReleaseUpgradePolicy.Check(previous, staged, pluginId);
                record = await machine.AdvanceAsync(record, "Staged", ct);
                checkpoint?.Invoke("Staged");
                progress?.Report(InstallationProgressStage.Activating);
                UpgradeFiles.VerifySnapshot(data, record, ct);
                await Verify(paths.Active, record.PreviousReleaseHash, ct, allowDevelopment: previous.Manifest.Development);
                DirectoryActivation.Move(Path.GetDirectoryName(program)!, paths.Active, paths.Previous, progress, cancellationToken: ct);
                checkpoint?.Invoke("PreviousMoved");
                DirectoryActivation.Move(Path.GetDirectoryName(program)!, paths.Stage, paths.Active, progress, cancellationToken: ct);
                checkpoint?.Invoke("CandidateMoved");
                record = await machine.AdvanceAsync(record, "Switched", ct);
                checkpoint?.Invoke("Switched");
            }
            startingCandidate = true;
            return await StartAndConfirm(journal, record, program, data, timeout + migrationTime, "Healthy", ct);
        }
        catch (Exception error)
        {
            if (error is DirectoryActivationException activation)
                await LogActivationFailure(data, record.Id, activation);
            if (stopped && !startingCandidate && platform.SupportsAutomaticRestore)
            {
                try
                {
                    await RestoreBeforeStartupAsync(record, journal, program, data, pluginId, timeout);
                }
                catch (Exception recoveryError)
                {
                    await PreserveForRepair(journal);
                    throw new AggregateException("Worker 升级失败，自动恢复未完成。请核对事务日志。", error, recoveryError);
                }
                // A healthy old generation is not a successful upgrade. Keep the original failure visible.
                throw;
            }
            if ((await journal.ReadAsync(CancellationToken.None)) is not { Stage: "Committed" })
                await PreserveForRepair(journal);
            throw;
        }
    }

    // Called only inside the original maintenance lock, after a confirmed stop and before any start request.
    private async Task RestoreBeforeStartupAsync(WorkerUpgradeRecord expected, WorkerUpgradeJournalStore journal,
        string program, string data, string? pluginId, TimeSpan timeout)
    {
        var ct = CancellationToken.None;
        progress?.Report(InstallationProgressStage.Recovering);
        await platform.ValidateRegistrationAsync(program, false, ct);
        WorkerUpgradeRecord restored;
        using (Lock(data, "owner.lock"))
        {
            ColdGate(data);
            var current = await journal.ReadAsync(ct) ?? throw new InvalidDataException("Missing Worker journal.");
            Require(current.Stage is "Prepared" or "BackedUp" or "Staged" or "Switched" &&
                !current.NewFactsPossible && current.StorageMigrationReceiptHash is null &&
                (current == expected || (current.Stage == "Prepared" && current.BackupManifestHash is null &&
                    current == (expected with { BackupManifestHash = null }))), "Unexpected Worker transaction state.");
            PluginRecoveryScope.RequireRecoverySelection(data, current, UpgradeRecoveryAction.RestorePrevious, pluginId);
            var paths = UpgradeFiles.Paths(program, current);
            Require(!Path.Exists(paths.Failed) && (current.Stage is "Staged" or "Switched" || !Path.Exists(paths.Previous)),
                "Conflicting Worker recovery directories.");
            if (expected.BackupManifestHash is null) _ = UpgradeFiles.LiveBytes(data, ct);
            restored = await RestoreProgramAsync(expected, journal, program, data, ct);
        }
        await StartAndConfirm(journal, restored, program, data, timeout, "RolledBack", ct);
    }

    private async Task<WorkerUpgradeRecord> RestoreProgramAsync(WorkerUpgradeRecord record, WorkerUpgradeJournalStore journal,
        string program, string data, CancellationToken ct)
    {
        var paths = UpgradeFiles.Paths(program, record);
        var machine = new WorkerUpgradeStateMachine(journal);
        Require(!Terminal(record) && !record.NewFactsPossible, "Rollback no longer safe.");
        var old = Directory.Exists(paths.Previous) ? paths.Previous : paths.Active;
        await Verify(old, record.PreviousReleaseHash, ct, allowDevelopment: true);
        var backup = record.BackupManifestHash is not null;
        var same = backup && UpgradeFiles.Same(UpgradeFiles.VerifySnapshot(data, record, ct), UpgradeFiles.Inventory(data, true, ct));
        var decision = UpgradeRecoveryPolicy.Evaluate(record, UpgradeRecoveryAction.RestorePrevious, new("", false, true, backup, same));
        Require(decision.Allowed, decision.Reason);
        if (Directory.Exists(paths.Failed)) await Verify(paths.Failed, record.CandidateReleaseHash, ct);
        if (Directory.Exists(paths.Previous))
        {
            if (Directory.Exists(paths.Active))
            {
                await Verify(paths.Active, record.CandidateReleaseHash, ct);
                Require(!Directory.Exists(paths.Failed), "Conflicting failed candidate directory.");
            }
            record = await machine.AdvanceAsync(record, "RollingBack", ct);
            if (Directory.Exists(paths.Active))
            { DirectoryActivation.Move(Path.GetDirectoryName(program)!, paths.Active, paths.Failed, progress, InstallationProgressStage.Recovering, ct); checkpoint?.Invoke("RollbackCandidateMoved"); }
            DirectoryActivation.Move(Path.GetDirectoryName(program)!, paths.Previous, paths.Active, progress, InstallationProgressStage.Recovering, ct);
            checkpoint?.Invoke("RollbackPreviousMoved");
        }
        else if (record.Stage != "RollingBack")
            record = await machine.AdvanceAsync(record, "RollingBack", ct);
        await Verify(paths.Active, record.PreviousReleaseHash, ct, allowDevelopment: true);
        return await machine.AdvanceAsync(record, "RolledBack", ct);
    }

    public async Task<WorkerUpgradeRecord> RecoverAsync(string program, string data, UpgradeRecoveryAction action,
        TimeSpan timeout, CancellationToken ct = default, string? expectedTransactionId = null, string? expectedStage = null, string? expectedPluginId = null)
    {
        CheckTimeout(timeout);
        program = Path.GetFullPath(program); data = Path.GetFullPath(data);
        var journal = new WorkerUpgradeJournalStore(data);
        if (action == UpgradeRecoveryAction.Status)
        {
            var status = await journal.ReadAsync(ct) ?? throw new InvalidOperationException("No upgrade journal.");
            VerifyRecoverySelection(status);
            return status;
        }
        UpgradeFiles.RejectLinks(program); UpgradeFiles.RejectLinks(data);
        await platform.ValidateRegistrationAsync(program, false, ct);
        ColdGate(data);
        var selected = await journal.ReadAsync(ct) ?? throw new InvalidOperationException("No upgrade journal.");
        VerifyRecoverySelection(selected);
        Require((action == UpgradeRecoveryAction.ResumeConfirmed) == Terminal(selected), "Incorrect recovery action for journal stage.");
        Require(action != UpgradeRecoveryAction.RestorePrevious || !selected.NewFactsPossible, "New facts may exist; rollback denied.");
        progress?.Report(InstallationProgressStage.PausingCleanup);
        await platform.PauseCleanupAsync(program, ct);
        using var operation = await InstallationLock.AcquireAsync(UpgradeFiles.Child(data, "maintenance.lock"), progress, maintenanceLockTimeout, ct);
        ColdGate(data);
        var firstInstall = await new JsonInstallationJournal(data).ReadAsync(ct);
        Require(firstInstall is null || firstInstall.Stage is InstallationStage.Committed or InstallationStage.RolledBack, "An unresolved first-install exists.");
        var record = await journal.ReadAsync(ct) ?? throw new InvalidOperationException("No upgrade journal.");
        VerifyRecoverySelection(record);
        Require(record.Id == selected.Id && record.Stage == selected.Stage, "Maintenance generation changed while waiting for the lock.");
        await platform.ValidateRegistrationAsync(program, false, ct);
        Require((action == UpgradeRecoveryAction.ResumeConfirmed) == Terminal(record), "Incorrect recovery action for journal stage.");
        Require(action != UpgradeRecoveryAction.RestorePrevious || !record.NewFactsPossible, "New facts may exist; rollback denied.");
        try
        {
            await platform.DisableAndStopAsync(ct);
            TimeSpan migration;
            using (Lock(data, "owner.lock"))
            {
                var current = await journal.ReadAsync(ct) ?? throw new InvalidDataException("Upgrade journal disappeared.");
                Require(current.Id == record.Id, "Maintenance generation changed.");
                record = current;
                var paths = UpgradeFiles.Paths(program, record);
                if (action == UpgradeRecoveryAction.RestorePrevious)
                {
                    record = await RestoreProgramAsync(record, journal, program, data, ct);
                }
                else if (action == UpgradeRecoveryAction.RetryCandidate)
                {
                    Require(!Terminal(record) && record.Stage != "RollingBack", "Cannot retry this generation.");
                    UpgradeFiles.VerifySnapshot(data, record, ct);
                    if (!Directory.Exists(paths.Active) && Directory.Exists(paths.Stage))
                    {
                        await Verify(paths.Stage, record.CandidateReleaseHash, ct);
                        await Verify(paths.Previous, record.PreviousReleaseHash, ct, allowDevelopment: true);
                        DirectoryActivation.Move(Path.GetDirectoryName(program)!, paths.Stage, paths.Active, progress, InstallationProgressStage.Recovering, ct);
                    }
                    else if (Directory.Exists(paths.Active) && Directory.Exists(paths.Stage) && !Directory.Exists(paths.Previous))
                    {
                        // 候选程序尚未打开数据。激活前先保留旧程序。
                        Require(!record.NewFactsPossible, "Conflicting candidate locations.");
                        await Verify(paths.Active, record.PreviousReleaseHash, ct, allowDevelopment: true);
                        await Verify(paths.Stage, record.CandidateReleaseHash, ct);
                        DirectoryActivation.Move(Path.GetDirectoryName(program)!, paths.Active, paths.Previous, progress, InstallationProgressStage.Recovering, ct);
                        checkpoint?.Invoke("PreviousMoved");
                        DirectoryActivation.Move(Path.GetDirectoryName(program)!, paths.Stage, paths.Active, progress, InstallationProgressStage.Recovering, ct);
                    }
                    await Verify(paths.Active, record.CandidateReleaseHash, ct);
                    // 保留已有的新事实风险，由 Worker 在启动时重置迁移回执。
                    record = record with { Stage = "Switched", UpdatedUtc = DateTimeOffset.UtcNow };
                    await journal.WriteAsync(record, ct);
                }
                else if (action == UpgradeRecoveryAction.ResumeConfirmed)
                {
                    Require(Terminal(record), "Transaction no longer terminal.");
                    await Verify(paths.Active, ActiveHash(record), ct, allowDevelopment: record.Stage == "RolledBack");
                }
                else throw new ArgumentOutOfRangeException(nameof(action));
                var active = await Verify(paths.Active, ActiveHash(record), ct, allowDevelopment: record.Stage == "RolledBack");
                migration = ReleaseUpgradePolicy.MigrationBudget(active);
            }
            return await StartAndConfirm(journal, record, program, data, timeout + migration,
                action == UpgradeRecoveryAction.RetryCandidate ? "Healthy" : record.Stage, ct);
        }
        catch (Exception error)
        {
            if (error is DirectoryActivationException activation)
                await LogActivationFailure(data, record.Id, activation);
            await PreserveForRepair(journal);
            throw;
        }

        void VerifyRecoverySelection(WorkerUpgradeRecord current)
        {
            Require(expectedTransactionId is null || current.Id == expectedTransactionId,
                "Recovery selection is stale: transaction changed.");
            Require(expectedStage is null || current.Stage == expectedStage,
                "Recovery selection is stale: stage changed.");
            Require(expectedPluginId is null || expectedTransactionId is not null && expectedStage is not null,
                "Plugin recovery requires transaction ID and stage.");
            PluginRecoveryScope.RequireRecoverySelection(data, current, action, expectedPluginId);
        }
    }

    private async Task<WorkerUpgradeRecord> StartAndConfirm(WorkerUpgradeJournalStore journal, WorkerUpgradeRecord record,
        string program, string data, TimeSpan timeout, string expected, CancellationToken ct)
    {
        // Worker 持有数据租约核对快照后，在打开数据库前写入 Starting。
        progress?.Report(InstallationProgressStage.CheckingHealth);
        // Startup and declared migrations run without file progress; declare their bound for monitoring.
        progress?.Limit(timeout + TimeSpan.FromSeconds(60));
        await platform.EnableStartAndWaitHealthyAsync(program, timeout, ct);
        var current = await journal.ReadAsync(ct) ?? throw new InvalidDataException("Worker did not persist health.");
        Require(current.Id == record.Id && current.Stage == expected && current.ProgramLayout == record.ProgramLayout &&
            UpgradeFiles.Equal(ActiveHash(current), ActiveHash(record)),
            "Worker health journal does not match the expected generation.");
        var active = await Verify(program, ActiveHash(current), ct, allowDevelopment: current.Stage == "RolledBack");
        if (expected == "Healthy")
        {
            Require(current.NewFactsPossible, "Worker did not record the data-open boundary.");
            ReleaseUpgradePolicy.VerifyReceipt(data, current, active);
            checkpoint?.Invoke("CandidateHealthy");
            progress?.Report(InstallationProgressStage.Finalizing);
            current = await new WorkerUpgradeStateMachine(journal).AdvanceAsync(current, "Committed", ct);
            checkpoint?.Invoke("Committed");
            // 清理只处理旧程序，保留维护快照、失败候选和暂存现场。
            progress?.Report(InstallationProgressStage.CleaningOldVersions);
            await PruneOldPrograms(program, data, current);
        }
        return current;
    }

    private async Task PruneOldPrograms(string program, string data, WorkerUpgradeRecord current)
    {
        try
        {
            var paths = UpgradeFiles.Paths(program, current);
            await Verify(paths.Previous, current.PreviousReleaseHash, CancellationToken.None, allowDevelopment: true);
            var maintenance = UpgradeFiles.Child(data, "maintenance");
            foreach (var file in Directory.EnumerateFiles(maintenance, "*.json"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (!Guid.TryParseExact(id, "N", out _) || id == current.Id) continue;
                try
                {
                    // 由归档日志确认旧程序所属事务及目录，只清理已经提交且文件摘要一致的上一代。
                    var archive = UpgradeFiles.Child(maintenance, id + ".json");
                    if (new FileInfo(archive).Length is <= 0 or > 16 * 1024) continue;
                    var past = System.Text.Json.JsonSerializer.Deserialize<WorkerUpgradeRecord>(File.ReadAllBytes(archive));
                    if (past is null || past.Format != 1 || past.Id != id || past.Stage != "Committed") continue;
                    var folder = UpgradeFiles.Paths(program, past).Previous;
                    if (!Directory.Exists(folder)) continue;
                    await Verify(folder, past.PreviousReleaseHash, CancellationToken.None, allowDevelopment: true);
                    VersionRetention.DeleteVerifiedDirectory(Path.GetDirectoryName(program)!, folder);
                    if (past.ProgramLayout == 1 && !Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(folder)!).Any())
                        Directory.Delete(Path.GetDirectoryName(folder)!);
                }
                catch (Exception ex) { Console.Error.WriteLine("保留旧程序：" + ex.GetType().Name); }
            }
        }
        catch (Exception ex) { Console.Error.WriteLine("Old program cleanup skipped: " + ex.GetType().Name); }
    }

    private static async Task LogActivationFailure(string data, string transactionId, DirectoryActivationException error)
    {
        try
        {
            var log = new InstallerLog(UpgradeFiles.Child(data, "maintenance/installer.jsonl"));
            await log.WriteAsync("Error", "WorkerDirectoryActivationFailed", Guid.ParseExact(transactionId, "N"),
                new Dictionary<string, object?> { ["nativeErrorCode"] = error.NativeErrorCode, ["error"] = error.Message },
                CancellationToken.None);
        }
        catch { /* Diagnostics must not prevent repair or hide the original error. */ }
    }

    private async Task PreserveForRepair(WorkerUpgradeJournalStore journal)
    {
        // Worker 启动时可能已写入新事实标记，以磁盘上的事务状态为准。
        await platform.DisableAndStopAsync(CancellationToken.None);
        var current = await journal.ReadAsync(CancellationToken.None);
        if (current is not null && !Terminal(current))
            await new WorkerUpgradeStateMachine(journal).AdvanceAsync(current, "NeedsManualRepair", CancellationToken.None);
    }
}
