using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Abstractions;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Transactions;

if (args.Length == 3 && args[0] == "--crash-child")
{
    await UpgradeExecutionChecks.RunCrashChildAsync(args[1], args[2]);
    return;
}

if (args.Length == 3 && args[0] == "--rollback-crash-child")
{
    await UpgradeExecutionChecks.RunRollbackCrashChildAsync(args[1], args[2]);
    return;
}
if (args is ["--cache-crash-child", var testId])
{
    await RecoveryCacheChecks.CrashBeforeCommitAsync(Guid.ParseExact(testId, "N"));
    return;
}
if (args.Length == 2 && args[0] == "--lease-crash-child")
{
    using var lease = OwnedStagingDirectory.Create(args[1]);
    File.WriteAllText(Path.Combine(lease.Path, "partial.zip"), "incomplete download");
    File.WriteAllText(Path.Combine(args[1], "ready"), lease.Path);
    await Task.Delay(Timeout.Infinite);
    return;
}

var root = Path.Combine(Path.GetTempPath(), "CRS-Installer-Tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var passed = 0;
try
{
    if (args is ["--xueqiu-upgrade", ..])
    {
        if (args.Length != 7) throw new ArgumentException("Expected three package directory and digest pairs.");
        await XueqiuUpgradeChecks.RunAsync(root, args[1], args[2], args[3], args[4], args[5], args[6]);
        return;
    }
    if (args is ["--directory-audit-checks"])
    {
        await InstallationDirectoryAuditChecks.RunAsync(root);
        await InstallationMaintenanceChecks.RunAsync(root);
        return;
    }
    if (args is ["--upgrade-preflight-checks"])
    {
        await UpgradeExecutionChecks.RunPreflightAsync(root);
        return;
    }
    if (args is ["--release-catalog-checks"])
    {
        await ReleaseCatalogChecks.RunAsync();
        return;
    }
    if (args is ["--installer-activity-checks"])
    {
        await InstallerActivityChecks.RunAsync(root);
        return;
    }
    if (args is ["--recovery-cache-checks"])
    {
        await RecoveryCacheChecks.RunAsync(root);
        return;
    }
    if (args is ["--plugin-bundle-checks"])
    {
        Console.WriteLine($"PASS {await ReleasePolicyChecks.RunAsync(root)} Worker release and plugin checks.");
        return;
    }
    if (args is ["--installation-lock-checks"])
    {
        var lockPath = Path.Combine(root, "maintenance.lock");
        using var owner = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var lines = new List<string>();
        using var progress = new InstallationProgress(line => { lock (lines) lines.Add(line); });
        var attempt = InstallationLock.AcquireAsync(lockPath, progress, TimeSpan.FromSeconds(5));
        Assert(!attempt.IsCompleted, "A second installer must wait for the exclusive lock.");
        owner.Dispose();
        using (await attempt) { }
        Assert(lines.Any(x => x.StartsWith("CRS_PROGRESS_V1|WaitingForInstallationLock|")), "No real lock-wait progress.");
        using var holder = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        try { using var unexpected = await InstallationLock.AcquireAsync(lockPath, timeout: TimeSpan.FromSeconds(5), cancellationToken: cancellation.Token); throw new Exception("Cancellation bypassed lock."); }
        catch (OperationCanceledException) { }
        try { using var unexpected = await InstallationLock.AcquireAsync(lockPath, timeout: TimeSpan.FromMilliseconds(300)); throw new Exception("Timeout bypassed lock."); }
        catch (InstallationLockBusyException error) { Assert(error.Message.Contains(lockPath), "Missing contested lock path."); }
        Assert(File.Exists(lockPath), "Lock file must never be removed.");
        Console.WriteLine("PASS shared installation lock contention, release, cancellation and timeout.");
        return;
    }
    if (args is ["--repair-checks"])
    {
        await TestWorkerRepairAsync();
        await TestRepairDownloadAsync();
        Console.WriteLine($"PASS: {passed} Worker repair checks.");
        return;
    }
    if (args is ["--progress-checks"])
    {
        TestProgressProtocol();
        await TestFirstInstallCommitsAsync();
        await TestFailedFirstInstallPreservesDataAsync();
        passed += await UpgradeExecutionChecks.RunAsync(root);
        Console.WriteLine($"PASS: {passed} installation progress and transaction checks.");
        return;
    }
    if (args is ["--legacy-baseline-checks"])
    {
        passed = await UpgradeExecutionChecks.RunLegacyBaselineAsync(root);
        Console.WriteLine($"PASS: {passed} legacy Worker baseline migration checks.");
        return;
    }
    await TestSharedPackageIntegrityContractAsync();
    TestTemporaryPackageLeaseLifecycle();
    TestAbandonedStagingCleanup();
    await TestKilledDownloadLeaseAsync();
    await VerifyValidPackageAsync();
    await RejectTamperedFileAsync();
    await RejectUnindexedFileAsync();
    await ReadLegacyJournalAsync();
    await RejectUntrustedManifestDigestAsync();
    await RejectTraversalPathAsync();
    await VerifyArchiveBoundariesAsync();
    await RejectPackageSymlinkAsync();
    await RejectUnsafeJournalStateAsync();
    await TestFirstInstallCommitsAsync();
    TestProgressProtocol();
    await TestFailedFirstInstallPreservesDataAsync();
    await TestWorkerRepairAsync();
    await TestRepairDownloadAsync();
    await TestFirstInstallResumePartialCopyAsync();
    await TestFirstInstallRepeatedCopyFailureAsync();
    await TestFirstInstallUnavailableDiagnosticLogAsync();
    await TestUpgradeJournalWorkerCompatibilityAsync();
    await TestSharedProductTransactionJournalsAsync();
    await TestUnifiedInstallationDiagnosticsAsync();
    await InstallationDirectoryAuditChecks.RunAsync(root);
    await InstallationMaintenanceChecks.RunAsync(root);
    TestRecoveryPolicyBlocksNewFactsRollback();
    TestRecoveryPolicyRequiresMatchingSnapshot();
    await TestUpgradeStateMachineMarksIrreversibleBoundaryAsync();
    await TestUpgradeStateMachineAllowsOnlyPreFactRollbackAsync();
    passed += await UpgradeExecutionChecks.RunPreflightAsync(root);
    passed += await RecoveryCacheChecks.RunAsync(root);
    passed += await InstallerActivityChecks.RunAsync(root);
    passed += await ReleaseCatalogChecks.RunAsync();
    passed += await UpgradeExecutionChecks.RunAsync(root);
    passed += await ReleasePolicyChecks.RunAsync(root);
    Console.WriteLine($"PASS: {passed} installer verification checks.");
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { }
}

async Task TestUnifiedInstallationDiagnosticsAsync()
{
    var workerData = Path.Combine(root, "diagnostics-worker");
    var desktopRoot = Path.Combine(root, "diagnostics-desktop");
    var workerMaintenance = Path.Combine(workerData, "maintenance");
    var desktopMaintenance = Path.Combine(desktopRoot, "maintenance");
    Directory.CreateDirectory(workerMaintenance);
    Directory.CreateDirectory(desktopMaintenance);

    var now = DateTimeOffset.UtcNow;
    var workerInstall = new InstallationJournalEntry(1, Guid.NewGuid(), "CRS.Worker.Service",
        "2.0.4", "2.0.5", new string('A', 64), new string('B', 64),
        InstallationStage.NeedsManualRepair, false, now, now, "HealthCheckFailed");
    await File.WriteAllTextAsync(Path.Combine(workerMaintenance, "installation.json"),
        JsonSerializer.Serialize(workerInstall, new JsonSerializerOptions
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        }));

    var workerUpgrade = new WorkerUpgradeRecord(1, Guid.NewGuid().ToString("N"),
        new string('C', 64), new string('D', 64), "2.0.4", "2.0.5",
        "Prepared", false, now);
    await File.WriteAllTextAsync(Path.Combine(workerMaintenance, "upgrade.json"),
        JsonSerializer.Serialize(workerUpgrade));

    var desktopInstall = new InstallationJournalEntry(1, Guid.NewGuid(), "CRS.Desktop.Wpf",
        "1.0.8", "1.0.9", new string('E', 64), new string('F', 64),
        InstallationStage.Staged, false, now, now);
    await File.WriteAllTextAsync(Path.Combine(desktopMaintenance, "desktop-installation.json"),
        JsonSerializer.Serialize(desktopInstall, new JsonSerializerOptions
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        }));

    var log = new[]
    {
        JsonSerializer.Serialize(new { TimestampUtc = now, Level = "Error", Event = "DesktopInstallFailed",
            TransactionId = desktopInstall.TransactionId }),
        JsonSerializer.Serialize(new { TimestampUtc = now, Level = "Information", Event = "DownloadStarted",
            TransactionId = desktopInstall.TransactionId })
    };
    await File.WriteAllLinesAsync(Path.Combine(workerMaintenance, "installer.jsonl"), log);

    var report = await new InstallationDiagnosticsReader().ReadAsync(workerData, desktopRoot);
    Assert(report.Transactions.Count == 3, "diagnostics should aggregate Worker installation, Worker upgrade and Desktop journals");
    Assert(report.HasUnresolvedTransactions, "diagnostics should identify unresolved transactions");
    Assert(report.Transactions.Any(x => x.Product == "CRS.Worker.Service" &&
        x.Stage == "Prepared" && x.AvailableActions.Contains("RestorePrevious")),
        "pre-fact Worker upgrade should expose safe recovery choices");
    Assert(report.Transactions.Any(x => x.Source == "Worker/Plugin" &&
        x.AvailableActions.Contains("FirstInstallManualRepair") && !x.AvailableActions.Contains("RestorePrevious")),
        "an unresolved first install must not direct users to upgrade rollback");
    Assert(report.Transactions.Any(x => x.Product == "CRS.Desktop.Wpf" &&
        x.AvailableActions.Contains("DesktopRecover")),
        "Desktop recovery should direct users to the matching installer");
    Assert(report.Errors.Count == 1 && report.Errors[0].Event == "DesktopInstallFailed",
        "diagnostics should return error events but omit normal information events");

    var reader = new InstallationDiagnosticsReader();
    var upgradeJournal = new WorkerUpgradeJournalStore(workerData);
    foreach (var (stage, newFacts, backup, retry, restore) in new[]
    {
        ("Prepared", false, false, false, true),
        ("NeedsManualRepair", false, true, true, true),
        ("NeedsManualRepair", true, true, true, false),
        ("NeedsManualRepair", true, false, false, false),
        ("RollingBack", false, true, false, true),
        ("BackedUp", false, false, false, false)
    })
    {
        var repair = workerUpgrade with
        {
            Stage = stage, NewFactsPossible = newFacts, BackupManifestHash = backup ? new string('A', 64) : null
        };
        await upgradeJournal.WriteAsync(repair);
        var currentReport = await reader.ReadAsync(workerData, desktopRoot);
        var actions = currentReport.Transactions.Single(x => x.Source == "Worker").AvailableActions;
        Assert(actions.Contains("RetryCandidate") == retry && actions.Contains("RestorePrevious") == restore &&
            actions.Contains("Status"), $"incorrect recovery actions for {stage}/{newFacts}/{backup}");
    }
    await upgradeJournal.WriteAsync(workerUpgrade with
    {
        Stage = "NeedsManualRepair", CandidateVersion = workerUpgrade.PreviousVersion, BackupManifestHash = new string('A', 64)
    });
    var unknownPlugin = await reader.ReadAsync(workerData, desktopRoot);
    Assert(unknownPlugin.Transactions.Single(x => x.Source == "Worker").AvailableActions.SequenceEqual(new[] { "Status" }),
        "legacy same-version transaction without plugin scope must remain read-only");

    await upgradeJournal.WriteAsync(workerUpgrade);
    var logPath = Path.Combine(workerMaintenance, "installer.jsonl");
    await File.WriteAllTextAsync(logPath, new string('x', 1024 * 1024 + 500) + "\n" + log[0] + "\n{");
    var originalLog = HashFile(logPath);
    var bounded = await reader.ReadAsync(workerData, desktopRoot);
    Assert(bounded.Transactions.Count == 3 && bounded.Errors.Count == 1 &&
        bounded.Errors[0].Event == "DesktopInstallFailed" && bounded.LogWarnings.Count == 2 &&
        HashFile(logPath) == originalLog,
        "large or partially appended diagnostic logs must not block transactions or be modified");
    var desktopJournalPath = Path.Combine(desktopMaintenance, "desktop-installation.json");
    var originalJournal = await File.ReadAllTextAsync(desktopJournalPath);
    await File.WriteAllTextAsync(desktopJournalPath, originalJournal.Replace(new string('F', 64), "invalid"));
    try
    {
        await reader.ReadAsync(workerData, desktopRoot);
        throw new Exception("Invalid journal digest accepted by diagnostics.");
    }
    catch (InvalidDataException) { }
    await File.WriteAllTextAsync(desktopJournalPath, originalJournal);
    var maintenance = Directory.CreateDirectory(Path.Combine(root, "Maintenance")).FullName;
    var snapshot = new MaintenanceResult(now, [
        new("one", "Quarantined", "已隔离", 10), new("two", "Purged", "已回收", 20),
        new("three", "Review", "待核验"), new("four", "Blocked", "占用")]);
    await File.WriteAllTextAsync(Path.Combine(maintenance, "Desktop-maintenance.json"), JsonSerializer.Serialize(snapshot));
    var other = Path.Combine(maintenance, "Background-maintenance.json");
    foreach (var invalid in new[] { "{", """{"At":"2026-12-01T00:00:00Z","Items":[null]}""", new string(' ', 1024 * 1024) })
    {
        await File.WriteAllTextAsync(other, invalid);
        var summary = await reader.ReadAsync(workerData, desktopRoot);
        Assert(summary.Maintenance.Single() == new InstallationMaintenanceSummary("Desktop", now, 10, 20, 2, "待核验") &&
            summary.LogWarnings.Contains("Background 维护摘要不可用。") && summary.Transactions.Count == 3,
            "损坏或超限的维护摘要不得影响其它产品或恢复事务");
    }
    passed++;
}

