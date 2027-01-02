using CRS.Installer.Core.Abstractions;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;
using System.Text.Json;
using System.Diagnostics;

internal static class UpgradeExecutionChecks
{
    public static async Task<int> RunPreflightAsync(string root)
    {
        var attempts = 0;
        const string journal = "source-budgets.db-journal";
        var size = UpgradeSpacePreflight.MeasureRunningData(() =>
            ++attempts == 1 ? throw new FileNotFoundException("已提交", journal) : 1234L, default);
        if (size != 1234 || attempts != 2) throw new Exception("日志消失后应重新测量完整目录。");
        foreach (var missing in new[] { journal, "scheduler-config.db", "service-key.dpapi" })
        {
            attempts = 0;
            try
            {
                UpgradeSpacePreflight.MeasureRunningData(() =>
                {
                    attempts++;
                    throw new FileNotFoundException("缺失", missing);
                }, default);
                throw new Exception("不能放行缺失的文件。");
            }
            catch (FileNotFoundException) when (attempts == (missing == journal ? 3 : 1)) { }
        }
        using var cancel = new CancellationTokenSource();
        attempts = 0;
        try
        {
            UpgradeSpacePreflight.MeasureRunningData(() =>
            {
                attempts++;
                cancel.Cancel();
                throw new FileNotFoundException("已提交", journal);
            }, cancel.Token);
            throw new Exception("重测未响应取消。");
        }
        catch (OperationCanceledException) when (attempts == 1) { }
        Console.WriteLine("PASS SQLite 临时回滚日志消失、持续变化、关键文件缺失及取消");
        const long reserve = 64L * 1024 * 1024;
        long free = reserve + 300;
        var space = new UpgradeSpacePreflight(volume => volume == "program" ? reserve + 100 : free);
        space.CheckVolumes("program", "data", 100, 150, true);
        space.CheckVolumes("data", "DATA", 100, 200, false);
        void Denied(string programRoot, long staging, bool migration)
        {
            try { space.CheckVolumes(programRoot, "data", staging, 200, migration); }
            catch (IOException) { return; }
            throw new Exception("Insufficient disk space accepted.");
        }
        Denied("data", 101, false);
        Denied("program", 101, false);
        Denied("program", 100, true);
        int passed = 5;
        passed += await CheckDamagedJournalAsync(root);
        foreach (var scenario in new[] { "NoSpace", "LockSpace", "StoppedSpace", "Stopped", "BackupCopied",
            "BackedUp", "PartialCopy", "Staged", "PreviousMoved", "CandidateMoved", "Switched",
            "ChangedData", "BrokenOriginal", "FailHealth", "Committed" })
        {
            var dir = Path.Combine(root, scenario + Guid.NewGuid().ToString("N"));
            var program = Path.Combine(dir, "Background");
            var candidate = Path.Combine(dir, "candidate");
            var data = Directory.CreateDirectory(Path.Combine(dir, "data")).FullName;
            var db = Path.Combine(data, "scheduler-config.db");
            var key = Path.Combine(data, "service-key.dpapi");
            File.WriteAllText(db, "db");
            File.WriteAllText(key, "key");
            var original = Package(program, "2.0.4", "old");
            var target = Package(candidate, "2.0.5", "new");
            var store = new WorkerUpgradeJournalStore(data);
            var platform = new FakePlatform(store)
            {
                SupportsAutomaticRestore = true, FailStageWrite = scenario == "PartialCopy", FailHealth = scenario == "FailHealth"
            };
            free = scenario == "NoSpace" ? 0 : long.MaxValue;
            if (scenario == "LockSpace") platform.OnPauseCleanup = () => free = 0;
            void Inject(string stage)
            {
                if (stage == "Stopped" && scenario == "StoppedSpace") free = 0;
                if (stage == "Staged" && scenario is "ChangedData" or "BrokenOriginal")
                {
                    File.AppendAllText(scenario == "ChangedData" ? db : Path.Combine(program, "CRS.Worker.Service.exe"), "-changed");
                    throw new IOException("Injected conflict");
                }
                if (stage == scenario) throw new IOException("Injected failure " + stage);
            }
            var coordinator = new UpgradeCoordinator(platform, new WorkerPackageVerifier(), Inject,
                spacePreflight: new UpgradeSpacePreflight(_ => free));
            try
            {
                await coordinator.UpgradeAsync(candidate, target, program, data, TimeSpan.FromMinutes(5));
                throw new Exception("Failed upgrade reported success: " + scenario);
            }
            catch (IOException) { }
            catch (AggregateException) when (scenario is "ChangedData" or "BrokenOriginal") { }
            var record = await store.ReadAsync();
            if (scenario is "NoSpace" or "LockSpace")
                Check(record is null && platform.StopCalls == 0 && platform.PauseCalls == (scenario == "NoSpace" ? 0 : 1),
                    "Preflight changed a running installation: " + scenario);
            else if (scenario is "ChangedData" or "BrokenOriginal" or "FailHealth")
                Check(platform.Disabled && record is { Stage: "NeedsManualRepair" } &&
                    record.NewFactsPossible == (scenario == "FailHealth"), "Unsafe automatic recovery: " + scenario);
            else if (scenario == "Committed")
                Check(!platform.Disabled && record is { Stage: "Committed" } && platform.StopCalls == 1,
                    "Post-commit exception stopped a healthy Worker.");
            else
                Check(!platform.Disabled && platform.StartCalls == 1 && record is { Stage: "RolledBack", NewFactsPossible: false } &&
                    UpgradeFiles.Hash(Path.Combine(program, "release.json")) == original, "Failed to restore Worker: " + scenario);
            Check(File.ReadAllText(db) == (scenario == "ChangedData" ? "db-changed" : "db") && File.ReadAllText(key) == "key",
                "Data was overwritten: " + scenario);
            passed++;
        }
        Console.WriteLine($"PASS {passed} Worker volume, pre-stop, rollback, conflict and data-open boundary checks.");
        return passed;
    }

