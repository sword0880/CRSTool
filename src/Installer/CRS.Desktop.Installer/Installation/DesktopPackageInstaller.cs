using System.Diagnostics;
using System.Text.Json;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Principal;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;

namespace CRS.Installer.Windows.Installation;

/// <summary>按版本部署桌面程序并通过事务切换开始菜单快捷方式。</summary>
internal static partial class DesktopPackageInstaller
{
    private const long MaxArchiveBytes = 512L * 1024 * 1024;
    private const long MaxExpandedBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxEntries = 10_000;
    private const string ExecutableName = "CRS.Desktop.Wpf.exe";
    private static readonly TimeSpan InstallationLockTimeout = TimeSpan.FromSeconds(90);

    internal static void Install(string archivePath, string expectedSha256, string version, InstallationProgress? progress = null)
    {
        EnsureAdministrator();
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("小财牛桌面安装仅支持 Windows x64。");
        if (!IsVersion(version) || !IsSha256(expectedSha256))
            throw new ArgumentException("桌面安装版本或 SHA-256 参数无效。");

        EnsureDesktopRuntime();

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        if (string.IsNullOrWhiteSpace(programFiles) || string.IsNullOrWhiteSpace(programs))
            throw new InvalidOperationException("Windows 程序目录或公共开始菜单目录不可用。");

        var root = Path.GetFullPath(Path.Combine(programFiles, "CRS", "Desktop"));
        EnsureNotWindowsDirectory(root);
        InstallAt(archivePath, expectedSha256, version, root, programs, RegisterManager, progress: progress);
    }

