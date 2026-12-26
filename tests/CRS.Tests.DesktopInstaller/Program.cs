using System.Diagnostics;
using System.IO.Compression;
using System.Security.Principal;
using System.Text.Json;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Transactions;
using CRS.Installer.Windows.Installation;
using CRS.Installer.Windows.Security;

const string version = "7.1.2";
const string executable = "CRS.Desktop.Wpf.exe";
const string shortcutName = "小财牛 (CRSTool).lnk";
if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows shortcut acceptance requires Windows.");

if (args is ["--ready-child"])
{
    using var lease = File.Open(Environment.ProcessPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
    using var signal = DesktopReadySignal.Publish();
    Console.WriteLine("ready");
    await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
    return;
}

if (args.Length == 3 && args[0] is "--install-child" or "--recover-child")
{
    var (root, programs, archive) = Paths(args[1]);
    void Crash(string stage) { if (stage == args[2]) Environment.Exit(79); }
    if (args[0] == "--install-child")
        DesktopPackageInstaller.InstallAt(archive, UpgradeFiles.Hash(archive), version, root, programs, checkpoint: Crash);
    else
        DesktopPackageInstaller.RecoverAt(root, programs, checkpoint: Crash);
    throw new InvalidOperationException("Expected crash checkpoint not reached: " + args[2]);
}

var parent = Directory.CreateTempSubdirectory("CRS-DesktopInstaller-");
try
{
    if (args is ["--wpf-recovery", var packages])
    {
        await DesktopRecoveryChecks.RunAsync(parent.FullName, packages);
        return;
    }
    var current = Environment.ProcessPath!;
    Check(DesktopReadySignal.Observe(current, DateTimeOffset.MinValue) is null, "未渲染不得确认");
    using (DesktopReadySignal.Publish())
    {
        Check(DesktopReadySignal.Observe(current, DateTimeOffset.UtcNow.AddHours(1)) is null, "早于事务启动的进程不得确认");
        Check(DesktopReadySignal.Observe(Path.Combine(parent.FullName, Path.GetFileName(current)), DateTimeOffset.MinValue) is null,
            "同名不同目录不得确认");
        Check(DesktopReadySignal.Observe(current, DateTimeOffset.MinValue)==Environment.ProcessId, "核对真实内核管道 PID");
        for (var i = 0; i < 3; i++)
            Check(DesktopReadySignal.Observe(current, DateTimeOffset.MinValue)==Environment.ProcessId, "连续维护观察不能丢失启动信号");
    }
    Check(DesktopReadySignal.Observe(current, DateTimeOffset.MinValue) is null, "进程释放信号后不得确认");
    Console.WriteLine("PASS 桌面启动信号、路径、时间、管道 PID 与释放。");
    if (args.Length == 0 || args is ["--startup-checks"])
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            await VerifyStartupReceiptAsync(parent.FullName);
        else Console.WriteLine("SKIP 受保护目录启动确认需要管理员身份。");
        if (args is ["--startup-checks"]) return;
    }
    {
        var file = Path.Combine(parent.FullName,"marker-test.txt");
        File.WriteAllText(file,"original");
        Check(!WindowsDirectoryMaintenance.CheckStreams(file,false),"Unexpected marker.");
        const string marker = "[AsiaIdentifier]\r\nfilesrc=7\r\n";
        File.WriteAllText(file+":Asia.Identifier",marker);
        Reject(()=>WindowsDirectoryMaintenance.CheckStreams(file,false));
        Check(WindowsDirectoryMaintenance.CheckStreams(file,true),"Missing exact stage marker.");
        ILegacyDesktopStageInspector stage = new WindowsDirectoryMaintenance(true);
        stage.VerifyStageFile(file,true);
        Reject(()=>stage.VerifyStageFile(file,false));
        File.WriteAllText(file+":Asia.Identifier",marker.Replace("7","8"));
        Reject(()=>stage.VerifyStageFile(file,true));
        File.WriteAllText(file+":Asia.Identifier",marker+" ");
        Reject(()=>stage.VerifyStageFile(file,true));
        File.WriteAllText(file+":Asia.Identifier",marker);
        File.WriteAllText(file+":unknown","test");
        Reject(()=>stage.VerifyStageFile(file,true));
        Check(File.ReadAllText(file)=="original" && File.ReadAllText(file+":Asia.Identifier")==marker &&
            File.ReadAllText(file+":unknown")=="test","Stream check modified files.");
        Console.WriteLine("PASS NTFS staged marker, exact content, size, additional streams and read-only checks.");
    }
    await VerifyInstallationLockAsync(Path.Combine(parent.FullName, "lock-only"));
    VerifyFileProgress();
    if (args is ["--activation-checks"]) { await DirectoryActivationChecks.RunAsync(parent.FullName); return; }
    if (args.Length == 0) await DirectoryActivationChecks.RunAsync(parent.FullName);
    if (args is ["--lock-checks"]) return;
    {
        var fixture = CreateFixture(parent.FullName, "transient-desktop-lock");
        var (root, programs, archive) = Paths(fixture);
        var maintenance = Directory.CreateDirectory(Path.Combine(root, "maintenance")).FullName;
        var lockPath = Path.Combine(maintenance, "installation.lock");
        using var hold = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var progress = new InstallationProgress(line =>
        {
            if (line.StartsWith("CRS_PROGRESS_V1|WaitingForInstallationLock|", StringComparison.Ordinal))
                waiting.TrySetResult();
        });
        var install = Task.Run(() => DesktopPackageInstaller.InstallAt(archive, UpgradeFiles.Hash(archive),
            version, root, programs, progress: progress, lockTimeout: TimeSpan.FromSeconds(5)));
        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(!install.IsCompleted, "Installer did not wait for the active maintenance lock.");
            Check(!File.Exists(Path.Combine(maintenance, "desktop-installation.json")), "Lock wait started an installation transaction.");
        }
        finally { hold.Dispose(); }
        await install;
        Check(Read(root).Stage == InstallationStage.Committed, "Installer did not recover from transient lock contention.");
        using (var recoveryHold = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var committed = Read(root);
            Reject(() => DesktopPackageInstaller.RecoverAt(root, programs, lockTimeout: TimeSpan.FromMilliseconds(300)));
            Check(Read(root) == committed, "Lock timeout modified committed journal.");
        }
        Console.WriteLine("PASS Desktop waits for maintenance, retries safely and times out without changing the journal.");
    }
    {
        var fixture = CreateFixture(parent.FullName, "transient-directory-activation");
        var (root, programs, archive) = Paths(fixture);
        Microsoft.Win32.SafeHandles.SafeFileHandle? handle = null;
        var waited = false;
        using var progress = new InstallationProgress(line =>
        {
            if (line.Contains("|WaitingForDirectoryActivation|", StringComparison.Ordinal))
            {
                waited = true;
                handle?.Dispose();
            }
        });
        try
        {
            DesktopPackageInstaller.InstallAt(archive, UpgradeFiles.Hash(archive), version, root, programs,
                progress: progress, checkpoint: stage =>
                {
                    if (stage == "Staged")
                        handle = DirectoryActivationChecks.HoldDirectory(Path.Combine(
                            UpgradeFiles.TransactionProgramRoot(root, Read(root).TransactionId), "staged"));
                });
            Check(waited && Read(root).Stage == InstallationStage.Committed, "Desktop directory contention did not recover.");
            Check(Directory.Exists(Path.Combine(root, "7.1.1")) &&
                DesktopPackageInstaller.TryShortcutPointsTo(Path.Combine(programs, shortcutName),
                    Path.Combine(root, version, executable)) == true,
                "Directory activation did not preserve old version and switch shortcut correctly.");
        }
        finally { handle?.Dispose(); }
        Console.WriteLine("PASS Desktop staged directory contention recovers before shortcut commit.");
    }
    foreach (var boundary in new[] { "Prepared", "Staged", "CandidateMoved", "Switched", "ShortcutPrepared", "ShortcutSwitched", "Healthy", "Committed" })
    {
        var fixture = CreateFixture(parent.FullName, boundary);
        await CrashChild(fixture, "--install-child", boundary);
        var (root, programs, _) = Paths(fixture);
        var record = Read(root);
        var activated = boundary is "ShortcutSwitched" or "Healthy" or "Committed";
        // Never accept a stale diagnosis or edit the existing link on rejection.
        Reject(() => DesktopPackageInstaller.RecoverAt(root, programs, Guid.NewGuid(), record.Stage.ToString()));
        Check(Read(root) == record, "Stale recovery changed journal.");
        var restored = DesktopPackageInstaller.RecoverAt(root, programs, record.TransactionId, record.Stage.ToString())
            ?? throw new Exception("Missing recovered transaction.");
        Check(restored.TransactionId == record.TransactionId &&
            restored.Stage == (activated ? InstallationStage.Committed : InstallationStage.RolledBack),
            "Incorrect recovery result: " + boundary);
        Check(DesktopPackageInstaller.TryShortcutPointsTo(Path.Combine(programs, shortcutName),
            Path.Combine(root, activated ? version : "7.1.1", executable)) == true, "Incorrect Start Menu target: " + boundary);
        Check(Directory.Exists(Path.Combine(root, "7.1.1")), "Previous Desktop was lost.");
        Check(!Directory.EnumerateFiles(programs, ".crs-desktop-*.lnk").Any(), "Temporary shortcut left after recovery.");
        var evidence = UpgradeFiles.TransactionProgramRoot(root, record.TransactionId);
        if (boundary == "Staged") Check(File.Exists(Path.Combine(evidence, "staged", executable)), "Staged evidence lost.");
        if (boundary is "CandidateMoved" or "Switched" or "ShortcutPrepared")
            Check(File.Exists(Path.Combine(evidence, "abandoned-candidate", executable)) &&
                !Directory.Exists(Path.Combine(root, version)), "Unactivated candidate not preserved.");
        if (activated) Check(File.Exists(Path.Combine(root, version, executable)), "Activated Desktop was lost.");
        Console.WriteLine("PASS Desktop child interruption: " + boundary);
    }

    foreach (var (installBoundary, recoverBoundary, stage) in new[]
    {
        ("CandidateMoved", "RecoveryCandidateMoved", InstallationStage.RolledBack),
        ("ShortcutSwitched", "RecoveredHealthy", InstallationStage.Committed)
    })
    {
        var fixture = CreateFixture(parent.FullName, recoverBoundary);
        await CrashChild(fixture, "--install-child", installBoundary);
        var (root, programs, _) = Paths(fixture);
        var original = Read(root);
        await CrashChild(fixture, "--recover-child", recoverBoundary);
        var interrupted = Read(root);
        var restored = DesktopPackageInstaller.RecoverAt(root, programs, interrupted.TransactionId, interrupted.Stage.ToString())!;
        Check(restored.Stage == stage && restored.TransactionId == original.TransactionId, "Repeated recovery did not converge.");
        Check(DesktopPackageInstaller.TryShortcutPointsTo(Path.Combine(programs, shortcutName),
            Path.Combine(root, stage == InstallationStage.Committed ? version : "7.1.1", executable)) == true,
            "Repeated recovery changed the wrong shortcut.");
        Console.WriteLine("PASS Desktop repeated recovery: " + recoverBoundary);
    }

    {
        var fixture = CreateFixture(parent.FullName, "committed-missing-version");
        var (root, programs, archive) = Paths(fixture);
        var digest = UpgradeFiles.Hash(archive);
        DesktopPackageInstaller.InstallAt(archive, digest, version, root, programs);
        var committed = Read(root);
        Directory.Move(Path.Combine(root, version), Path.Combine(fixture, "removed-version"));
        var otherArchive = Path.Combine(fixture, "different.zip");
        File.Copy(archive, otherArchive);
        using (var zip = ZipFile.Open(otherArchive, ZipArchiveMode.Update))
        {
            zip.GetEntry("plugin.dat")?.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("plugin.dat").Open());
            writer.Write("different payload");
        }
        Reject(() => DesktopPackageInstaller.InstallAt(otherArchive, UpgradeFiles.Hash(otherArchive), version, root, programs));
        Check(Read(root) == committed && !Directory.Exists(Path.Combine(root, version)), "Different archive must not replace a committed missing Desktop version.");
        DesktopPackageInstaller.InstallAt(archive, digest, version, root, programs);
        Check(Read(root).Stage == InstallationStage.Committed && File.Exists(Path.Combine(root, version, executable)),
            "Original Desktop archive should restore the missing version.");
        Console.WriteLine("PASS Desktop committed missing version requires original archive.");
    }
    {
        var fixture = CreateFixture(parent.FullName, "committed-corrupt-version");
        var (root, programs, archive) = Paths(fixture);
        var digest = UpgradeFiles.Hash(archive);
        DesktopPackageInstaller.InstallAt(archive, digest, version, root, programs);
        var damagedFile = Path.Combine(root, version, "plugin.dat");
        File.AppendAllText(damagedFile, "corruption");
        DesktopPackageInstaller.InstallAt(archive, digest, version, root, programs);
        var repaired = Read(root);
        var evidence = Path.Combine(UpgradeFiles.TransactionProgramRoot(root, repaired.TransactionId), "damaged-installed", "plugin.dat");
        Check(repaired.Stage == InstallationStage.Committed && File.Exists(Path.Combine(root, version, executable)),
            "Same trusted Desktop archive did not repair a corrupted installed payload.");
        Check(File.Exists(evidence) && File.ReadAllText(evidence).EndsWith("corruption", StringComparison.Ordinal),
            "Damaged Desktop payload was not preserved as transaction evidence.");
        Check(DesktopPackageInstaller.TryShortcutPointsTo(Path.Combine(programs, shortcutName),
            Path.Combine(root, version, executable)) == true, "Repair did not restore the Start Menu shortcut.");
        Console.WriteLine("PASS Desktop same-release repair restores corrupted files and preserves evidence.");
    }

    foreach (var boundary in new[] { "Prepared", "Staged", "DamagedMoved", "CandidateMoved", "Switched", "ShortcutPrepared", "ShortcutSwitched", "Healthy" })
    {
        var fixture = CreateFixture(parent.FullName, "repair-crash-" + boundary);
        var (root, programs, archive) = Paths(fixture);
        var digest = UpgradeFiles.Hash(archive);
        DesktopPackageInstaller.InstallAt(archive, digest, version, root, programs);
        File.WriteAllText(Path.Combine(root, version, "plugin.dat"), "damaged");
        await CrashChild(fixture, "--install-child", boundary);
        var interrupted = Read(root);
        Check(interrupted.IsRepair, "Repair transaction did not persist its identity.");
        DesktopPackageInstaller.InstallAt(archive, digest, version, root, programs);
        var repaired = Read(root);
        Check(repaired.Stage == InstallationStage.Committed &&
            File.ReadAllText(Path.Combine(root, version, "plugin.dat")) == "verified fixture payload",
            "Repair retry did not restore verified payload: " + boundary);
        var evidence = Path.Combine(UpgradeFiles.TransactionProgramRoot(root, repaired.TransactionId), "damaged-installed", "plugin.dat");
        Check(File.Exists(evidence) && File.ReadAllText(evidence) == "damaged", "Repair crash lost the damaged payload: " + boundary);
        Check(DesktopPackageInstaller.TryShortcutPointsTo(Path.Combine(programs, shortcutName),
            Path.Combine(root, version, executable)) == true, "Repair crash left an unusable shortcut: " + boundary);
        Console.WriteLine("PASS Desktop repair interruption: " + boundary);
    }
    foreach (var keepShortcut in new[] { true, false })
    {
        var fixture = CreateFixture(parent.FullName, "deleted-root-" + keepShortcut);
        var (root, programs, archive) = Paths(fixture);
        var digest = UpgradeFiles.Hash(archive);
        DesktopPackageInstaller.InstallAt(archive, digest, version, root, programs);
        var userData = Path.Combine(fixture, "user-data.db");
        File.WriteAllText(userData, "preserve user data");
        Directory.Delete(root, recursive: true);
        if (!keepShortcut) File.Delete(Path.Combine(programs, shortcutName));
        DesktopPackageInstaller.InstallAt(archive, digest, version, root, programs);
        Check(Read(root).Stage == InstallationStage.Committed &&
            File.ReadAllText(userData) == "preserve user data" &&
            DesktopPackageInstaller.TryShortcutPointsTo(Path.Combine(programs, shortcutName),
                Path.Combine(root, version, executable)) == true,
            "Deleted Desktop root could not be independently reinstalled.");
        File.Delete(Path.Combine(programs, shortcutName));
        DesktopPackageInstaller.InstallAt(archive, digest, version, root, programs);
        Check(DesktopPackageInstaller.TryShortcutPointsTo(Path.Combine(programs, shortcutName),
            Path.Combine(root, version, executable)) == true, "Missing shortcut was not restored.");
        Console.WriteLine("PASS Desktop root deletion and missing registration: " + keepShortcut);
    }

    foreach (var fault in new[] { "tampered", "missing", "missing-receipt", "unactivated-tampered" })
    {
        var fixture = CreateFixture(parent.FullName, fault);
        await CrashChild(fixture, "--install-child", fault == "unactivated-tampered" ? "CandidateMoved" : "ShortcutSwitched");
        var (root, programs, _) = Paths(fixture);
        var record = Read(root);
        var shortcutHash = UpgradeFiles.Hash(Path.Combine(programs, shortcutName));
        var candidate = Path.Combine(root, version);
        if (fault == "missing")
        {
            var preserved = Directory.CreateDirectory(candidate + "-unexpected").FullName;
            foreach (var file in Directory.EnumerateFiles(candidate)) File.Copy(file, Path.Combine(preserved, Path.GetFileName(file)));
            Directory.Delete(candidate, recursive: true);
        }
        else if (fault == "missing-receipt") File.Delete(Path.Combine(UpgradeFiles.TransactionProgramRoot(root, record.TransactionId), "payload.json"));
        else File.AppendAllText(Path.Combine(candidate, "plugin.dat"), "tampered");
        Reject(() => DesktopPackageInstaller.RecoverAt(root, programs, record.TransactionId, record.Stage.ToString()));
        Check(Read(root) == record && Directory.Exists(fault == "missing" ? candidate + "-unexpected" : candidate),
            "Unverified recovery changed journal or removed evidence.");
        Check(UpgradeFiles.Hash(Path.Combine(programs, shortcutName)) == shortcutHash,
            "Unverified recovery changed the shortcut.");
        Console.WriteLine("PASS Desktop fails closed: " + fault);
    }

    {
        var fixture = CreateFixture(parent.FullName, "integrity-lock-log");
        var (root, programs, archive) = Paths(fixture);
        Reject(() => DesktopPackageInstaller.InstallAt(archive, new string('0', 64), version, root, programs));
        var maintenance = Directory.CreateDirectory(Path.Combine(root, "maintenance")).FullName;
        using (var hold = new FileStream(Path.Combine(maintenance, "installation.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            Reject(() => DesktopPackageInstaller.InstallAt(archive, UpgradeFiles.Hash(archive), version, root, programs, lockTimeout: TimeSpan.FromMilliseconds(300)));
        Check(!File.Exists(Path.Combine(maintenance, "desktop-installation.json")), "Rejected install created a transaction.");
        Directory.CreateDirectory(Path.Combine(maintenance, "installer.jsonl"));
        var progressEvents = new List<string>();
        using var progress = new InstallationProgress(progressEvents.Add);
        DesktopPackageInstaller.InstallAt(archive, UpgradeFiles.Hash(archive), version, root, programs, progress: progress);
        Check(progressEvents.Where(line => !line.StartsWith("CRS_PROGRESS_V1|Files|")).Select(line => line.Split('|')[1]).SequenceEqual(new[] {
            "Verifying", "Versions", "Staging", "VerifyingPayload", "Activating", "Registering", "CheckingHealth", "Finalizing" }),
            "Desktop progress must follow actual verified installation stages.");
        Check(progressEvents.Contains("CRS_PROGRESS_V1|Files|0|3") && progressEvents.Contains("CRS_PROGRESS_V1|Files|3|3"), "Desktop file counts must reflect extraction.");
        Check(Read(root).Stage == InstallationStage.Committed, "Diagnostic log failure invalidated commit.");
        DesktopPackageInstaller.InstallAt(archive, UpgradeFiles.Hash(archive), version, root, programs);
        Check(Read(root).Stage == InstallationStage.Committed, "Verified same-version retry failed.");
        Console.WriteLine("PASS Desktop integrity, maintenance lock, diagnostic failure and committed retry.");
    }

}
finally { parent.Delete(recursive: true); }

static void VerifyFileProgress()
{
    var events = new List<string>();
    using var progress = new InstallationProgress(events.Add);
    progress.Report(InstallationProgressStage.Staging);
    progress.ReportFiles(0, 3);
    progress.ReportFiles(3, 3);
    progress.ReportFiles(4, 3);
    progress.Report(InstallationProgressStage.VerifyingPayload);
    progress.ReportFiles(2, 3);
    Check(events.Where(x => x.StartsWith("CRS_PROGRESS_V1|Files|")).SequenceEqual(new[] {
        "CRS_PROGRESS_V1|Files|0|3", "CRS_PROGRESS_V1|Files|3|3" }),
        "File progress must only report valid counts during staging.");
    Console.WriteLine("PASS Desktop file progress and payload verification stage.");
}

static async Task VerifyInstallationLockAsync(string fixture)
{
    var maintenance = Directory.CreateDirectory(fixture).FullName;
    var path = Path.Combine(maintenance, "installation.lock");
    using var owner = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    var watch = Stopwatch.StartNew();
    try
    {
        using var unexpected = DesktopPackageInstaller.AcquireInstallationLock(maintenance, TimeSpan.FromMilliseconds(300));
        throw new Exception("Exclusive lock was bypassed.");
    }
    catch (IOException error)
    {
        Check(error.GetType().Name == "DesktopInstallationBusyException" && watch.ElapsedMilliseconds >= 250,
            "Lock timeout did not wait and provide a specific diagnostic.");
        Check(error.Message.Contains(path) && error.Message.Contains("Lock"), "Lock diagnostic must identify the actual contested resource.");
    }
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var progress = new InstallationProgress(line =>
    {
        if (line.StartsWith("CRS_PROGRESS_V1|WaitingForInstallationLock|", StringComparison.Ordinal))
            waiting.TrySetResult();
    });
    var acquire = Task.Run(() => DesktopPackageInstaller.AcquireInstallationLock(maintenance, TimeSpan.FromSeconds(5), progress));
    try
    {
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!acquire.IsCompleted, "Lock acquisition did not wait for the owner.");
    }
    finally { owner.Dispose(); }
    using var acquired = await acquire;
    Reject(() =>
    {
        using var competing = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    });
    Check(File.Exists(path), "Lock file was removed instead of acquiring it.");
    Console.WriteLine("PASS Windows maintenance lock timeout, release, retry and exclusive ownership.");
}
static (string Root, string Programs, string Archive) Paths(string fixture) =>
    (Path.Combine(fixture, "Desktop"), Path.Combine(fixture, "StartMenu"), Path.Combine(fixture, "desktop.zip"));

// 在独立的受保护目录中安装可运行的测试宿主，覆盖真实 Windows 管道、文件占用和管理器写回。
static async Task VerifyStartupReceiptAsync(string parent)
{
    var fixture = Path.Combine(parent, "startup-receipt");
    WindowsDirectoryAcl.EnsureAdministratorsOnly(fixture, create: true);
    var (root, programs, archive) = Paths(fixture);
    Directory.CreateDirectory(programs);
    var assembly = typeof(DesktopPackageInstaller).Assembly.Location;
    using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
    {
        zip.CreateEntryFromFile(Path.ChangeExtension(assembly, ".exe"), executable);
        zip.CreateEntryFromFile(assembly, "CRS.Desktop.Wpf.dll");
        foreach (var file in new[] { assembly, Path.ChangeExtension(assembly, ".deps.json"),
            Path.ChangeExtension(assembly, ".runtimeconfig.json"), typeof(UpgradeFiles).Assembly.Location,
            Path.Combine(AppContext.BaseDirectory, "CRS.Update.Core.dll") })
            zip.CreateEntryFromFile(file, Path.GetFileName(file));
    }
    var digest = UpgradeFiles.Hash(archive);
    DesktopPackageInstaller.InstallAt(archive, digest, version, root, programs);
    var active = Read(root);
    var marker = Path.Combine(UpgradeFiles.TransactionProgramRoot(root, active.TransactionId), "startup.json");
    Check(!File.Exists(marker), "提交不能替代启动确认");
    using var child = Process.Start(new ProcessStartInfo(Path.Combine(root, version, executable), "--ready-child")
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
    }) ?? throw new Exception("未启动测试宿主");
    try
    {
        Check(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) == "ready", "宿主信号不可用");
        DesktopPackageInstaller.InstallAt(archive, digest, version, root, programs);
        using var proof = JsonDocument.Parse(File.ReadAllBytes(marker));
        Check(proof.RootElement.GetProperty("ProcessId").GetInt32() == child.Id &&
            proof.RootElement.GetProperty("TransactionId").GetGuid() == active.TransactionId,
            "安装器未绑定真实运行进程与安装事务");
    }
    finally
    {
        child.StandardInput.Close();
        if (!child.WaitForExit(5000)) { child.Kill(); await child.WaitForExitAsync(); }
    }
    Check(child.ExitCode == 0, "测试宿主异常退出");
    Console.WriteLine("PASS 受保护安装目录、跨进程租约、管道和安装事务启动凭据。");
}