    public static async Task<int> RunLegacyBaselineAsync(string root)
    {
        int passed = 0;
        // A historical locally deployed Worker is eligible only when a terminal
        // transaction confirms its actual version and fingerprint.
        foreach (var scenario in new[] { "Committed", "RolledBack", "NoJournal", "WrongHash", "WrongVersion", "DevelopmentCandidate", "Plugin" })
        {
            var dir = Path.Combine(root, "legacy-baseline-" + Guid.NewGuid().ToString("N"));
            var program = Path.Combine(dir, "Background");
            var candidate = Path.Combine(dir, "candidate");
            var data = Path.Combine(dir, "data");
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "scheduler-config.db"), "db");
            File.WriteAllText(Path.Combine(data, "service-key.dpapi"), "key");
            var oldHash = Package(program, "2.0.4", "legacy", development: true);
            var newHash = Package(candidate, "2.0.5", "formal", development: scenario == "DevelopmentCandidate");
            var store = new WorkerUpgradeJournalStore(data);
            if (scenario != "NoJournal")
            {
                var rolledBack = scenario == "RolledBack";
                var confirmedHash = scenario == "WrongHash" ? new string('A',64) : oldHash;
                var version = scenario == "WrongVersion" ? "2.0.3" : "2.0.4";
                await store.WriteAsync(new WorkerUpgradeRecord(1, Guid.NewGuid().ToString("N"),
                    rolledBack ? confirmedHash : new string('B',64),
                    rolledBack ? new string('B',64) : confirmedHash,
                    rolledBack ? version : "2.0.3", rolledBack ? "2.0.5" : version,
                    rolledBack ? "RolledBack" : "Committed", !rolledBack, DateTimeOffset.UtcNow, new string('C',64)));
            }
            var platform = new FakePlatform(store);
            var coordinator = new UpgradeCoordinator(platform, new WorkerPackageVerifier());
            if (scenario is "Committed" or "RolledBack")
            {
                var completed = await coordinator.UpgradeAsync(candidate, newHash, program, data, TimeSpan.FromMinutes(5));
                Check(completed.Stage == "Committed" && completed.CandidateReleaseHash == newHash &&
                    File.ReadAllText(Path.Combine(data, "scheduler-config.db")) == "db", "Confirmed legacy baseline must migrate to a formal package without losing data.");
            }
            else
            {
                await Reject(() => coordinator.UpgradeAsync(candidate, newHash, program, data, TimeSpan.FromMinutes(5),
                    scenario == "Plugin" ? "crs.national-team" : null));
                Check(!platform.Disabled && UpgradeFiles.Hash(Path.Combine(program, "release.json")) == oldHash,
                    "Unverified legacy baseline, development candidate, or plugin update must be rejected before service shutdown: " + scenario);
            }
            passed++;
        }
        return passed;
    }

    public static async Task<int> RunAsync(string root)
    {
        var passed = await RunLegacyBaselineAsync(root);
        foreach (var fault in new[] { "", "BackedUp", "Staged", "PreviousMoved", "CandidateMoved", "Switched", "CandidateHealthy", "HealthFailure", "StageWriteFailure", "LiveChanged", "ColdHold", "ConcurrentMaintenance" })
        {
            var dir = Path.Combine(root, "upgrade-" + Guid.NewGuid().ToString("N"));
            var program = Path.Combine(dir, "Background");
            var candidate = Path.Combine(dir, "candidate");
            var data = Path.Combine(dir, "data");
            Directory.CreateDirectory(data);
            foreach (var name in new[] { "service-key.dpapi", "scheduler-config.db", "scheduler-config.db-wal", "scheduler-config.db-shm" })
                File.WriteAllText(Path.Combine(data, name), name);
            var oldHash = Package(program, "2.0.4", "old");
            var newHash = Package(candidate, "2.0.5", "new");
            var store = new WorkerUpgradeJournalStore(data);
            var platform = new FakePlatform(store) { FailHealth = fault == "HealthFailure", FailStageWrite = fault == "StageWriteFailure" };
            var progressEvents = new List<string>();
            using var progress = new InstallationProgress(progressEvents.Add);
            var coordinator = new UpgradeCoordinator(platform, new WorkerPackageVerifier(), stage =>
            {
                if (fault == stage || (fault == "LiveChanged" && stage == "Staged")) throw new IOException("Injected " + stage);
            }, progress: progress, maintenanceLockTimeout: TimeSpan.FromMilliseconds(350));
            var timeout = TimeSpan.FromMinutes(5);
            if (fault == "ColdHold")
            {
                Directory.CreateDirectory(Path.Combine(data, "maintenance"));
                File.WriteAllText(Path.Combine(data, "maintenance", "cold-recovery.json"), "{}");
                await Reject(() => coordinator.UpgradeAsync(candidate, newHash, program, data, timeout));
                Check(await store.ReadAsync() is null && !platform.Disabled, "Cold recovery hold must reject before stopping service.");
                passed++;
                continue;
            }
            if (fault == "ConcurrentMaintenance")
            {
                platform.OnPauseCleanup = () => throw new Exception("Unverified candidate must not pause cleanup.");
                await Reject(() => coordinator.UpgradeAsync(candidate, new string('0', 64), program, data, timeout));
                Check(platform.PauseCalls == 0 && await store.ReadAsync() is null, "Invalid candidates must not pause cleanup or create a transaction.");
                platform.OnPauseCleanup = () => throw new InvalidOperationException("Manual cleanup is active.");
                await Reject(() => coordinator.UpgradeAsync(candidate, newHash, program, data, timeout));
                Check(await store.ReadAsync() is null && !platform.Disabled, "A manual cleanup refusal must preserve the service and transaction.");
                platform.OnPauseCleanup = null;
                using (var hold = new FileStream(Path.Combine(data, "maintenance.lock"), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None))
                {
                    await Reject(() => coordinator.UpgradeAsync(candidate, newHash, program, data, timeout));
                    Check(await store.ReadAsync() is null && !platform.Disabled &&
                        UpgradeFiles.Hash(Path.Combine(program, "release.json")) == oldHash,
                        "Concurrent installer must not change service or transaction.");
                }
                using var cleanup = new FileStream(Path.Combine(data, "maintenance.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                platform.OnPauseCleanup = () => cleanup.Dispose();
                var completed = await coordinator.UpgradeAsync(candidate, newHash, program, data, timeout);
                Check(completed.Stage == "Committed", "Upgrade should proceed after maintenance lock release.");
                passed++;
                continue;
            }
            if (fault == "")
            {
                var finished = await coordinator.UpgradeAsync(candidate, newHash, program, data, timeout);
                Check(progressEvents.Where(line => !line.StartsWith("CRS_PROGRESS_V1|Files|")).Select(line => line.Split('|')[1]).SequenceEqual(new[] {
                    "Checking", "Verifying", "PausingCleanup", "Verifying", "Versions", "StoppingService", "BackingUp", "Staging", "VerifyingPayload", "Activating", "CheckingHealth", "Finalizing" }),
                    "Worker upgrade progress must follow real transaction stages.");
                Check(finished.Stage == "Committed" && finished.NewFactsPossible, "成功升级应提交。");
                var layout = UpgradeFiles.Paths(program, finished);
                Check(finished.ProgramLayout == 1 &&
                    layout.Previous == Path.Combine(dir, "Maintenance", "Background", finished.Id, "previous") &&
                    UpgradeFiles.Hash(Path.Combine(layout.Previous, "release.json")) == oldHash,
                    "程序事务应归入共享维护目录，并保留上一代。");
                var legacy = UpgradeFiles.Paths(program, finished with { ProgramLayout = null });
                Check(legacy.Previous == program + ".previous-" + finished.Id, "旧日志继续识别原备份目录。");
                await Reject(() => coordinator.RecoverAsync(program, data, UpgradeRecoveryAction.ResumeConfirmed, timeout,
                    expectedTransactionId: Guid.NewGuid().ToString("N"), expectedStage: finished.Stage));
                Check(!platform.Disabled, "A stale recovery generation must be rejected before stopping the service.");
                await Reject(() => coordinator.RecoverAsync(program, data, UpgradeRecoveryAction.ResumeConfirmed, timeout,
                    expectedTransactionId: finished.Id, expectedStage: "Staged"));
                Check(!platform.Disabled, "A stale recovery stage must be rejected before stopping the service.");
                var resumed = await coordinator.RecoverAsync(program, data, UpgradeRecoveryAction.ResumeConfirmed, timeout,
                    expectedTransactionId: finished.Id, expectedStage: finished.Stage);
                Check(resumed.Stage == "Committed", "Confirmed generation resumes.");
                var older = finished with { Id=Guid.NewGuid().ToString("N"), UpdatedUtc=finished.UpdatedUtc.AddDays(-3) };
                var olderPath = UpgradeFiles.Paths(program,older).Previous;
                var olderHash = Package(olderPath,"2.0.4","old");
                older = older with { PreviousReleaseHash=olderHash };
                var archive = Path.Combine(data,"maintenance",older.Id+".json");
                UpgradeFiles.WriteNewJson(archive,older);
                InstallationMaintenance.RememberWorker(program,older);
                Task<MaintenanceResult> Maintain(int days) => new InstallationMaintenance(program,
                    Path.Combine(dir,"ledger"),true,_=>"identity",DateTimeOffset.UtcNow.AddDays(days),default)
                    .WorkerAsync(data,()=>Task.CompletedTask);
                try
                {
                    await new InstallationMaintenance(program,Path.Combine(dir,"ledger"),true,_=>"identity",
                        DateTimeOffset.UtcNow,default,s=> { if(s=="Quarantined") throw new Exception("隔离后中断"); })
                        .WorkerAsync(data,()=>Task.CompletedTask);
                    throw new Exception("未经过整目录隔离");
                }
                catch (Exception e) when (e.Message=="隔离后中断") { }
                Check(!Directory.Exists(olderPath) && Directory.Exists(layout.Previous),"维护只能隔离早于当前回滚代次的已提交程序。");
                File.Delete(archive);
                Check((await Maintain(0)).RemovedBytes==0,"归档缺失时不回收隔离程序。");
                UpgradeFiles.WriteNewJson(archive,older);
                Check((await Maintain(0)).RemovedBytes>0 && (await Maintain(0)).RemovedBytes==0 &&
                    !Directory.Exists(Path.GetDirectoryName(olderPath)) && File.Exists(archive) &&
                    File.Exists(Path.Combine(Path.GetDirectoryName(layout.Previous)!,"terminal.json")) &&
                    UpgradeFiles.Hash(Path.Combine(layout.Previous,"release.json"))==oldHash,
                    "完整隔离版本证据恢复后立即回收一次，当前上代保持完整。");
                foreach (int? oldLayout in new int?[]{null,1})
                {
                    var historical = older with {Id=Guid.NewGuid().ToString("N"),ProgramLayout=oldLayout};
                    var path = UpgradeFiles.Paths(program,historical).Previous;
                    historical = historical with {PreviousReleaseHash=Package(path,"2.0.4","old")};
                    var receipt = Path.Combine(data,"maintenance",historical.Id+".json");
                    UpgradeFiles.WriteNewJson(receipt,historical);
                    File.WriteAllText(Path.Combine(path,"unexpected.txt"),"unknown");
                    Check((await Maintain(5)).IsolatedBytes==0 && Directory.Exists(path),"旧 Worker 额外文件不得移走");
                    File.Delete(Path.Combine(path,"unexpected.txt"));
                    Check((await Maintain(5)).RemovedBytes>0 && !Directory.Exists(path) &&
                        (await Maintain(5)).RemovedBytes==0 && Directory.Exists(layout.Previous),
                        "两种历史 Worker 布局均应通过归档和发行清单核对后同轮回收");
                }
                var rollback = older with {Id=Guid.NewGuid().ToString("N"), Stage="RolledBack",NewFactsPossible=false,
                    CandidateVersion="2.0.4"};
                var failed = UpgradeFiles.Paths(program,rollback).Failed;
                rollback = rollback with {CandidateReleaseHash=Package(failed,"2.0.4","old")};
                UpgradeFiles.WriteNewJson(Path.Combine(data,"maintenance",rollback.Id+".json"),rollback);
                Check((await Maintain(8)).IsolatedBytes>0 && !Directory.Exists(failed) &&
                    (await Maintain(8)).RemovedBytes==0 && (await Maintain(10)).RemovedBytes>0 && Directory.Exists(layout.Previous),
                    "Maintenance 中仅回收已归档回滚的候选程序");
                Console.WriteLine("PASS 历史 Worker 两种布局、额外文件保护及 Maintenance 回滚版本。");
            }
            else
            {
                await Reject(() => coordinator.UpgradeAsync(candidate, newHash, program, data, timeout));
                var stopped = await store.ReadAsync() ?? throw new Exception("No journal");
                Check(stopped.Stage == "NeedsManualRepair" && platform.Disabled, "Fault must leave a disabled service and repair journal.");
                coordinator = new UpgradeCoordinator(platform, new WorkerPackageVerifier());
                platform.FailHealth = false;
                if (fault is "HealthFailure" or "CandidateHealthy")
                {
                    Check(stopped.NewFactsPossible, "Worker write boundary must survive failure.");
                    await Reject(() => coordinator.RecoverAsync(program, data, UpgradeRecoveryAction.RestorePrevious, timeout));
                    var finished = await coordinator.RecoverAsync(program, data, UpgradeRecoveryAction.RetryCandidate, timeout);
                    Check(finished.Stage == "Committed", "Retry candidate must commit.");
                }
                else if (fault == "LiveChanged")
                {
                    var live = Path.Combine(data, "scheduler-config.db");
                    File.AppendAllText(live, "-new-fact");
                    await Reject(() => coordinator.RecoverAsync(program, data, UpgradeRecoveryAction.RestorePrevious, timeout));
                    Check(File.ReadAllText(live).EndsWith("-new-fact"), "Changed database must be preserved after denied rollback.");
                    Check(UpgradeFiles.Hash(Path.Combine(program, "release.json")) == oldHash, "Denied rollback must not switch generations.");
                    passed++;
                    continue;
                }
                else if (fault == "PreviousMoved")
                {
                    var finished = await coordinator.RecoverAsync(program, data, UpgradeRecoveryAction.RetryCandidate, timeout);
                    Check(finished.Stage == "Committed", "Interrupted switch can retry.");
                }
                else
                {
                    var finished = await coordinator.RecoverAsync(program, data, UpgradeRecoveryAction.RestorePrevious, timeout);
                    Check(finished.Stage == "RolledBack", "Pre-fact program rollback must succeed.");
                    Check(UpgradeFiles.Hash(Path.Combine(program, "release.json")) == oldHash, "Old release restored.");
                    if (fault == "StageWriteFailure")
                        Check(File.Exists(Path.Combine(UpgradeFiles.Paths(program, finished).Stage, "partial-copy.txt")),
                            "Failed stage write evidence must survive rollback.");
                }
            }
            Check(File.ReadAllText(Path.Combine(data, "scheduler-config.db")) == "scheduler-config.db", "Live database never overwritten.");
            Check(File.ReadAllText(Path.Combine(data, "service-key.dpapi")) == "service-key.dpapi", "Key retained.");
            var r = await store.ReadAsync() ?? throw new Exception("No record");
            var snapshot = UpgradeFiles.VerifySnapshot(data, r, default);
            Check(snapshot.ContainsKey("scheduler-config.db-wal") && snapshot.ContainsKey("scheduler-config.db-shm"), "WAL/SHM retained.");
            File.AppendAllText(Path.Combine(data, "maintenance", r.Id, "snapshot", "scheduler-config.db"), "bad");
            try { UpgradeFiles.VerifySnapshot(data, r, default); throw new Exception("Tampered snapshot accepted"); }
            catch (InvalidDataException) { }
            passed++;
        }
        foreach (var boundary in new[] { "Prepared", "Stopped", "BackupCopied", "BackedUp", "Staged", "PreviousMoved", "CandidateMoved", "Switched", "CandidateHealthy", "Committed" })
        {
            var dir = Path.Combine(root, "crash-" + Guid.NewGuid().ToString("N"));
            var program = Path.Combine(dir, "Background");
            var data = Path.Combine(dir, "data");
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "scheduler-config.db"), "db");
            File.WriteAllText(Path.Combine(data, "service-key.dpapi"), "key");
            Package(program, "2.0.4", "old");
            Package(Path.Combine(dir, "candidate"), "2.0.5", "new");
            var host = Environment.ProcessPath ?? throw new Exception("Missing test process path");
            var start = new ProcessStartInfo(host) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(UpgradeExecutionChecks).Assembly.Location);
            start.ArgumentList.Add("--crash-child");
            start.ArgumentList.Add(dir);
            start.ArgumentList.Add(boundary);
            using var process = Process.Start(start) ?? throw new Exception("Cannot start crash fixture.");
            using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try { await process.WaitForExitAsync(watchdog.Token); }
            catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
            Check(process.ExitCode == 77, "Child did not reach crash checkpoint: " + boundary);
            var journal = new WorkerUpgradeJournalStore(data);
            var record = await journal.ReadAsync() ?? throw new Exception("Missing crash journal.");
            Check(record.Stage != "NeedsManualRepair", "Abrupt exit must bypass exception recovery.");
            var coordinator = new UpgradeCoordinator(new FakePlatform(journal), new WorkerPackageVerifier());
            var action = boundary == "Committed" ? UpgradeRecoveryAction.ResumeConfirmed :
                boundary is "PreviousMoved" or "CandidateMoved" or "Switched" or "CandidateHealthy"
                    ? UpgradeRecoveryAction.RetryCandidate : UpgradeRecoveryAction.RestorePrevious;
            var recovered = await coordinator.RecoverAsync(program, data, action, TimeSpan.FromMinutes(5));
            Check(recovered.Stage == (action == UpgradeRecoveryAction.RestorePrevious ? "RolledBack" : "Committed"),
                "Recovery failed after abrupt process exit: " + boundary);
            Check(File.ReadAllText(Path.Combine(data, "scheduler-config.db")) == "db", "Crash recovery changed live DB.");
            passed++;
        }
        // Stop the recovery process at both directory-rename boundaries, then resume the same
        // transaction from disk rather than trusting state held by the previous process.
        foreach (var boundary in new[] { "RollbackCandidateMoved", "RollbackPreviousMoved" })
        {
            var dir = Path.Combine(root, "rollback-crash-" + Guid.NewGuid().ToString("N"));
            var program = Path.Combine(dir, "Background");
            var data = Path.Combine(dir, "data");
            var candidate = Path.Combine(dir, "candidate");
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "scheduler-config.db"), "db");
            File.WriteAllText(Path.Combine(data, "service-key.dpapi"), "key");
            var oldHash = Package(program, "2.0.4", "old");
            var newHash = Package(candidate, "2.0.5", "new");
            var journal = new WorkerUpgradeJournalStore(data);
            var platform = new FakePlatform(journal);
            var timeout = TimeSpan.FromMinutes(5);
            var coordinator = new UpgradeCoordinator(platform, new WorkerPackageVerifier(),
                name => { if (name == "CandidateMoved") throw new IOException("Interrupted upgrade fixture."); });
            await Reject(() => coordinator.UpgradeAsync(candidate, newHash, program, data, timeout));
            var interrupted = await journal.ReadAsync() ?? throw new Exception("Missing upgrade journal.");
            Check(interrupted.Stage == "NeedsManualRepair" && !interrupted.NewFactsPossible, "Rollback fixture must precede data opening.");
            var host = Environment.ProcessPath ?? throw new Exception("Missing test process path");
            var start = new ProcessStartInfo(host) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(UpgradeExecutionChecks).Assembly.Location);
            start.ArgumentList.Add("--rollback-crash-child");
            start.ArgumentList.Add(dir);
            start.ArgumentList.Add(boundary);
            using var process = Process.Start(start) ?? throw new Exception("Cannot start rollback crash fixture.");
            using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try { await process.WaitForExitAsync(watchdog.Token); }
            catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
            Check(process.ExitCode == 78, "Child did not reach rollback crash checkpoint: " + boundary);
            var rollingBack = await journal.ReadAsync() ?? throw new Exception("Missing rollback journal.");
            Check(rollingBack.Id == interrupted.Id && rollingBack.Stage == "RollingBack" && !rollingBack.NewFactsPossible,
                "Interrupted recovery must retain original transaction and rollback stage.");
            coordinator = new UpgradeCoordinator(new FakePlatform(journal), new WorkerPackageVerifier());
            var restored = await coordinator.RecoverAsync(program, data, UpgradeRecoveryAction.RestorePrevious, timeout,
                expectedTransactionId: rollingBack.Id, expectedStage: rollingBack.Stage);
            var paths = UpgradeFiles.Paths(program, restored);
            Check(restored.Stage == "RolledBack" && restored.Id == interrupted.Id &&
                UpgradeFiles.Hash(Path.Combine(program, "release.json")) == oldHash &&
                UpgradeFiles.Hash(Path.Combine(paths.Failed, "release.json")) == newHash &&
                File.ReadAllText(Path.Combine(data, "scheduler-config.db")) == "db" &&
                File.ReadAllText(Path.Combine(data, "service-key.dpapi")) == "key",
                "Repeated rollback must preserve candidate evidence, active old program, database and key.");
            passed++;
        }
        return passed;
    }

    internal static async Task RunRollbackCrashChildAsync(string dir, string boundary)
    {
        var program = Path.Combine(dir, "Background");
        var data = Path.Combine(dir, "data");
        var journal = new WorkerUpgradeJournalStore(data);
        var coordinator = new UpgradeCoordinator(new FakePlatform(journal), new WorkerPackageVerifier(),
            name => { if (name == boundary) Environment.Exit(78); });
        await coordinator.RecoverAsync(program, data, UpgradeRecoveryAction.RestorePrevious, TimeSpan.FromMinutes(5));
        throw new Exception("Rollback crash checkpoint not reached.");
    }

    internal static async Task RunCrashChildAsync(string dir, string boundary)
    {
        var program = Path.Combine(dir, "Background");
        var data = Path.Combine(dir, "data");
        var candidate = Path.Combine(dir, "candidate");
        var coordinator = new UpgradeCoordinator(new FakePlatform(new WorkerUpgradeJournalStore(data)), new WorkerPackageVerifier(),
            name => { if (name == boundary) Environment.Exit(77); });
        await coordinator.UpgradeAsync(candidate, UpgradeFiles.Hash(Path.Combine(candidate, "release.json")), program, data,
            TimeSpan.FromMinutes(5));
        throw new Exception("Crash checkpoint not reached.");
    }

    private static async Task<int> CheckDamagedJournalAsync(string root)
    {
        var dir = Path.Combine(root, "journal-" + Guid.NewGuid().ToString("N"));
        var program = Path.Combine(dir, "Background");
        var data = Path.Combine(dir, "data");
        var store = new WorkerUpgradeJournalStore(data);
        var platform = new FakePlatform(store);
        var coordinator = new UpgradeCoordinator(platform, new WorkerPackageVerifier());
        var current = new WorkerUpgradeRecord(1, Guid.NewGuid().ToString("N"), new string('A', 64),
            Package(program, "2.0.5", "candidate"), "2.0.4", "2.0.5", "NeedsManualRepair", true, DateTimeOffset.UtcNow,
            new string('B', 64));
        await store.WriteAsync(current);
        var path = Path.Combine(data, "maintenance", "upgrade.json");
        var original = await File.ReadAllTextAsync(path);
        var timeout = TimeSpan.FromMinutes(5);
        Check(await coordinator.RecoverAsync(program, data, UpgradeRecoveryAction.Status, timeout) == current,
            "状态查询未读取有效的待修复日志。");
        const string boundary = "\"NewFactsPossible\":true,";
        var cases = new[] { original.Replace(boundary, ""), original.Replace(boundary, boundary + "\"NewFactsPossible\":false,"),
            original[..^1], "" };
        foreach (var damaged in cases)
        {
            Check(damaged != original, "未生成日志异常样本。");
            await File.WriteAllTextAsync(path, damaged);
            try
            {
                await coordinator.RecoverAsync(program, data, UpgradeRecoveryAction.RestorePrevious, timeout);
                throw new Exception("日志损坏时仍允许回退。");
            }
            catch (Exception error) when (error is InvalidDataException or JsonException) { }
            try
            {
                await new LegacyUpgradeJournalReader().ReadAsync(data);
                throw new Exception("旧版状态查询不应接受损坏的写入边界。");
            }
            catch (Exception error) when (error is InvalidDataException or JsonException) { }
            Check(platform.PauseCalls == 0 && platform.StopCalls == 0 && platform.StartCalls == 0 &&
                await File.ReadAllTextAsync(path) == damaged, "写入边界不明时不得暂停清理、停服或改写日志。");
        }
        await File.WriteAllTextAsync(path, original);
        Check(await store.ReadAsync() == current, "恢复有效日志后记录不一致。");
        return cases.Length;
    }

    private static async Task Reject(Func<Task<WorkerUpgradeRecord>> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException) { return; }
        throw new Exception("Expected operation to fail.");
    }

    private static string Package(string root, string version, string content, bool development = false)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "CRS.Worker.Service.exe"), content);
        File.WriteAllText(Path.Combine(root, "trusted-background-plugins.json"), "[]");
        var files = UpgradeFiles.Inventory(root, false);
        File.WriteAllText(Path.Combine(root, "release.json"), JsonSerializer.Serialize(new
        {
            format = 1, product = "CRS.Worker.Service", version, development, maintenanceFormat = 1,
            programLayoutProtocol = 1,
            upgradeFromVersions = new[] { "2.0.4" }, files
        }));
        return UpgradeFiles.Hash(Path.Combine(root, "release.json"));
    }
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    internal sealed class FakePlatform(WorkerUpgradeJournalStore journal) : IUpgradePlatform
    {
        public bool SupportsAutomaticRestore { get; init; }
        public int StopCalls { get; private set; }
        public int StartCalls { get; private set; }
        public bool Disabled { get; private set; }
        public bool FailHealth { get; set; }
        public bool FailStageWrite { get; set; }
        public Task ValidateRegistrationAsync(string program, bool requireAutomatic, CancellationToken ct) => Task.CompletedTask;
        public Action? OnPauseCleanup { get; set; }
        public int PauseCalls { get; private set; }
        public Task PauseCleanupAsync(string program, CancellationToken ct) { PauseCalls++; OnPauseCleanup?.Invoke(); return Task.CompletedTask; }
        public Task DisableAndStopAsync(CancellationToken ct) { StopCalls++; Disabled = true; return Task.CompletedTask; }
        public Task StageAsync(PackageVerificationResult package, string stage, string active, CancellationToken ct)
        {
            Directory.CreateDirectory(stage);
            if (FailStageWrite)
            {
                File.WriteAllText(Path.Combine(stage, "partial-copy.txt"), "simulated write failure");
                throw new IOException("Simulated staging disk write failure.");
            }
            foreach (var file in package.VerifiedFiles.Append("release.json"))
            {
                var target = Path.Combine(stage, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(package.PackageDirectory, file), target);
            }
            return Task.CompletedTask;
        }
        public Action? OnStart { get; init; }
        public async Task EnableStartAndWaitHealthyAsync(string program, TimeSpan timeout, CancellationToken ct)
        {
            StartCalls++;
            OnStart?.Invoke();
            Disabled = false;
            var r = await journal.ReadAsync(ct) ?? throw new Exception("Missing record.");
            if (r.Stage != "Switched") return;
            await journal.WriteAsync(r with { Stage = "Starting", NewFactsPossible = true }, ct);
            if (FailHealth) throw new IOException("Injected Worker health failure.");
            await journal.WriteAsync(r with { Stage = "Healthy", NewFactsPossible = true }, ct);
        }
    }
}