    // The explicit paths and checkpoint are internal only. Production entry points always
    // supply the fixed machine directories; the linked acceptance fixture uses sandbox paths.
    internal static void InstallAt(string archivePath, string expectedSha256, string version,
        string root, string programs, Action<string>? registerManager = null, Action<string>? checkpoint = null,
        InstallationProgress? progress = null, TimeSpan? lockTimeout = null)
    {
        if (!IsVersion(version) || !IsSha256(expectedSha256))
            throw new ArgumentException("Invalid Desktop package identity.");
        archivePath = Path.GetFullPath(archivePath);
        var archiveInfo = new FileInfo(archivePath);
        if (!archiveInfo.Exists || archiveInfo.Length is <= 0 or > MaxArchiveBytes)
            throw new InvalidDataException("Desktop package is missing or exceeds size limits.");
        progress?.Report(InstallationProgressStage.Verifying);
        using var verifiedArchive = OpenVerifiedArchive(archivePath, expectedSha256);
        UpgradeFiles.RejectLinks(root);
        UpgradeFiles.RejectLinks(programs);
        Directory.CreateDirectory(root);
        EnsureDirectoryPathNotReparsePoint(root);
        var target = Path.Combine(root, version);
        var transactionId = Guid.NewGuid();
        var transaction = UpgradeFiles.TransactionProgramRoot(root, transactionId);
        var stage = UpgradeFiles.Child(transaction, "staged");
        var maintenance = Path.Combine(root, "maintenance");
        Directory.CreateDirectory(maintenance);
        EnsureDirectoryPathNotReparsePoint(maintenance);
        using var operation = AcquireInstallationLock(maintenance, lockTimeout, progress);
        registerManager?.Invoke(maintenance);
        var journal = new JsonInstallationJournal(root, "desktop-installation.json");
        var log = new InstallerLog(Path.Combine(maintenance, "installer.jsonl"));
        var existing = journal.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
        InstallationMaintenance.RememberDesktop(root, existing);
        // 升级入口运行时，旧版通常仍在前台。先绑定其启动状态，避免新事务覆盖当前日志。
        WindowsDirectoryMaintenance.CaptureDesktopStartup(root, existing, CancellationToken.None);
        if (existing is not null && existing.Stage is not (InstallationStage.Committed or InstallationStage.RolledBack))
        {
            if (existing.IsRepair && existing.CandidateVersion == version &&
                !UpgradeFiles.Equal(existing.CandidateManifestSha256, expectedSha256))
                throw new InvalidDataException("Desktop repair retry requires the original trusted archive.");
            progress?.Report(InstallationProgressStage.Recovering);
            existing = RecoverInterruptedInstall(existing, root, programs, journal, log, progress: progress);
        }
        progress?.ReportVersions(existing is { Stage: InstallationStage.Committed } &&
            Directory.Exists(Path.Combine(root, existing.CandidateVersion)) ? existing.CandidateVersion : null, version);

        // A repair rolled back before activation still binds the previously confirmed
        // generation to its archive. Never authorize replacing unknown directories.
        var isRepair = existing is not null && existing.CandidateVersion == version &&
            (existing.Stage == InstallationStage.Committed ||
             (existing.Stage == InstallationStage.RolledBack && existing.IsRepair));
        if (isRepair && !UpgradeFiles.Equal(existing!.CandidateManifestSha256, expectedSha256))
            throw new InvalidDataException("Desktop repair does not match the committed archive.");

        if (InstallationStateDetector.PathExists(target))
        {
            if (!isRepair || !Directory.Exists(target))
                throw new IOException($"桌面版本 {version} 已存在，但缺少匹配的已提交安装记录。为避免覆盖未知文件，已拒绝自动修复。");

            using var lease = OwnedStagingDirectory.Create(UpgradeFiles.Child(maintenance, "repair-leases"));
            var extracted = UpgradeFiles.Child(lease.Path, "files");
            Directory.CreateDirectory(extracted);
            progress?.Report(InstallationProgressStage.Staging);
            ExtractVerifiedArchive(verifiedArchive, extracted, progress);
            progress?.Report(InstallationProgressStage.VerifyingPayload);
            VerifyDesktopPayload(extracted, version);

            // Inventory rejects links and unsafe paths. Do not swallow those errors as corruption.
            if (existing!.Stage == InstallationStage.Committed &&
                UpgradeFiles.Same(UpgradeFiles.Inventory(extracted, live: false),
                                  UpgradeFiles.Inventory(target, live: false)))
            {
                progress?.Report(InstallationProgressStage.Registering);
                UpdateStartMenuShortcut(Path.Combine(target, ExecutableName), programs);
                if (TryShortcutPointsTo(Path.Combine(programs, "小财牛 (CRSTool).lnk"), Path.Combine(target, ExecutableName)) != true)
                    throw new InvalidOperationException("Desktop shortcut activation could not be verified.");
                progress?.Report(InstallationProgressStage.Finalizing);
                return;
            }
        }
        else if (TryShortcutPointsTo(Path.Combine(programs, "小财牛 (CRSTool).lnk"),
                     Path.Combine(target, ExecutableName)) == true)
        {
            // The entire Desktop root (including its journal) may have been deleted.
            // There is no existing payload to overwrite; repair the stale registration.
            isRepair = true;
        }

        var now = DateTimeOffset.UtcNow;
        var record = new InstallationJournalEntry(1, transactionId, "CRS.Desktop.Wpf",
            isRepair ? version : string.Empty, version, isRepair ? expectedSha256 : string.Empty,
            expectedSha256, InstallationStage.Prepared, false, now, now) { IsRepair = isRepair };
        WriteJournal(journal, log, record, "DesktopInstallPrepared");

        try
        {
            checkpoint?.Invoke("Prepared");
            progress?.Report(InstallationProgressStage.Staging);
            Directory.CreateDirectory(stage);
            ExtractVerifiedArchive(verifiedArchive, stage, progress);
            progress?.Report(InstallationProgressStage.VerifyingPayload);
            VerifyDesktopPayload(stage, version);
            var inventory = UpgradeFiles.Inventory(stage, live: false);
            UpgradeFiles.WriteNewJson(UpgradeFiles.Child(transaction, "payload.json"),
                new PayloadReceipt(1, record.TransactionId, record.CandidateVersion, record.CandidateManifestSha256, inventory));
            record = Advance(journal, log, record, InstallationStage.Staged, "DesktopPayloadVerified");
            checkpoint?.Invoke("Staged");
            progress?.Report(InstallationProgressStage.Activating);

            // Only after the receipt and Staged transaction are durable may repair
            // move the damaged generation. A crash at either move is recoverable.
            if (record.IsRepair)
                PreserveDamagedGeneration(root, record, target, progress, checkpoint);
            DirectoryActivation.Move(Path.GetDirectoryName(Path.GetFullPath(root))!, stage, target, progress);
            checkpoint?.Invoke("CandidateMoved");
            record = Advance(journal, log, record, InstallationStage.Switched, "DesktopVersionActivated");
            checkpoint?.Invoke("Switched");
            progress?.Report(InstallationProgressStage.Registering);
            UpdateStartMenuShortcut(Path.Combine(target, ExecutableName), programs, record.TransactionId, checkpoint);
            checkpoint?.Invoke("ShortcutSwitched");
            progress?.Report(InstallationProgressStage.CheckingHealth);
            if (TryShortcutPointsTo(Path.Combine(programs, "小财牛 (CRSTool).lnk"), Path.Combine(target, ExecutableName)) != true)
                throw new InvalidOperationException("Desktop shortcut activation could not be verified.");
            record = Advance(journal, log, record, InstallationStage.Healthy, "DesktopShortcutVerified");
            checkpoint?.Invoke("Healthy");
            progress?.Report(InstallationProgressStage.Finalizing);
            record = Advance(journal, log, record, InstallationStage.Committed, "DesktopInstallCommitted");
            checkpoint?.Invoke("Committed");
            // 已提交的版本由安装锁释放后的维护任务统一处理，绝不在原路径递归删除。
        }
        catch (Exception error)
        {
            if (error is DirectoryActivationException activation)
                LogActivationFailure(activation, record.TransactionId, log);
            // A durable commit is authoritative, even if later diagnostics or housekeeping fail.
            var current = journal.ReadAsync(CancellationToken.None).GetAwaiter().GetResult() ?? record;
            if (current.TransactionId != record.TransactionId)
                throw new InvalidOperationException("Desktop transaction changed unexpectedly.", error);
            if (current.Stage == InstallationStage.Committed) return;
            try
            {
                progress?.Report(InstallationProgressStage.Recovering);
                var reconciled = RecoverInterruptedInstall(current, root, programs, journal, log, progress: progress);
                if (reconciled.Stage == InstallationStage.Committed) return;
            }
            catch (Exception recoveryError)
            {
                var latest = journal.ReadAsync(CancellationToken.None).GetAwaiter().GetResult() ?? current;
                if (latest.Stage == InstallationStage.Committed) return;
                WriteJournal(journal, log, latest with
                {
                    Stage = InstallationStage.NeedsManualRepair,
                    FailureCode = error.GetType().Name,
                    UpdatedAt = DateTimeOffset.UtcNow
                }, "DesktopInstallNeedsManualRepair");
                Trace.TraceWarning("Desktop recovery deferred: {0}", recoveryError.GetType().Name);
            }
            throw;
        }
    }