string CreateFixture(string parent, string name)
{
    var fixture = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
    var (root, programs, archive) = Paths(fixture);
    var old = Directory.CreateDirectory(Path.Combine(root, "7.1.1")).FullName;
    Directory.CreateDirectory(programs);
    var host = Environment.ProcessPath ?? throw new Exception("Missing test process.");
    File.Copy(host, Path.Combine(old, executable));
    DesktopPackageInstaller.UpdateStartMenuShortcut(Path.Combine(old, executable), programs);
    using var zip = ZipFile.Open(archive, ZipArchiveMode.Create);
    zip.CreateEntryFromFile(host, executable);
    zip.CreateEntryFromFile(typeof(DesktopPackageInstaller).Assembly.Location, "CRS.Desktop.Wpf.dll");
    using var writer = new StreamWriter(zip.CreateEntry("plugin.dat").Open());
    writer.Write("verified fixture payload");
    return fixture;
}

static InstallationJournalEntry Read(string root) =>
    new JsonInstallationJournal(root, "desktop-installation.json").ReadAsync(default).GetAwaiter().GetResult()
    ?? throw new Exception("Desktop journal missing.");

static async Task CrashChild(string fixture, string command, string boundary)
{
    var host = Environment.ProcessPath ?? throw new Exception("Missing test process.");
    var start = new ProcessStartInfo(host) { UseShellExecute = false };
    if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(DesktopPackageInstaller).Assembly.Location);
    start.ArgumentList.Add(command);
    start.ArgumentList.Add(fixture);
    start.ArgumentList.Add(boundary);
    using var process = Process.Start(start) ?? throw new Exception("Cannot launch fixture.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    try { await process.WaitForExitAsync(timeout.Token); }
    finally
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }
    Check(process.ExitCode == 79, "Child did not reach " + boundary + "; exit " + process.ExitCode);
}

static void Reject(Action action)
{
    try { action(); }
    catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException) { return; }
    throw new Exception("Unsafe Desktop operation was accepted.");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