async Task VerifyArchiveBoundariesAsync()
{
    foreach (var (name, entries) in new[]
    {
        ("正常", new[] { "Runner/fixture.dll" }),
        ("越界", new[] { "../escaped.txt" }),
        ("重名", new[] { "Runner/fixture.dll", "runner/FIXTURE.dll" }),
        ("设备名", new[] { "CON.txt" }),
        ("末尾点", new[] { "runner./fixture.dll" })
    })
    {
        var archive = Path.Combine(root, $"{name}.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            foreach (var entry in entries)
            {
                await using var output = zip.CreateEntry(entry).Open();
                await output.WriteAsync("fixture"u8.ToArray());
            }

        var target = Path.Combine(root, name);
        try
        {
            await WorkerArchive.ExtractAsync(archive, HashFile(archive), target);
            Assert(name == "正常" && File.Exists(Path.Combine(target, entries[0])), $"压缩包路径应被拒绝：{name}");
        }
        catch (InvalidDataException) when (name != "正常") { }
        Assert(!File.Exists(Path.Combine(root, "escaped.txt")), "解包不能写入目标目录之外。");
        passed++;
    }
}



void TestAbandonedStagingCleanup()
{
    var owner = Path.Combine(root, "staging-leases");
    Directory.CreateDirectory(owner);
    using var live = OwnedStagingDirectory.Create(owner);
    File.WriteAllText(Path.Combine(live.Path, "live.zip"), "live");
    var abandoned = Path.Combine(owner, "lease-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(abandoned);
    File.WriteAllText(Path.Combine(abandoned, ".crs-lease"), "CRS disposable package staging v1");
    File.WriteAllText(Path.Combine(abandoned, "partial.zip"), "partial");
    var unknown = Path.Combine(owner, "lease-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(unknown);
    File.WriteAllText(Path.Combine(unknown, "unknown.zip"), "unknown");
    Assert(OwnedStagingDirectory.CleanupAbandoned(owner, DateTimeOffset.UtcNow) == 0,
        "fresh staging leases should not be scavenged");
    Assert(OwnedStagingDirectory.CleanupAbandoned(owner, DateTimeOffset.UtcNow.AddDays(8)) == 1,
        "old unlocked marked leases should be scavenged exactly once");
    Assert(!Directory.Exists(abandoned) && Directory.Exists(live.Path) && Directory.Exists(unknown),
        "active and unrecognized staging directories should survive scavenging");
}

async Task TestKilledDownloadLeaseAsync()
{
    var owner = Path.Combine(root, "terminated-download");
    Directory.CreateDirectory(owner);
    var host = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test host.");
    var start = new ProcessStartInfo(host) { UseShellExecute = false };
    if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(FakeFirstInstallPlatform).Assembly.Location);
    start.ArgumentList.Add("--lease-crash-child");
    start.ArgumentList.Add(owner);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start download fixture.");
    using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    string? leaseDirectory = null;
    var ready = Path.Combine(owner, "ready");
    try
    {
        while (!File.Exists(ready))
        {
            if (process.HasExited) throw new InvalidOperationException("Download child exited before acquiring lease.");
            await Task.Delay(25, watchdog.Token);
        }
        // The child may still be closing the ready file. Locate the actual marked lease instead.
        leaseDirectory = Directory.EnumerateDirectories(owner, "lease-*").Single();
        Assert(File.Exists(Path.Combine(leaseDirectory, "partial.zip")), "child must have written the partial download");
        Assert(OwnedStagingDirectory.CleanupAbandoned(owner, DateTimeOffset.UtcNow.AddDays(8)) == 0,
            "active download in another process must not be cleared even when old");
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(watchdog.Token);
        Assert(Directory.Exists(leaseDirectory), "forced termination must bypass ordinary disposal");
        Assert(OwnedStagingDirectory.CleanupAbandoned(owner, DateTimeOffset.UtcNow) == 0,
            "recent abandoned download should be retained");
        Assert(OwnedStagingDirectory.CleanupAbandoned(owner, DateTimeOffset.UtcNow.AddDays(8)) == 1 &&
            !Directory.Exists(leaseDirectory) && File.Exists(ready),
            "expired abandoned download should be cleaned without touching unrelated files");
    }
    finally
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
    }
    passed++;
}

void TestTemporaryPackageLeaseLifecycle()
{
    var lease = TemporaryPackageLease.Create("CRS-Test", ".zip");
    var path = lease.Path;
    File.WriteAllText(path, "temporary package");
    Assert(File.Exists(path), "temporary lease path should be writable by the downloader");
    lease.Dispose();
    lease.Dispose();
    Assert(!Directory.Exists(Path.GetDirectoryName(path)), "temporary lease directory should also be removed");
    Assert(!File.Exists(path), "temporary lease should delete its owned package exactly once");
    passed++;
}

async Task TestSharedPackageIntegrityContractAsync()
{
    var verifier = new Sha256PackageIntegrityVerifier();
    var bytes = "CRS package fixture"u8.ToArray();
    var expected = Convert.ToHexString(SHA256.HashData(bytes));
    await using var valid = new MemoryStream(bytes);
    valid.Position = 3;
    var result = verifier.Verify(valid, expected, 1024);
    Assert(result.IsValid && result.Length == bytes.Length, "shared verifier should accept matching package bytes");
    Assert(valid.Position == 3, "shared verifier should preserve the caller stream position");

    await using var tampered = new MemoryStream("tampered"u8.ToArray());
    Assert(!verifier.Verify(tampered, expected, 1024).IsValid, "shared verifier should reject mismatched bytes");
    await using var oversized = new MemoryStream(new byte[32]);
    Assert(!verifier.Verify(oversized, expected, 16).IsValid, "shared verifier should enforce the caller-specific size limit");
    var emptyHash = Convert.ToHexString(SHA256.HashData(Array.Empty<byte>()));
    await using var empty = new MemoryStream();
    Assert(!verifier.Verify(empty, emptyHash, 1024).IsValid, "empty archives must be rejected");
    Assert(verifier.Verify(empty, emptyHash, 1024, allowEmpty: true).IsValid, "indexed empty files must remain valid");
    Assert((await verifier.VerifyAsync(valid, expected, 1024)).IsValid && valid.Position == 3,
        "async verification must preserve stream position");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    try
    {
        await verifier.VerifyAsync(valid, expected, 1024, cancelled.Token);
        throw new InvalidOperationException("cancelled verification should throw");
    }
    catch (OperationCanceledException) { }
    passed++;
}

async Task VerifyValidPackageAsync()
{
    var package = await CreatePackageAsync();
    var hash = HashFile(Path.Combine(package, "release.json"));
    var result = await new WorkerPackageVerifier().VerifyAsync(package, hash);
    Assert(result.IsValid, "valid package should pass");
    Assert(result.VerifiedFiles.Count == 2, "both indexed files should be verified");
    passed++;
}

async Task RejectTamperedFileAsync()
{
    var package = await CreatePackageAsync();
    await File.AppendAllTextAsync(Path.Combine(package, "CRS.Worker.Service.exe"), "tampered");
    var result = await new WorkerPackageVerifier().VerifyAsync(package, HashFile(Path.Combine(package, "release.json")));
    Assert(!result.IsValid && result.Errors.Any(x => x.Contains("hash", StringComparison.OrdinalIgnoreCase)),
        "tampered package file should be rejected");
    passed++;
}

async Task RejectUnindexedFileAsync()
{
    var package = await CreatePackageAsync();
    await File.WriteAllTextAsync(Path.Combine(package, "unexpected.txt"), "not in manifest");
    var result = await new WorkerPackageVerifier().VerifyAsync(package, HashFile(Path.Combine(package, "release.json")));
    Assert(!result.IsValid && result.Errors.Any(x => x.Contains("unindexed", StringComparison.OrdinalIgnoreCase)),
        "unindexed package file should be rejected");
    passed++;
}

async Task ReadLegacyJournalAsync()
{
    var data = Path.Combine(root, "data");
    var maintenance = Path.Combine(data, "maintenance");
    Directory.CreateDirectory(maintenance);
    var journal = new
    {
        Format = 1,
        Id = Guid.NewGuid().ToString("N"),
        PreviousReleaseHash = new string('A', 64),
        CandidateReleaseHash = new string('B', 64),
        PreviousVersion = "2.0.4",
        CandidateVersion = "2.0.5",
        Stage = "Prepared",
        NewFactsPossible = false,
        UpdatedUtc = DateTimeOffset.UtcNow.ToString("O"),
        BackupManifestHash = (string?)null
    };
    await File.WriteAllTextAsync(Path.Combine(maintenance, "upgrade.json"), JsonSerializer.Serialize(journal));
    var result = await new LegacyUpgradeJournalReader().ReadAsync(data);
    Assert(result?.Stage == "Prepared" && !result.NewFactsPossible, "legacy PowerShell journal should be readable");
    passed++;
}


async Task RejectUntrustedManifestDigestAsync()
{
    var package = await CreatePackageAsync();
    var result = await new WorkerPackageVerifier().VerifyAsync(package, new string('0', 64));
    Assert(!result.IsValid && result.Errors.Any(x => x.Contains("trusted digest", StringComparison.OrdinalIgnoreCase)),
        "manifest with an untrusted digest should be rejected");
    passed++;
}

async Task RejectTraversalPathAsync()
{
    var package = await CreatePackageAsync();
    var manifestPath = Path.Combine(package, "release.json");
    var json = await File.ReadAllTextAsync(manifestPath);
    json = json.Replace("\"files\":{", "\"files\":{\"../outside.txt\":\"" + new string('A', 64) + "\",");
    await File.WriteAllTextAsync(manifestPath, json);
    var result = await new WorkerPackageVerifier().VerifyAsync(package, HashFile(manifestPath));
    Assert(!result.IsValid && result.Errors.Any(x => x.Contains("path", StringComparison.OrdinalIgnoreCase)),
        "path traversal in manifest should be rejected");
    passed++;
}

async Task RejectPackageSymlinkAsync()
{
    var package = await CreatePackageAsync();
    var outside = Path.Combine(root, "outside.txt");
    await File.WriteAllTextAsync(outside, "outside package");
    File.CreateSymbolicLink(Path.Combine(package, "linked.txt"), outside);
    var result = await new WorkerPackageVerifier().VerifyAsync(package, HashFile(Path.Combine(package, "release.json")));
    Assert(!result.IsValid && result.Errors.Any(x => x.Contains("symbolic links", StringComparison.OrdinalIgnoreCase)),
        "symbolic links in package should be rejected");
    passed++;
}

async Task RejectUnsafeJournalStateAsync()
{
    var data = Path.Combine(root, "unsafe-data");
    var maintenance = Path.Combine(data, "maintenance");
    Directory.CreateDirectory(maintenance);
    var journal = new
    {
        Format = 1,
        Id = Guid.NewGuid().ToString("N"),
        PreviousReleaseHash = new string('A', 64),
        CandidateReleaseHash = new string('B', 64),
        PreviousVersion = "2.0.4",
        CandidateVersion = "2.0.5",
        Stage = "Committed",
        NewFactsPossible = false,
        UpdatedUtc = DateTimeOffset.UtcNow.ToString("O"),
        BackupManifestHash = new string('C', 64)
    };
    await File.WriteAllTextAsync(Path.Combine(maintenance, "upgrade.json"), JsonSerializer.Serialize(journal));
    var rejected = false;
    try { _ = await new LegacyUpgradeJournalReader().ReadAsync(data); }
    catch (InvalidDataException) { rejected = true; }
    Assert(rejected, "Committed journal without NewFactsPossible must be rejected");
    passed++;
}


async Task TestRepairDownloadAsync()
{
    var package = await CreatePackageAsync();
    var digest = HashFile(Path.Combine(package, "release.json"));
    var zip = Path.Combine(root, "repair-download-fixture.zip");
    ZipFile.CreateFromDirectory(package, zip);
    var bytes = await File.ReadAllBytesAsync(zip);
    foreach (var scenario in new[] { "Exact", "Fallback", "WrongManifest", "Unavailable", "ConfirmedVersion", "WrongPublishedChecksum" })
    {
        var staging = Directory.CreateDirectory(Path.Combine(root, "repair-download-" + scenario)).FullName;
        var requested = new List<string>();
        using var client = new HttpClient(new TestRepairDownloadHandler(uri =>
        {
            requested.Add(uri.AbsoluteUri);
            if (uri.AbsolutePath.EndsWith("SHA256SUMS.txt"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(
                    (scenario == "WrongPublishedChecksum" ? new string('0', 64) : HashFile(zip)) + "  CRS.Worker.Service-win-x64-unsigned.zip\n") };
            if (scenario == "Unavailable" || scenario == "Fallback" && uri.AbsolutePath.EndsWith("-unsigned.zip"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        PackageVerificationResult? result = null;
        try { result = scenario is "ConfirmedVersion" or "WrongPublishedChecksum"
            ? await WorkerRepairPackageSource.DownloadAdministratorConfirmedAsync(client, "2.0.5", staging)
            : await WorkerRepairPackageSource.DownloadAsync(client, "2.0.5",
                scenario == "WrongManifest" ? new string('F', 64) : digest, staging); }
        catch (InvalidOperationException) when (scenario is "WrongManifest" or "Unavailable" or "WrongPublishedChecksum") { }
        Assert((result is { IsValid: true }) == (scenario is "Exact" or "Fallback" or "ConfirmedVersion"),
            "Repair download must use the exact confirmed manifest.");
        Assert(requested.Count == (scenario == "Exact" ? 1 : 2) &&
            requested.All(x => x.StartsWith("https://github.com/sword0880/CRSTool/releases/download/worker-v2.0.5/")),
            "Only the recorded release assets may be fetched.");
        Console.WriteLine("PASS Worker repair download: " + scenario);
        passed++;
    }
}
async Task TestWorkerRepairAsync()
{
    foreach (var fault in new[] { "Missing", "Damaged", "MissingService", "MissingProgramAndService", "WrongDigest", "DifferentRelease", "ColdHold",
        "UnresolvedUpgrade", "WrongService", "InterruptedCopy", "NoConfirmedRelease", "UpgradeBaseline",
        "MissingJournalDamaged", "MissingJournalService", "MissingJournalDifferentRelease", "MissingJournalDamagedManifest", "EmptyInstallDirectory",
        "ConfirmedOriginalVersion", "ConfirmedOriginalMissingService", "DisasterRecovery", "DisasterProbeFailed" })
    {
        var package = await CreatePackageAsync();
        var digest = HashFile(Path.Combine(package, "release.json"));
        var program = Path.Combine(root, "repair-program-" + fault);
        var data = Path.Combine(root, "repair-data-" + fault);
        var journal = new JsonInstallationJournal(data);
        var platform = new FakeFirstInstallPlatform();
        var events = new List<string>();
        using var progress = new InstallationProgress(events.Add);
        var coordinator = new FirstInstallCoordinator(new WorkerPackageVerifier(), journal, platform,
            new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl")), progress);
        var original = await coordinator.InstallAsync(package, digest, program, data);
        var db = Path.Combine(data, "scheduler-config.db");
        var key = Path.Combine(data, "service-key.dpapi");
        File.WriteAllText(db, "database evidence");
        File.WriteAllText(key, "key evidence");
        var databaseDigestBeforeFault = HashFile(db);
        var keyDigestBeforeFault = HashFile(key);
        // Rename the test fixture rather than deleting any installation directory.
        if (fault == "MissingJournalDamagedManifest")
            File.WriteAllText(Path.Combine(program, "release.json"), "damaged");
        else if (fault is "Damaged" or "MissingJournalDamaged" or "MissingJournalDifferentRelease")
            File.WriteAllText(Path.Combine(program, "CRS.Worker.Service.exe"), "damaged");
        else if (fault is "MissingService" or "MissingJournalService")
            platform.ForgetRegistration();
        else
            Directory.Move(program, program + "-deleted-fixture");
        if (fault is "MissingProgramAndService" or "ConfirmedOriginalMissingService") platform.ForgetRegistration();
        if (fault == "ColdHold") File.WriteAllText(Path.Combine(data, "maintenance", "cold-recovery.json"), "{}");
        if (fault == "WrongService") platform.FailRegistrationValidation = true;
        if (fault == "NoConfirmedRelease" || fault.StartsWith("MissingJournal", StringComparison.Ordinal) || fault.StartsWith("ConfirmedOriginal", StringComparison.Ordinal) || fault.StartsWith("Disaster", StringComparison.Ordinal))
            File.Delete(Path.Combine(data, "maintenance", "installation.json"));
        if (fault == "EmptyInstallDirectory")
        {
            // Simulate a setup that left an empty program directory before any user data existed.
            Directory.Move(data, data + "-unused-fixture");
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(program);
            platform.ForgetRegistration();
        }
        if (fault is "UnresolvedUpgrade" or "UpgradeBaseline")
        {
            var upgrade = new WorkerUpgradeRecord(1, Guid.NewGuid().ToString("N"), new string('A', 64), digest,
                "2.0.4", "2.0.5", fault == "UpgradeBaseline" ? "Committed" : "Prepared",
                fault == "UpgradeBaseline", DateTimeOffset.UtcNow, fault == "UpgradeBaseline" ? new string('B',64) : null);
            await new WorkerUpgradeJournalStore(data).WriteAsync(upgrade);
        }
        if (fault == "InterruptedCopy") platform.FailCopy = true;
        var state = InstallationStateDetector.Classify(platform.Registered, InstallationStateDetector.PathExists(program),
            (await new WorkerPackageVerifier().VerifyAsync(program, digest)).IsValid, false, true);
        Assert(state == InstalledProgramState.RepairRequired, "Damaged installation must be classified as repair.");
        if (fault == "MissingProgramAndService")
        {
            Assert(!Directory.Exists(program) && !platform.Registered,
                "combined-loss fixture must independently prove both the Worker program directory and SCM registration are absent");
            Assert(HashFile(db) == databaseDigestBeforeFault && HashFile(key) == keyDigestBeforeFault,
                "combined-loss repair must begin with the original database and machine key intact");
        }
        if (fault is "WrongDigest" or "DifferentRelease" or "ColdHold" or "UnresolvedUpgrade" or "WrongService" or "NoConfirmedRelease" or "InterruptedCopy" or "MissingJournalDifferentRelease" or "MissingJournalDamagedManifest")
        {
            var rejected = false;
            var suppliedDigest = digest;
            if (fault is "DifferentRelease" or "MissingJournalDifferentRelease")
            {
                var manifest = Path.Combine(package, "release.json");
                File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("2.0.5", "2.0.6"));
                suppliedDigest = HashFile(manifest);
                Assert((await new WorkerPackageVerifier().VerifyAsync(package, suppliedDigest)).IsValid, "Different release must itself be valid.");
            }
            try { await coordinator.RepairAsync(package, fault == "WrongDigest" ? new string('0',64) : suppliedDigest, program, data); }
            catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException) { rejected = true; }
            Assert(rejected, "Repair should reject or preserve failed transaction: " + fault);
            var current = await journal.ReadAsync(default);
            if (fault == "InterruptedCopy")
            {
                Assert(current is { IsRepair: true, Stage: InstallationStage.NeedsManualRepair } && platform.StoppedAndDisabled,
                    "Interrupted repair must retain a retryable journal and quiesce the service.");
                platform.FailCopy = false;
                current = await coordinator.RecoverAsync(program, data, current!.TransactionId, current.Stage, package, digest);
                Assert(current.Stage == InstallationStage.Committed, "Repair restart must converge.");
            }
            else
                Assert(!platform.RecoveredExisting && (fault == "NoConfirmedRelease" || fault.StartsWith("MissingJournal", StringComparison.Ordinal) ? current is null : current == original),
                    "Rejected repair must not mutate service or install journal.");
        }
        else if (fault == "DisasterProbeFailed")
        {
            platform.FailRetainedDataProbe = true;
            try { await coordinator.RepairAsync(package, digest, program, data, disasterRecovery: true); throw new Exception("Probe failure was ignored."); }
            catch (InvalidDataException) { }
            var failed = await journal.ReadAsync(default);
            Assert(failed is { IsDisasterRecovery: true, NewFactsPossible: false, Stage: InstallationStage.NeedsManualRepair } &&
                platform.StoppedAndDisabled && platform.RetainedDataProbed, "Failed preflight must preserve backup and block live startup.");
            platform.FailRetainedDataProbe = false;
            var recovered = await coordinator.RecoverAsync(program, data, failed!.TransactionId, failed.Stage, package, digest);
            Assert(recovered.Stage == InstallationStage.Committed, "Disaster recovery retry must converge.");
        }
        else
        {
            var explicitRecovery = fault.StartsWith("ConfirmedOriginal", StringComparison.Ordinal);
            var disasterRecovery = fault == "DisasterRecovery";
            var repaired = await coordinator.RepairAsync(package, digest, program, data, administratorConfirmedOriginalRelease: explicitRecovery, disasterRecovery: disasterRecovery);
            Assert(repaired.IsRepair && repaired.Stage == InstallationStage.Committed && repaired.TransactionId != original.TransactionId,
                "Repair must create and commit a new transaction.");
            Assert(platform.Registered && platform.HealthChecked &&
                (await new WorkerPackageVerifier().VerifyAsync(program, digest)).IsValid, "Repair must restore verified program and service.");
            if (fault == "Damaged")
                Assert(Directory.EnumerateDirectories(UpgradeFiles.TransactionProgramRoot(program, repaired.TransactionId),
                    "incomplete-*").Any(), "Damaged program evidence must be preserved.");
            Assert(events.Any(x => x.Contains("|RepairingInstallation|")), "Repair progress missing.");
            if (explicitRecovery || disasterRecovery)
            {
                Assert(repaired.RepairBackupManifestSha256 is { Length: 64 }, "Explicit recovery must record its verified backup.");
                var backup = Path.Combine(data, "maintenance", repaired.TransactionId.ToString("N"), "snapshot");
                Assert(File.ReadAllText(Path.Combine(backup, "scheduler-config.db")) == "database evidence" &&
                    File.ReadAllText(Path.Combine(backup, "service-key.dpapi")) == "key evidence", "Explicit recovery backup is incomplete.");
            }
            if (disasterRecovery)
                Assert(repaired.IsDisasterRecovery && repaired.PreviousVersion == "" && repaired.PreviousManifestSha256 == "" &&
                    platform.RetainedDataProbed, "Disaster recovery must not claim a known prior version or skip preflight.");
        }
        if (fault != "EmptyInstallDirectory")
        {
            Assert(File.ReadAllText(db) == "database evidence" && File.ReadAllText(key) == "key evidence", "Repair modified user data.");
            if (fault == "MissingProgramAndService")
                Assert(HashFile(db) == databaseDigestBeforeFault && HashFile(key) == keyDigestBeforeFault,
                    "combined program-directory and SCM loss repair must preserve exact database and machine-key bytes");
        }
        Console.WriteLine("PASS Worker repair: " + fault);
        passed++;
    }
}
async Task TestFirstInstallCommitsAsync()
{
    var package = await CreatePackageAsync();
    var manifestHash = HashFile(Path.Combine(package, "release.json"));
    var data = Path.Combine(root, "first-install-success-data");
    var program = Path.Combine(root, "first-install-success-program");
    var journal = new JsonInstallationJournal(data);
    var platform = new FakeFirstInstallPlatform();
    var events = new List<string>();
    using var progress = new InstallationProgress(events.Add);
    var coordinator = new FirstInstallCoordinator(new WorkerPackageVerifier(), journal, platform,
        new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl")), progress);
    var result = await coordinator.InstallAsync(package, manifestHash, program, data);
    var persisted = await journal.ReadAsync(CancellationToken.None);
    Assert(result.Stage == InstallationStage.Committed && persisted?.Stage == InstallationStage.Committed,
        "successful first install should durably commit");
    Assert(platform.Registered && platform.Started && platform.SecurityApplied && platform.HealthChecked,
        "successful first install should register, secure, start and health-check service");
    Assert(events.Select(line => line.Split('|')[1]).SequenceEqual(new[] {
        "Verifying", "Versions", "Staging", "VerifyingPayload", "Registering", "StartingService", "CheckingHealth", "Finalizing" }),
        "first install reports actual stages in order");
    passed++;
}

void TestProgressProtocol()
{
    var events = new List<string>();
    using var reporter = new InstallationProgress(events.Add);
    reporter.Report(InstallationProgressStage.Checking);
    reporter.Report(InstallationProgressStage.Failed);
    reporter.Report(InstallationProgressStage.Completed);
    Assert(events.Count == 2 && events[0].StartsWith("CRS_PROGRESS_V1|Checking|") &&
        events[1].StartsWith("CRS_PROGRESS_V1|Failed|") &&
        events.All(line => long.TryParse(line.Split('|')[2], out var seconds) && seconds >= 0),
        "progress is versioned, contains elapsed time and cannot overwrite a terminal failure");
    using var broken = new InstallationProgress(_ => throw new IOException("closed progress pipe"));
    broken.Report(InstallationProgressStage.Staging);
    string[] arguments = ["status"];
    Assert(InstallationProgress.Extract(ref arguments) is null && arguments.SequenceEqual(new[] { "status" }),
        "legacy command output must remain unchanged");
    passed++;
}

async Task TestFailedFirstInstallPreservesDataAsync()
{
    var package = await CreatePackageAsync();
    var manifestHash = HashFile(Path.Combine(package, "release.json"));
    var data = Path.Combine(root, "first-install-failure-data");
    var program = Path.Combine(root, "first-install-failure-program");
    Directory.CreateDirectory(data);
    var database = Path.Combine(data, "scheduler-config.db");
    await File.WriteAllTextAsync(database, "existing-database-fixture");
    var journal = new JsonInstallationJournal(data);
    var platform = new FakeFirstInstallPlatform { FailHealth = true };
    var coordinator = new FirstInstallCoordinator(new WorkerPackageVerifier(), journal, platform,
        new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl")));
    var failed = false;
    try { await coordinator.InstallAsync(package, manifestHash, program, data); }
    catch (TimeoutException) { failed = true; }
    var persisted = await journal.ReadAsync(CancellationToken.None);
    Assert(failed && persisted?.Stage == InstallationStage.NeedsManualRepair,
        "health failure should leave a durable manual-repair journal");
    Assert(File.Exists(database) && await File.ReadAllTextAsync(database) == "existing-database-fixture",
        "failed install must preserve existing data files");
    Assert(platform.StoppedAndDisabled && Directory.Exists(program) && persisted!.NewFactsPossible,
        "failed install must quiesce service, retain evidence and preserve the data-write boundary");
    var failure = persisted!;
    platform.FailHealth = false;
    await RejectFirstRecoveryAsync(() => coordinator.RecoverAsync(program, data, Guid.NewGuid(), failure.Stage));
    await RejectFirstRecoveryAsync(() => coordinator.RecoverAsync(program, data, failure.TransactionId, InstallationStage.Staged));
    Assert(!platform.RecoveredExisting, "stale selections must not mutate the service");
    platform.FailRegistrationValidation = true;
    await RejectFirstRecoveryAsync(() => coordinator.RecoverAsync(program, data, failure.TransactionId, failure.Stage));
    Assert(!platform.RecoveredExisting, "unexpected service registration must not be stopped or changed");
    platform.FailRegistrationValidation = false;
    var hold = Path.Combine(data, "maintenance", "cold-recovery.json");
    await File.WriteAllTextAsync(hold, "{}");
    await RejectFirstRecoveryAsync(() => coordinator.RecoverAsync(program, data, failure.TransactionId, failure.Stage));
    File.Delete(hold);
    var binary = Path.Combine(program, "CRS.Worker.Service.exe");
    var originalBinary = await File.ReadAllTextAsync(binary);
    await File.WriteAllTextAsync(binary, "tampered");
    await RejectFirstRecoveryAsync(() => coordinator.RecoverAsync(program, data, failure.TransactionId, failure.Stage));
    Assert(!platform.RecoveredExisting, "tampered payload must not trigger service mutation");
    await File.WriteAllTextAsync(binary, originalBinary);
    var resumed = await coordinator.RecoverAsync(program, data, failure.TransactionId, failure.Stage);
    Assert(resumed.Stage == InstallationStage.Committed && resumed.TransactionId == failure.TransactionId &&
        resumed.NewFactsPossible && resumed.FailureCode is null && platform.RecoveredExisting &&
        await File.ReadAllTextAsync(database) == "existing-database-fixture",
        "same-generation first-install recovery must commit without touching data");
    passed++;
}

async Task TestFirstInstallResumePartialCopyAsync()
{
    var package = await CreatePackageAsync();
    var digest = HashFile(Path.Combine(package, "release.json"));
    var data = Path.Combine(root, "first-install-partial-data");
    var program = Path.Combine(root, "first-install-partial-program");
    Directory.CreateDirectory(data);
    Directory.CreateDirectory(program);
    var db = Path.Combine(data, "scheduler-config.db");
    await File.WriteAllTextAsync(db, "retain");
    await File.WriteAllTextAsync(Path.Combine(program, "partial.txt"), "evidence");
    var journal = new JsonInstallationJournal(data);
    var now = DateTimeOffset.UtcNow;
    var record = new InstallationJournalEntry(1, Guid.NewGuid(), "CRS.Worker.Service", "", "2.0.5",
        "", digest, InstallationStage.Prepared, false, now, now);
    await journal.WriteAsync(record, default);
    var diagnostics = await new InstallationDiagnosticsReader().ReadAsync(data, Path.Combine(root, "first-install-empty-desktop"));
    Assert(diagnostics.Transactions.Single().AvailableActions.Contains("FirstInstallResume") &&
        !diagnostics.Transactions.Single().AvailableActions.Contains("RestorePrevious"),
        "real first-install journal should expose only the first-install recovery action");
    var platform = new FakeFirstInstallPlatform();
    var coordinator = new FirstInstallCoordinator(new WorkerPackageVerifier(), journal, platform,
        new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl")));
    await RejectFirstRecoveryAsync(() => coordinator.RecoverAsync(program, data, record.TransactionId, record.Stage));
    await RejectFirstRecoveryAsync(() => coordinator.RecoverAsync(program, data, record.TransactionId, record.Stage, package, new string('A', 64)));
    Assert(!platform.Registered && File.Exists(Path.Combine(program, "partial.txt")), "invalid or absent source cannot change partial copy");
    var resumed = await coordinator.RecoverAsync(program, data, record.TransactionId, record.Stage, package, digest);
    var evidence = UpgradeFiles.TransactionProgramRoot(program, record.TransactionId);
    Assert(resumed.Stage == InstallationStage.Committed && resumed.TransactionId == record.TransactionId &&
        Directory.EnumerateFiles(evidence, "partial.txt", SearchOption.AllDirectories).Count() == 1 &&
        await File.ReadAllTextAsync(db) == "retain", "trusted setup must preserve partial program evidence and data");
    passed++;
}

async Task TestFirstInstallRepeatedCopyFailureAsync()
{
    var package = await CreatePackageAsync();
    var digest = HashFile(Path.Combine(package, "release.json"));
    var data = Path.Combine(root, "repeated-copy-data");
    var program = Path.Combine(root, "repeated-copy-program");
    Directory.CreateDirectory(data);
    var database = Path.Combine(data, "scheduler-config.db");
    File.WriteAllText(database, "retain");
    var journal = new JsonInstallationJournal(data);
    var platform = new FakeFirstInstallPlatform { FailCopy = true };
    var coordinator = new FirstInstallCoordinator(new WorkerPackageVerifier(), journal, platform,
        new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl")));
    try { await coordinator.InstallAsync(package, digest, program, data); throw new Exception("Copy fault was ignored."); }
    catch (IOException) { }
    var first = await journal.ReadAsync(default) ?? throw new Exception("Missing failed first-install journal.");
    Assert(first.Stage == InstallationStage.NeedsManualRepair && !first.NewFactsPossible && !platform.Registered,
        "partial copy must fail before registration and preserve a repair journal");
    try
    {
        await coordinator.RecoverAsync(program, data, first.TransactionId, first.Stage, package, digest);
        throw new Exception("Repeated copy fault was ignored.");
    }
    catch (IOException) { }
    var second = await journal.ReadAsync(default) ?? throw new Exception("Missing retry journal.");
    Assert(second.TransactionId == first.TransactionId && second.Stage == InstallationStage.NeedsManualRepair &&
        !second.NewFactsPossible && !platform.Registered, "recovery failure must retain original identity and pre-write state");
    platform.FailCopy = false;
    var completed = await coordinator.RecoverAsync(program, data, second.TransactionId, second.Stage, package, digest);
    Assert(completed.Stage == InstallationStage.Committed && completed.TransactionId == first.TransactionId &&
        Directory.EnumerateFiles(UpgradeFiles.TransactionProgramRoot(program, first.TransactionId),
            "partial-copy.txt", SearchOption.AllDirectories).Count() == 2 &&
        File.ReadAllText(database) == "retain", "repeated recovery must keep both partial generations and the database");
    passed++;
}

async Task TestFirstInstallUnavailableDiagnosticLogAsync()
{
    var package = await CreatePackageAsync();
    var digest = HashFile(Path.Combine(package, "release.json"));
    var data = Path.Combine(root, "unavailable-log-data");
    var program = Path.Combine(root, "unavailable-log-program");
    Directory.CreateDirectory(data);
    var blocked = Path.Combine(data, "blocked-log-directory");
    File.WriteAllText(blocked, "not a directory");
    var journal = new JsonInstallationJournal(data);
    var platform = new FakeFirstInstallPlatform { FailHealth = true };
    var coordinator = new FirstInstallCoordinator(new WorkerPackageVerifier(), journal, platform,
        new InstallerLog(Path.Combine(blocked, "installer.jsonl")));
    try { await coordinator.InstallAsync(package, digest, program, data); throw new Exception("Health fault was ignored."); }
    catch (TimeoutException) { }
    var failed = await journal.ReadAsync(default) ?? throw new Exception("Missing journal despite unavailable log.");
    Assert(failed.Stage == InstallationStage.NeedsManualRepair && failed.NewFactsPossible && platform.StoppedAndDisabled,
        "unavailable diagnostics must not conceal the original failure or erase the data-write boundary");
    platform.FailHealth = false;
    var completed = await coordinator.RecoverAsync(program, data, failed.TransactionId, failed.Stage);
    Assert(completed.Stage == InstallationStage.Committed && completed.TransactionId == failed.TransactionId &&
        (await journal.ReadAsync(default))?.Stage == InstallationStage.Committed,
        "diagnostic-log write failure must not prevent a verified recovery from committing");
    passed++;
}

static async Task RejectFirstRecoveryAsync(Func<Task<InstallationJournalEntry>> recover)
{
    try { await recover(); }
    catch (Exception error) when (error is InvalidOperationException or InvalidDataException) { return; }
    throw new InvalidOperationException("Unsafe first-install recovery was accepted.");
}


async Task TestSharedProductTransactionJournalsAsync()
{
    foreach (var (product, journalName) in new[]
    {
        ("CRS.Desktop.Wpf", "desktop-installation.json"),
        ("CRS.Plugin.crs.xueqiu-watch", "plugin-crs.xueqiu-watch.json")
    })
    {
        var data = Path.Combine(root, product.Replace('.', '-'));
        var journal = new JsonInstallationJournal(data, journalName);
        var logPath = Path.Combine(data, "maintenance", "installer.jsonl");
        var log = new InstallerLog(logPath);
        var now = DateTimeOffset.UtcNow;
        var record = new InstallationJournalEntry(1, Guid.NewGuid(), product,
            "1.0.0", "1.0.1", new string('A', 64), new string('B', 64),
            InstallationStage.Prepared, false, now, now);
        await journal.WriteAsync(record, default);
        record = record with { Stage = InstallationStage.Staged, UpdatedAt = DateTimeOffset.UtcNow };
        await journal.WriteAsync(record, default);
        await log.WriteAsync("Information", "CandidateStaged", record.TransactionId,
            new Dictionary<string, object?> { ["product"] = product, ["stage"] = record.Stage.ToString() });
        record = record with { Stage = InstallationStage.Switched, UpdatedAt = DateTimeOffset.UtcNow };
        await journal.WriteAsync(record, default);
        record = record with { Stage = InstallationStage.Healthy, UpdatedAt = DateTimeOffset.UtcNow };
        await journal.WriteAsync(record, default);
        record = record with { Stage = InstallationStage.Committed, UpdatedAt = DateTimeOffset.UtcNow };
        await journal.WriteAsync(record, default);
        Assert(await journal.ReadAsync(default) == record,
            $"{product} should use the shared durable transaction journal through commit.");
        Assert((await File.ReadAllTextAsync(logPath)).Contains("CandidateStaged", StringComparison.Ordinal),
            $"{product} should emit structured installer lifecycle logs.");
        passed++;
    }
}

async Task TestUpgradeJournalWorkerCompatibilityAsync()
{
    var data = Path.Combine(root, "upgrade-journal");
    var store = new WorkerUpgradeJournalStore(data);
    var record = new WorkerUpgradeRecord(1, Guid.NewGuid().ToString("N"),
        new string('A', 64), new string('B', 64), "2.0.4", "2.0.5",
        "BackedUp", false, DateTimeOffset.UtcNow, new string('C', 64));
    await store.WriteAsync(record);
    var read = await store.ReadAsync();
    Assert(read == record, "C# upgrade journal should round-trip using Worker-compatible format 1");
    passed++;
}

void TestRecoveryPolicyBlocksNewFactsRollback()
{
    var record = new WorkerUpgradeRecord(1, Guid.NewGuid().ToString("N"),
        new string('A', 64), new string('B', 64), "2.0.4", "2.0.5",
        "Starting", true, DateTimeOffset.UtcNow, new string('C', 64));
    var evidence = new UpgradeRecoveryEvidence(new string('B', 64), true, true, true, true);
    var decision = UpgradeRecoveryPolicy.Evaluate(record, UpgradeRecoveryAction.RestorePrevious, evidence);
    Assert(!decision.Allowed && decision.Code == "NEW_FACTS_POSSIBLE",
        "recovery policy must never roll back after NewFactsPossible becomes true");
    passed++;
}

void TestRecoveryPolicyRequiresMatchingSnapshot()
{
    var record = new WorkerUpgradeRecord(1, Guid.NewGuid().ToString("N"),
        new string('A', 64), new string('B', 64), "2.0.4", "2.0.5",
        "Staged", false, DateTimeOffset.UtcNow, new string('C', 64));
    var evidence = new UpgradeRecoveryEvidence(new string('B', 64), true, true, true, false);
    var decision = UpgradeRecoveryPolicy.Evaluate(record, UpgradeRecoveryAction.RestorePrevious, evidence);
    Assert(!decision.Allowed && decision.Code == "LIVE_DATA_DIFFERS_FROM_BACKUP",
        "recovery policy must refuse rollback if live data differs from the verified snapshot");
    passed++;
}


async Task TestUpgradeStateMachineMarksIrreversibleBoundaryAsync()
{
    var data = Path.Combine(root, "upgrade-state-starting");
    var store = new WorkerUpgradeJournalStore(data);
    var machine = new WorkerUpgradeStateMachine(store);
    var record = NewUpgradeRecord("Prepared", false, new string('C', 64));
    await store.WriteAsync(record);
    record = await machine.AdvanceAsync(record, "BackedUp");
    record = await machine.AdvanceAsync(record, "Staged");
    record = await machine.AdvanceAsync(record, "Switched");
    record = await machine.AdvanceAsync(record, "Starting");
    Assert(record.NewFactsPossible && record.Stage == "Starting",
        "Starting must persist NewFactsPossible before Worker storage is opened");
    var rollbackBlocked = false;
    try { await machine.AdvanceAsync(record, "RollingBack"); }
    catch (InvalidOperationException) { rollbackBlocked = true; }
    Assert(rollbackBlocked, "state machine must prohibit rollback after the irreversible boundary");
    record = await machine.MarkHealthyAsync(record, new UpgradeHealthEvidence(true, true, false, false));
    record = await machine.AdvanceAsync(record, "Committed");
    Assert(record.Stage == "Committed" && (await store.ReadAsync())?.Stage == "Committed",
        "candidate can commit only after explicit health evidence");
    passed++;
}

async Task TestUpgradeStateMachineAllowsOnlyPreFactRollbackAsync()
{
    var data = Path.Combine(root, "upgrade-state-rollback");
    var store = new WorkerUpgradeJournalStore(data);
    var machine = new WorkerUpgradeStateMachine(store);
    var record = NewUpgradeRecord("Prepared", false, new string('C', 64));
    await store.WriteAsync(record);
    record = await machine.AdvanceAsync(record, "BackedUp");
    record = await machine.AdvanceAsync(record, "Staged");
    record = await machine.AdvanceAsync(record, "RollingBack");
    record = await machine.AdvanceAsync(record, "RolledBack");
    Assert(record.Stage == "RolledBack" && !record.NewFactsPossible,
        "rollback is permitted before NewFactsPossible and must end in RolledBack");
    passed++;
}

WorkerUpgradeRecord NewUpgradeRecord(string stage, bool newFactsPossible, string? backupHash) =>
    new(1, Guid.NewGuid().ToString("N"), new string('A', 64), new string('B', 64),
        "2.0.4", "2.0.5", stage, newFactsPossible, DateTimeOffset.UtcNow, backupHash);

async Task<string> CreatePackageAsync()
{
    var package = Path.Combine(root, Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(package);
    await File.WriteAllTextAsync(Path.Combine(package, "CRS.Worker.Service.exe"), "worker-binary-fixture");
    await File.WriteAllTextAsync(Path.Combine(package, "trusted-background-plugins.json"), "[]");
    var files = new Dictionary<string, string>
    {
        ["CRS.Worker.Service.exe"] = HashFile(Path.Combine(package, "CRS.Worker.Service.exe")),
        ["trusted-background-plugins.json"] = HashFile(Path.Combine(package, "trusted-background-plugins.json"))
    };
    var release = new
    {
        format = 1,
        product = "CRS.Worker.Service",
        version = "2.0.5",
        development = false,
        maintenanceFormat = 1,
        upgradeFromVersions = new[] { "2.0.4" },
        files
    };
    await File.WriteAllTextAsync(Path.Combine(package, "release.json"), JsonSerializer.Serialize(release));
    return package;
}

static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
}


sealed class FakeFirstInstallPlatform : IFirstInstallPlatform
{
    public bool Registered { get; private set; }
    public bool Started { get; private set; }
    public bool SecurityApplied { get; private set; }
    public bool HealthChecked { get; private set; }
    public bool StoppedAndDisabled { get; private set; }
    public bool FailHealth { get; set; }
    public bool FailCopy { get; set; }
    public bool FailRetainedDataProbe { get; set; }
    public bool RetainedDataProbed { get; private set; }

    public Task ValidateRetainedDataAsync(string dataDirectory, Guid transactionId, CancellationToken cancellationToken)
    {
        RetainedDataProbed = true;
        var probe = Path.Combine(dataDirectory, "maintenance", transactionId.ToString("N"), "probe", "scheduler-config.db");
        if (File.ReadAllText(probe) != "database evidence") throw new InvalidDataException("Probe must use verified clone.");
        File.WriteAllText(probe, "simulated candidate migration on clone");
        if (FailRetainedDataProbe) throw new InvalidDataException("Simulated incompatible retained database.");
        return Task.CompletedTask;
    }
    public bool FailRegistrationValidation { get; set; }
    public bool RecoveredExisting { get; private set; }
    public void ForgetRegistration() => Registered = false;

    public Task<IAsyncDisposable> AcquireMaintenanceLockAsync(string dataDirectory, CancellationToken cancellationToken) =>
        Task.FromResult<IAsyncDisposable>(new TestAsyncLock());

    public Task<bool> ServiceExistsAsync(CancellationToken cancellationToken) => Task.FromResult(Registered);
    public Task<bool> ProgramDirectoryExistsAsync(string programDirectory, CancellationToken cancellationToken) =>
        Task.FromResult(Directory.Exists(programDirectory));

    public Task PrepareDirectoriesAsync(string programDirectory, string dataDirectory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(programDirectory);
        Directory.CreateDirectory(dataDirectory);
        return Task.CompletedTask;
    }

    public async Task CopyVerifiedPackageAsync(PackageVerificationResult package, string destinationDirectory,
        CancellationToken cancellationToken)
    {
        if (FailCopy)
        {
            File.WriteAllText(Path.Combine(destinationDirectory, "partial-copy.txt"), "simulated write failure");
            throw new IOException("Simulated disk write failure during package copy.");
        }
        foreach (var relative in package.VerifiedFiles)
        {
            var source = Path.Combine(package.PackageDirectory, relative);
            var target = Path.Combine(destinationDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target);
        }
        File.Copy(Path.Combine(package.PackageDirectory, "release.json"), Path.Combine(destinationDirectory, "release.json"));
    }

    public Task ApplyDirectorySecurityAsync(string programDirectory, string dataDirectory, CancellationToken cancellationToken)
    {
        SecurityApplied = true;
        return Task.CompletedTask;
    }

    public Task RegisterServiceAsync(string executablePath, CancellationToken cancellationToken)
    {
        Registered = true;
        return Task.CompletedTask;
    }

    public Task VerifyServiceRegistrationAsync(string executablePath, CancellationToken cancellationToken, bool requireAutomatic = true)
    {
        if (FailRegistrationValidation) throw new InvalidOperationException("Unexpected service registration");
        return Task.CompletedTask;
    }

    public Task PrepareExistingServiceForRecoveryAsync(string executablePath, CancellationToken cancellationToken)
    {
        if (FailRegistrationValidation) throw new InvalidOperationException("Unexpected service registration");
        RecoveredExisting = true;
        return Task.CompletedTask;
    }

    public Task StartServiceAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Started = true;
        return Task.CompletedTask;
    }

    public Task WaitForHealthAsync(string executablePath, TimeSpan timeout, CancellationToken cancellationToken)
    {
        HealthChecked = true;
        if (FailHealth) throw new TimeoutException("fixture health failure");
        return Task.CompletedTask;
    }

    public Task StopAndDisableServiceAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        StoppedAndDisabled = true;
        return Task.CompletedTask;
    }

    private sealed class TestAsyncLock : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

sealed class TestRepairDownloadHandler(Func<Uri, HttpResponseMessage> response) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(response(request.RequestUri!));
    }
}