    private static void LogActivationFailure(DirectoryActivationException error, Guid transactionId, InstallerLog log)
    {
        try
        {
            log.WriteAsync("Error", "DesktopDirectoryActivationFailed", transactionId,
                new Dictionary<string, object?> { ["nativeErrorCode"] = error.NativeErrorCode, ["error"] = error.Message },
                CancellationToken.None).GetAwaiter().GetResult();
        }
        catch { /* Diagnostic output must not prevent recovery. */ }
    }

    internal static InstallationJournalEntry? Recover(Guid? expectedTransactionId = null, string? expectedStage = null)
    {
        EnsureAdministrator();
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("小财牛桌面恢复仅支持 Windows x64。");

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        if (string.IsNullOrWhiteSpace(programFiles) || string.IsNullOrWhiteSpace(programs))
            throw new InvalidOperationException("Windows program or common Start Menu directory unavailable.");
        var root = Path.GetFullPath(Path.Combine(programFiles, "CRS", "Desktop"));
        return RecoverAt(root, programs, expectedTransactionId, expectedStage);
    }

    internal static InstallationJournalEntry? RecoverAt(string root, string programs, Guid? expectedTransactionId = null,
        string? expectedStage = null, Action<string>? checkpoint = null, TimeSpan? lockTimeout = null)
    {
        UpgradeFiles.RejectLinks(programs);
        if (!Directory.Exists(root)) return null;
        EnsureDirectoryPathNotReparsePoint(root);
        var maintenance = Path.Combine(root, "maintenance");
        if (!Directory.Exists(maintenance)) return null;
        EnsureDirectoryPathNotReparsePoint(maintenance);
        using var operation = AcquireInstallationLock(maintenance, lockTimeout);
        var journal = new JsonInstallationJournal(root, "desktop-installation.json");
        var record = journal.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (expectedTransactionId is not null && record?.TransactionId != expectedTransactionId ||
            expectedStage is not null && record?.Stage.ToString() != expectedStage)
            throw new InvalidOperationException("Desktop recovery selection is stale; refresh diagnostics.");
        if (record is null || record.Stage is InstallationStage.Committed or InstallationStage.RolledBack)
            return record;
        var log = new InstallerLog(Path.Combine(maintenance, "installer.jsonl"));
        var recovered = RecoverInterruptedInstall(record, root, programs, journal, log, checkpoint);
        return recovered;
    }

