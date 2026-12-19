using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Principal;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;

namespace CRS.Installer.Windows.Installation;

/// <summary>按版本部署桌面程序并通过事务切换开始菜单快捷方式。</summary>
internal static class DesktopPackageInstaller
{
    private const long MaxArchiveBytes = 512L * 1024 * 1024;
    private const long MaxExpandedBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxEntries = 10_000;
    private const string ExecutableName = "CRS.Desktop.Wpf.exe";

    internal static void Install(string archivePath, string expectedSha256, string version)
    {
        EnsureAdministrator();
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("小财牛桌面安装仅支持 Windows x64。");
        if (!IsVersion(version) || !IsSha256(expectedSha256))
            throw new ArgumentException("桌面安装版本或 SHA-256 参数无效。");

        archivePath = Path.GetFullPath(archivePath);
        if (!File.Exists(archivePath)) throw new FileNotFoundException("找不到桌面安装压缩包。", archivePath);
        var archiveInfo = new FileInfo(archivePath);
        if (archiveInfo.Length is <= 0 or > MaxArchiveBytes)
            throw new InvalidDataException("桌面安装压缩包大小无效。");
        using var verifiedArchive = OpenVerifiedArchive(archivePath, expectedSha256);
        EnsureDesktopRuntime();

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        if (string.IsNullOrWhiteSpace(programFiles) || string.IsNullOrWhiteSpace(programs))
            throw new InvalidOperationException("Windows 程序目录或公共开始菜单目录不可用。");

        var root = Path.GetFullPath(Path.Combine(programFiles, "CRS", "Desktop"));
        EnsureNotWindowsDirectory(root);
        Directory.CreateDirectory(root);
        EnsureDirectoryPathNotReparsePoint(root);
        var target = Path.Combine(root, version);
        var transactionId = Guid.NewGuid();
        var transaction = UpgradeFiles.TransactionProgramRoot(root, transactionId);
        var stage = UpgradeFiles.Child(transaction, "staged");
        var maintenance = Path.Combine(root, "maintenance");
        Directory.CreateDirectory(maintenance);
        EnsureDirectoryPathNotReparsePoint(maintenance);
        using var operation = new FileStream(UpgradeFiles.Child(maintenance, "installation.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        RegisterManager(maintenance);
        var journal = new JsonInstallationJournal(root, "desktop-installation.json");
        var log = new InstallerLog(Path.Combine(maintenance, "installer.jsonl"));
        var existing = journal.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (existing is not null && existing.Stage is not (InstallationStage.Committed or InstallationStage.RolledBack))
            existing = RecoverInterruptedInstall(existing, root, programs, journal, log);
        if (existing is { Stage: InstallationStage.Committed } && Directory.Exists(Path.Combine(root, existing.CandidateVersion)))
            _ = InstalledDesktopVersions.Cleanup(root, Path.Combine(root, existing.CandidateVersion));

        if (Directory.Exists(target) || File.Exists(target))
        {
            if (existing is { Stage: InstallationStage.Committed } && existing.CandidateVersion == version && Directory.Exists(target))
            {
                VerifyDesktopPayload(target, version);
                EnsureNoReparsePoints(target);
                UpdateStartMenuShortcut(Path.Combine(target, ExecutableName), programs);
                return;
            }
            throw new IOException($"桌面版本 {version} 已存在。请从开始菜单打开已安装版本。");
        }

        var now = DateTimeOffset.UtcNow;
        var record = new InstallationJournalEntry(1, transactionId, "CRS.Desktop.Wpf", string.Empty, version,
            string.Empty, expectedSha256, InstallationStage.Prepared, false, now, now);
        WriteJournal(journal, log, record, "DesktopInstallPrepared");

        var stageCreated = false;
        var targetCommitted = false;
        var shortcutCommitted = false;
        try
        {
            Directory.CreateDirectory(stage);
            stageCreated = true;
            ExtractVerifiedArchive(verifiedArchive, stage);
            VerifyDesktopPayload(stage, version);
            EnsureNoReparsePoints(stage);
            record = Advance(journal, log, record, InstallationStage.Staged, "DesktopPayloadVerified");

            // 包文件和程序版本通过校验后，再同卷移动到正式版本目录。
            Directory.Move(stage, target);
            stageCreated = false;
            targetCommitted = true;
            record = Advance(journal, log, record, InstallationStage.Switched, "DesktopVersionActivated");
            UpdateStartMenuShortcut(Path.Combine(target, ExecutableName), programs);
            shortcutCommitted = true;
            record = Advance(journal, log, record, InstallationStage.Healthy, "DesktopShortcutVerified");
            record = Advance(journal, log, record, InstallationStage.Committed, "DesktopInstallCommitted");
            var removed = InstalledDesktopVersions.Cleanup(root, target);
            try
            {
                log.WriteAsync("Information", "DesktopVersionRetentionCompleted", record.TransactionId,
                    new Dictionary<string, object?> { ["removedDirectories"] = removed, ["retainedDirectories"] = 2 },
                    CancellationToken.None).GetAwaiter().GetResult();
            }
            catch { /* 保留清理和诊断失败，不影响已提交的桌面安装。 */ }
            try { CleanTransactionStage(root, transactionId); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        catch (Exception error)
        {
            var shortcutPointsToCandidate = TryShortcutPointsTo(Path.Combine(programs, "小财牛 (CRSTool).lnk"),
                Path.Combine(target, ExecutableName));
            var preserveTarget = shortcutCommitted || shortcutPointsToCandidate != false;
            var cleanupSucceeded = !preserveTarget;
            if (!preserveTarget)
            {
                try
                {
                    if (targetCommitted && Directory.Exists(target))
                        SafeDeleteVersionDirectory(target, root);
                    if (stageCreated)
                        CleanTransactionStage(root, transactionId);
                }
                catch
                {
                    cleanupSucceeded = false;
                }
            }

            var failed = record with
            {
                Stage = cleanupSucceeded ? InstallationStage.RolledBack : InstallationStage.NeedsManualRepair,
                FailureCode = error.GetType().Name,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            WriteJournal(journal, log, failed,
                cleanupSucceeded ? "DesktopInstallRolledBack" : "DesktopInstallNeedsManualRepair");
            throw;
        }
    }

    internal static InstallationJournalEntry? Recover(Guid? expectedTransactionId = null, string? expectedStage = null)
    {
        EnsureAdministrator();
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("小财牛桌面恢复仅支持 Windows x64。");

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        var root = Path.GetFullPath(Path.Combine(programFiles, "CRS", "Desktop"));
        if (!Directory.Exists(root)) return null;
        EnsureDirectoryPathNotReparsePoint(root);
        var maintenance = Path.Combine(root, "maintenance");
        if (!Directory.Exists(maintenance)) return null;
        EnsureDirectoryPathNotReparsePoint(maintenance);
        using var operation = new FileStream(UpgradeFiles.Child(maintenance, "installation.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var journal = new JsonInstallationJournal(root, "desktop-installation.json");
        var record = journal.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (expectedTransactionId is not null && record?.TransactionId != expectedTransactionId ||
            expectedStage is not null && record?.Stage.ToString() != expectedStage)
            throw new InvalidOperationException("Desktop recovery selection is stale; refresh diagnostics.");
        if (record is null || record.Stage is InstallationStage.Committed or InstallationStage.RolledBack)
            return record;
        var log = new InstallerLog(Path.Combine(maintenance, "installer.jsonl"));
        var recovered = RecoverInterruptedInstall(record, root, programs, journal, log);
        return recovered;
    }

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

    private static InstallationJournalEntry RecoverInterruptedInstall(InstallationJournalEntry record,
        string root, string programs, JsonInstallationJournal journal, InstallerLog log)
    {
        if (record.Product != "CRS.Desktop.Wpf" || !IsVersion(record.CandidateVersion))
            throw new InvalidDataException("Desktop recovery journal product or version is invalid.");
        var candidate = UpgradeFiles.Child(root, record.CandidateVersion);
        var shortcut = Path.Combine(programs, "小财牛 (CRSTool).lnk");
        var shortcutPointsToCandidate = TryShortcutPointsTo(shortcut, Path.Combine(candidate, ExecutableName))
            ?? throw new InvalidOperationException("Cannot verify the current Desktop shortcut; preserve the candidate and repair manually.");
        if (Directory.Exists(candidate) && shortcutPointsToCandidate)
        {
            VerifyDesktopPayload(candidate, record.CandidateVersion);
            EnsureNoReparsePoints(candidate);
            if (record.Stage is InstallationStage.Switched or InstallationStage.NeedsManualRepair)
                record = Advance(journal, log, record, InstallationStage.Healthy, "DesktopInstallRecoveredHealthy");
            if (record.Stage == InstallationStage.Healthy)
                record = Advance(journal, log, record, InstallationStage.Committed, "DesktopInstallRecoveredCommitted");
            if (record.Stage == InstallationStage.Committed) return record;
            throw new InvalidOperationException("Desktop install journal cannot be reconciled with the active shortcut.");
        }

        if (Directory.Exists(candidate))
            SafeDeleteVersionDirectory(candidate, root);
        CleanTransactionStage(root, record.TransactionId);
        foreach (var temporary in Directory.EnumerateDirectories(root, ".setup-*", SearchOption.TopDirectoryOnly))
            if (Guid.TryParseExact(Path.GetFileName(temporary)[7..], "N", out _))
                SafeDeleteVersionDirectory(temporary, root, allowSetupDirectory: true);
        record = record with
        {
            Stage = InstallationStage.RolledBack,
            FailureCode = "RecoveredBeforeShortcutCommit",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        WriteJournal(journal, log, record, "DesktopInstallRecoveredRolledBack");
        return record;
    }

    private static bool? TryShortcutPointsTo(string shortcutPath, string executablePath)
    {
        try
        {
            UpgradeFiles.RejectLinks(shortcutPath);
            _ = File.GetAttributes(shortcutPath);
            var target = ReadShortcutTarget(shortcutPath);
            return Path.GetFullPath(target).Equals(Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch { return null; }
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
        log.WriteAsync("Information", eventName, record.TransactionId,
            new Dictionary<string, object?>
            {
                ["product"] = record.Product,
                ["version"] = record.CandidateVersion,
                ["stage"] = record.Stage.ToString()
            }, CancellationToken.None).GetAwaiter().GetResult();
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

    private static void ExtractVerifiedArchive(Stream verifiedArchive, string stage)
    {
        using var archive = new ZipArchive(verifiedArchive, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count is 0 or > MaxEntries ||
            archive.Entries.Sum(entry => entry.Length) > MaxExpandedBytes)
            throw new InvalidDataException("桌面安装包条目数量或展开大小超出限制。");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stagePrefix = Path.GetFullPath(stage).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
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
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var source = entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.CopyTo(output);
            if (output.Length != entry.Length)
                throw new InvalidDataException("桌面安装包文件展开长度不一致。");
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
            throw new InvalidDataException("桌面安装包实际版本与发行版本不一致。");
    }

    private static void UpdateStartMenuShortcut(string executable, string programs)
    {
        var shortcutPath = Path.Combine(programs, "小财牛 (CRSTool).lnk");
        var temporaryPath = Path.Combine(programs, Guid.NewGuid().ToString("N") + ".lnk");
        if (File.Exists(shortcutPath))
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
            shortcut = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, [temporaryPath]);
            if (shortcut is null) throw new InvalidOperationException("无法创建开始菜单快捷方式。");
            var type = shortcut.GetType();
            type.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, shortcut, [executable]);
            type.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, shortcut, [Path.GetDirectoryName(executable)]);
            type.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);
            ReleaseCom(shortcut); shortcut = null;
            ReleaseCom(shell); shell = null;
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

    private static string ReadShortcutTarget(string path)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell", true)!;
            shell = Activator.CreateInstance(shellType) ?? throw new InvalidOperationException("无法读取开始菜单快捷方式。");
            shortcut = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, [path]);
            if (shortcut is null) throw new InvalidDataException("现有开始菜单快捷方式无法读取。");
            return (string?)shortcut.GetType().InvokeMember("TargetPath",
                System.Reflection.BindingFlags.GetProperty, null, shortcut, null) ?? string.Empty;
        }
        finally
        {
            ReleaseCom(shortcut);
            ReleaseCom(shell);
        }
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

    private static void EnsureNoReparsePoints(string directory)
    {
        var root = new DirectoryInfo(directory);
        if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("桌面安装目录不能是链接或重解析点。");
        foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("桌面安装目录中发现链接或重解析点。");
    }

    private static void CleanTransactionStage(string root, Guid id)
    {
        var transaction = UpgradeFiles.TransactionProgramRoot(root, id);
        var stage = UpgradeFiles.Child(transaction, "staged");
        if (Directory.Exists(stage))
        {
            EnsureNoReparsePoints(stage);
            Directory.Delete(stage, recursive: true);
        }
        if (Directory.Exists(transaction) && !Directory.EnumerateFileSystemEntries(transaction).Any())
            Directory.Delete(transaction);
    }

    private static void SafeDeleteVersionDirectory(string directory, string root, bool allowSetupDirectory = false)
    {
        var full = Path.GetFullPath(directory);
        var parent = Path.GetDirectoryName(full);
        var name = Path.GetFileName(full);
        if (!string.Equals(parent, root, StringComparison.OrdinalIgnoreCase) ||
            !(IsVersion(name) || (allowSetupDirectory && name.StartsWith(".setup-", StringComparison.Ordinal) &&
                Guid.TryParseExact(name[7..], "N", out _))))
            throw new IOException("拒绝清理安装范围之外的目录。");
        EnsureNoReparsePoints(full);
        Directory.Delete(full, recursive: true);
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