    // Desktop cleanup, recovery and installation share this kernel-enforced file lock.
    // Wait only for transient sharing/lock violations; never delete the lock file or
    // retry permission, integrity or other unrelated IO errors.
    internal static FileStream AcquireInstallationLock(string maintenance,
        TimeSpan? timeout = null, InstallationProgress? progress = null)
    {
        var path = UpgradeFiles.Child(maintenance, "installation.lock");
        try { return InstallationLock.AcquireAsync(path, progress, timeout ?? InstallationLockTimeout).GetAwaiter().GetResult(); }
        catch (InstallationLockBusyException error) { throw new DesktopInstallationBusyException(error); }
    }

    private sealed class DesktopInstallationBusyException(InstallationLockBusyException inner)
        : IOException(inner.Message, inner) { }

    private static void RegisterManager(string maintenance)
    {
        var source = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
            throw new InvalidOperationException("无法定位当前桌面安装管理器，不能注册恢复入口。");
        var destination = UpgradeFiles.Child(maintenance, "CRS.Desktop.Installer.exe");
        if (Path.GetFullPath(source).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            return;
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temporary, overwrite: false);
            using (var verify = File.OpenRead(temporary))
            {
                if (verify.Length <= 0)
                    throw new InvalidDataException("桌面安装管理器副本为空。");
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
        }
    }

    private sealed record PayloadReceipt(int Format, Guid TransactionId, string Version, string ArchiveSha256,
        Dictionary<string, string> Files);

    private static void VerifyPayloadReceipt(string root, InstallationJournalEntry record, string candidate)
    {
        VerifyDesktopPayload(candidate, record.CandidateVersion);
        var transaction = UpgradeFiles.TransactionProgramRoot(root, record.TransactionId);
        var path = UpgradeFiles.Child(transaction, "payload.json");
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is <= 0 or > 32L * 1024 * 1024)
            throw new InvalidDataException("Desktop payload receipt is missing or invalid; manual verification required.");
        var receipt = JsonSerializer.Deserialize<PayloadReceipt>(File.ReadAllBytes(path));
        if (receipt is null || receipt.Format != 1 || receipt.TransactionId != record.TransactionId ||
            receipt.Version != record.CandidateVersion || !UpgradeFiles.Equal(receipt.ArchiveSha256, record.CandidateManifestSha256) ||
            receipt.Files is null || receipt.Files.Count is < 2 or > MaxEntries ||
            !UpgradeFiles.Same(receipt.Files, UpgradeFiles.Inventory(candidate, live: false)))
            throw new InvalidDataException("Desktop candidate differs from the verified payload receipt.");
    }

    private static void PreserveDamagedGeneration(string root, InstallationJournalEntry record, string target,
        InstallationProgress? progress, Action<string>? checkpoint)
    {
        if (!InstallationStateDetector.PathExists(target)) return;
        if (!Directory.Exists(target))
            throw new InvalidDataException("Desktop repair target is not a directory.");
        _ = UpgradeFiles.Inventory(target, live: false); // reject links, inaccessible or ambiguous trees
        var evidence = UpgradeFiles.Child(UpgradeFiles.TransactionProgramRoot(root, record.TransactionId), "damaged-installed");
        if (InstallationStateDetector.PathExists(evidence))
            throw new InvalidDataException("Desktop repair evidence already exists; refusing to overwrite it.");
        DirectoryActivation.Move(Path.GetDirectoryName(Path.GetFullPath(root))!, target, evidence, progress);
        checkpoint?.Invoke("DamagedMoved");
    }

    private static InstallationJournalEntry RecoverRepair(InstallationJournalEntry record, string root,
        string programs, JsonInstallationJournal journal, InstallerLog log, Action<string>? checkpoint,
        InstallationProgress? progress)
    {
        if (record.PreviousVersion != record.CandidateVersion ||
            !UpgradeFiles.Equal(record.PreviousManifestSha256, record.CandidateManifestSha256))
            throw new InvalidDataException("Desktop repair journal identity is inconsistent.");
        var transaction = UpgradeFiles.TransactionProgramRoot(root, record.TransactionId);
        var stage = UpgradeFiles.Child(transaction, "staged");
        var candidate = UpgradeFiles.Child(root, record.CandidateVersion);
        var evidence = UpgradeFiles.Child(transaction, "damaged-installed");
        // Before Staged no directory has moved. Retain partial staging and allow the
        // exact archive to retry, without pretending the damaged installation is healthy.
        if (record.Stage == InstallationStage.Prepared)
        {
            if (InstallationStateDetector.PathExists(evidence))
                throw new InvalidDataException("Unexpected Desktop repair evidence before staging.");
            return Advance(journal, log, record, InstallationStage.RolledBack, "DesktopRepairRetryRequired");
        }

        if (Directory.Exists(stage))
        {
            VerifyPayloadReceipt(root, record, stage);
            PreserveDamagedGeneration(root, record, candidate, progress, checkpoint);
            DirectoryActivation.Move(Path.GetDirectoryName(Path.GetFullPath(root))!, stage, candidate, progress);
            checkpoint?.Invoke("CandidateMoved");
        }
        // After the atomic move the stage no longer exists; prove the activated
        // payload against the receipt before restoring the registration.
        VerifyPayloadReceipt(root, record, candidate);
        record = Advance(journal, log, record, InstallationStage.Switched, "DesktopRepairRecoveredSwitched");
        UpdateStartMenuShortcut(Path.Combine(candidate, ExecutableName), programs, record.TransactionId, checkpoint);
        if (TryShortcutPointsTo(Path.Combine(programs, "小财牛 (CRSTool).lnk"), Path.Combine(candidate, ExecutableName)) != true)
            throw new InvalidOperationException("Desktop repair shortcut could not be verified.");
        record = Advance(journal, log, record, InstallationStage.Healthy, "DesktopRepairRecoveredHealthy");
        checkpoint?.Invoke("RecoveredHealthy");
        return Advance(journal, log, record, InstallationStage.Committed, "DesktopRepairRecoveredCommitted");
    }

    private static InstallationJournalEntry RecoverInterruptedInstall(InstallationJournalEntry record,
        string root, string programs, JsonInstallationJournal journal, InstallerLog log, Action<string>? checkpoint = null, InstallationProgress? progress = null)
    {
        if (record.Product != "CRS.Desktop.Wpf" || !IsVersion(record.CandidateVersion))
            throw new InvalidDataException("Desktop recovery journal product or version is invalid.");
        var candidate = UpgradeFiles.Child(root, record.CandidateVersion);
        var shortcut = Path.Combine(programs, "小财牛 (CRSTool).lnk");
        var shortcutPointsToCandidate = TryShortcutPointsTo(shortcut, Path.Combine(candidate, ExecutableName));
        if (!record.IsRepair && shortcutPointsToCandidate is null)
            throw new InvalidOperationException("Cannot verify the current Desktop shortcut; preserve the candidate and repair manually.");
        var temporaryShortcut = TemporaryShortcut(programs, record.TransactionId);
        UpgradeFiles.RejectLinks(temporaryShortcut);
        if (File.Exists(temporaryShortcut))
        {
            if (TryShortcutPointsTo(temporaryShortcut, Path.Combine(candidate, ExecutableName)) != true)
                throw new InvalidDataException("Unrecognized Desktop temporary shortcut; manual repair required.");
            File.Delete(temporaryShortcut);
        }
        if (record.IsRepair)
            return RecoverRepair(record, root, programs, journal, log, checkpoint, progress);
        if (shortcutPointsToCandidate == true)
        {
            if (!Directory.Exists(candidate))
                throw new InvalidDataException("Desktop shortcut references missing candidate; manual repair required.");
            VerifyPayloadReceipt(root, record, candidate);
            if (record.Stage is InstallationStage.Switched or InstallationStage.NeedsManualRepair)
            {
                record = Advance(journal, log, record, InstallationStage.Healthy, "DesktopInstallRecoveredHealthy");
                checkpoint?.Invoke("RecoveredHealthy");
            }
            if (record.Stage == InstallationStage.Healthy)
            {
                record = Advance(journal, log, record, InstallationStage.Committed, "DesktopInstallRecoveredCommitted");
                checkpoint?.Invoke("RecoveredCommitted");
            }
            if (record.Stage == InstallationStage.Committed) return record;
            throw new InvalidOperationException("Desktop install journal cannot be reconciled with the active shortcut.");
        }

        if (Directory.Exists(candidate))
        {
            // Never delete a candidate simply because its version name matches the journal.
            // Only a verified, unreferenced candidate is moved into its own transaction evidence.
            VerifyPayloadReceipt(root, record, candidate);
            var evidence = UpgradeFiles.Child(UpgradeFiles.TransactionProgramRoot(root, record.TransactionId), "abandoned-candidate");
            if (Directory.Exists(evidence) || File.Exists(evidence))
                throw new InvalidDataException("Desktop candidate evidence already exists; manual repair required.");
            DirectoryActivation.Move(Path.GetDirectoryName(Path.GetFullPath(root))!, candidate, evidence, progress, InstallationProgressStage.Recovering);
            checkpoint?.Invoke("RecoveryCandidateMoved");
        }
        else if (File.Exists(candidate))
            throw new InvalidDataException("Desktop candidate path is not a directory.");
        // Partial stage and unrelated legacy .setup-* folders are retained for diagnosis.
        record = record with
        {
            Stage = InstallationStage.RolledBack,
            FailureCode = "RecoveredBeforeShortcutCommit",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        WriteJournal(journal, log, record, "DesktopInstallRecoveredRolledBack");
        checkpoint?.Invoke("RecoveredRolledBack");
        return record;
    }

    internal static bool? TryShortcutPointsTo(string shortcutPath, string executablePath)
    {
        try
        {
            UpgradeFiles.RejectLinks(shortcutPath);
            _ = File.GetAttributes(shortcutPath);
            var target = ReadShortcutTarget(shortcutPath);
            if (string.IsNullOrWhiteSpace(target) || !Path.IsPathFullyQualified(target))
            {
                Console.Error.WriteLine("Desktop shortcut target is empty or not fully qualified.");
                return null;
            }
            return Path.GetFullPath(target).Equals(Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception error)
        {
            Console.Error.WriteLine("Desktop shortcut verification failed: " + error.GetType().Name);
            return null;
        }
    }

    private static InstallationJournalEntry Advance(JsonInstallationJournal journal, InstallerLog log,
        InstallationJournalEntry record, InstallationStage stage, string eventName)
    {
        var next = record with { Stage = stage, UpdatedAt = DateTimeOffset.UtcNow };
        WriteJournal(journal, log, next, eventName);
        return next;
    }

    private static void WriteJournal(JsonInstallationJournal journal, InstallerLog log,
        InstallationJournalEntry record, string eventName)
    {
        journal.WriteAsync(record, CancellationToken.None).GetAwaiter().GetResult();
        InstallationMaintenance.RememberDesktop(journal.InstallRoot, record);
        try
        {
            log.WriteAsync("Information", eventName, record.TransactionId,
            new Dictionary<string, object?>
            {
                ["product"] = record.Product,
                ["version"] = record.CandidateVersion,
                ["stage"] = record.Stage.ToString()
            }, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Trace.TraceWarning("Desktop diagnostic log unavailable: {0}", error.GetType().Name); }
    }

    private static void EnsureAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("请在 Windows 管理员确认后运行桌面安装程序。");
    }

    private static void EnsureDesktopRuntime()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var shared = Path.Combine(programFiles, "dotnet", "shared", "Microsoft.WindowsDesktop.App");
        if (!Directory.Exists(shared) || !Directory.EnumerateDirectories(shared, "10.*").Any())
            throw new InvalidOperationException("请先安装 .NET 10 Desktop Runtime（Windows x64），再安装小财牛。");
    }

    private static FileStream OpenVerifiedArchive(string path, string expected)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var integrity = new Sha256PackageIntegrityVerifier().Verify(stream, expected, MaxArchiveBytes);
            if (!integrity.IsValid)
                throw new InvalidDataException("桌面安装包完整性校验失败：" + integrity.Error);
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void ExtractVerifiedArchive(Stream verifiedArchive, string stage, InstallationProgress? progress)
    {
        using var archive = new ZipArchive(verifiedArchive, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count is 0 or > MaxEntries ||
            archive.Entries.Sum(entry => entry.Length) > MaxExpandedBytes)
            throw new InvalidDataException("桌面安装包条目数量或展开大小超出限制。");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stagePrefix = Path.GetFullPath(stage).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var completed = 0;
        var total = archive.Entries.Count;
        progress?.ReportFiles(completed, total);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.Contains('\\') || Path.IsPathRooted(entry.FullName))
                throw new InvalidDataException("桌面安装包包含不安全的文件路径。");
            var isDirectory = entry.FullName.EndsWith('/');
            var relative = isDirectory ? entry.FullName[..^1] : entry.FullName;
            var segments = relative.Split('/');
            if (segments.Length == 0 || segments.Any(segment =>
                segment.Length == 0 || segment is "." or ".." ||
                segment.Contains(':') || segment.EndsWith('.') || segment.EndsWith(' ')))
                throw new InvalidDataException("桌面安装包包含不安全的文件路径。");
            var destination = Path.GetFullPath(Path.Combine(stage, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(stagePrefix, StringComparison.OrdinalIgnoreCase) || !seen.Add(destination))
                throw new InvalidDataException("桌面安装包包含重复或越界文件。");

            var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
            var windowsAttributes = entry.ExternalAttributes & 0xFFFF;
            if (unixMode == 0xA000 || (windowsAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("桌面安装包不允许包含符号链接或重解析点。");

            if (isDirectory)
            {
                Directory.CreateDirectory(destination);
                if (++completed % 20 == 0 || completed == total) progress?.ReportFiles(completed, total);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var source = entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.CopyTo(output);
            output.Flush(flushToDisk: true);
            if (output.Length != entry.Length)
                throw new InvalidDataException("桌面安装包文件展开长度不一致。");
            if (++completed % 20 == 0 || completed == total) progress?.ReportFiles(completed, total);
        }
    }

    private static void VerifyDesktopPayload(string directory, string expectedVersion)
    {
        var executable = Path.Combine(directory, ExecutableName);
        var assembly = Path.ChangeExtension(executable, ".dll");
        if (!File.Exists(executable) || !File.Exists(assembly))
            throw new InvalidDataException("桌面安装包缺少应用入口。");
        var actualVersion = FileVersionInfo.GetVersionInfo(assembly).ProductVersion?.Split('+')[0];
        if (!string.Equals(actualVersion, expectedVersion, StringComparison.Ordinal))
            throw new InvalidDataException($"桌面安装包实际版本与发行版本不一致（预期 {expectedVersion}，实际 {actualVersion ?? "无法读取"}）。");
    }

    private static string TemporaryShortcut(string programs, Guid id) =>
        UpgradeFiles.Child(programs, ".crs-desktop-" + id.ToString("N") + ".lnk");

    internal static void UpdateStartMenuShortcut(string executable, string programs, Guid? transactionId = null,
        Action<string>? checkpoint = null)
        => ReplaceShortcut(executable, programs, transactionId, checkpoint, null);

    private static void ReplaceShortcut(string executable, string programs, Guid? transactionId,
        Action<string>? checkpoint, string? expectedFailedTarget)
    {
        var shortcutPath = UpgradeFiles.Child(programs, "小财牛 (CRSTool).lnk");
        var temporaryPath = TemporaryShortcut(programs, transactionId ?? Guid.NewGuid());
        if (File.Exists(temporaryPath) || Directory.Exists(temporaryPath))
            throw new InvalidDataException("Desktop temporary shortcut already exists.");
        if (expectedFailedTarget is not null)
        {
            if (TryShortcutPointsTo(shortcutPath, expectedFailedTarget) != true)
                throw new InvalidOperationException("开始菜单已变化，拒绝回退。");
        }
        else if (File.Exists(shortcutPath))
        {
            var currentTarget = ReadShortcutTarget(shortcutPath);
            var currentAssembly = Path.ChangeExtension(currentTarget, ".dll");
            var nextAssembly = Path.ChangeExtension(executable, ".dll");
            if (File.Exists(currentAssembly) && File.Exists(nextAssembly) &&
                Version.TryParse(FileVersionInfo.GetVersionInfo(currentAssembly).ProductVersion?.Split('+')[0], out var current) &&
                Version.TryParse(FileVersionInfo.GetVersionInfo(nextAssembly).ProductVersion?.Split('+')[0], out var next) &&
                current > next)
                throw new InvalidOperationException("开始菜单已指向较新版本，已取消切换。");
        }

        object? shell = null;
        object? shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell", true)!;
            shell = Activator.CreateInstance(shellType) ?? throw new InvalidOperationException("无法创建开始菜单快捷方式。");
            shortcut = ((dynamic)shell).CreateShortcut(temporaryPath);
            if (shortcut is null) throw new InvalidOperationException("无法创建开始菜单快捷方式。");
            dynamic link = shortcut;
            link.TargetPath = executable;
            link.WorkingDirectory = Path.GetDirectoryName(executable);
            link.Save();
            ReleaseCom(shortcut); shortcut = null;
            ReleaseCom(shell); shell = null;
            if (TryShortcutPointsTo(temporaryPath, executable) != true)
                throw new InvalidOperationException("New Desktop shortcut target cannot be verified.");
            checkpoint?.Invoke("ShortcutPrepared");
            if (expectedFailedTarget is not null && TryShortcutPointsTo(shortcutPath, expectedFailedTarget) != true)
                throw new InvalidOperationException("开始菜单已变化，拒绝覆盖。");
            if (File.Exists(shortcutPath)) File.Replace(temporaryPath, shortcutPath, null, ignoreMetadataErrors: true);
            else File.Move(temporaryPath, shortcutPath);
        }
        finally
        {
            ReleaseCom(shortcut);
            ReleaseCom(shell);
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    // Read the stored target with the native shell-link interface. WScript's automation
    // property may be unavailable or return an empty string on non-interactive Windows hosts.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkTarget
    {
        [PreserveSig]
        int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder path,
            int capacity, IntPtr findData, uint flags);
    }

    private static string ReadShortcutTarget(string path)
    {
        object? link = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"), true)!;
            link = Activator.CreateInstance(type) ?? throw new InvalidOperationException("无法读取开始菜单快捷方式。");
            ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(path, 0);
            var target = new System.Text.StringBuilder(32768);
            // SLGP_RAWPATH avoids resolving moved targets via Windows link tracking.
            var hr = ((IShellLinkTarget)link).GetPath(target, target.Capacity, IntPtr.Zero, 0x4);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            return Environment.ExpandEnvironmentVariables(target.ToString());
        }
        finally { ReleaseCom(link); }
    }

    private static void ReleaseCom(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }

    private static void EnsureDirectoryPathNotReparsePoint(string directory)
    {
        var current = new DirectoryInfo(Path.GetFullPath(directory));
        while (current is not null)
        {
            if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("桌面安装路径包含不存在的目录或链接。");
            current = current.Parent;
        }
    }

    private static void EnsureNotWindowsDirectory(string path)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd(Path.DirectorySeparatorChar);
        if (string.Equals(path, windows, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(windows + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("桌面程序不能安装在 Windows 系统目录内。");
    }

    private static bool IsVersion(string value) =>
        Version.TryParse(value, out var version) && version.Build >= 0 && version.Revision < 0 &&
        value == version.ToString(3);

    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
}
