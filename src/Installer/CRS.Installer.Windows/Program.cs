using System.ServiceProcess;
using System.Security.Principal;
using System.Text.Json;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Windows.Installation;
using CRS.Installer.Windows.Services;
using CRS.Update.Agent;

if (args is ["--update-agent"])
{
    using var agent = new PluginUpdateAgent(RunWithDeploymentMutex);
    ServiceBase.Run(agent);
    return;
}

using var progress = InstallationProgress.Extract(ref args);
try
{
    var maintenance = new WindowsDirectoryMaintenance(false);
    if (args is ["maintenance-cleanup", ..])
    {
        maintenance.Run(args, health: async () =>
        {
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"CRS","Background","CRS.Worker.Service.exe");
            new WindowsServiceManager().VerifyRegistration(exe);
            using var controller = new ServiceController(WindowsServiceManager.DefaultServiceName);
            if (controller.Status != ServiceControllerStatus.Running) throw new IOException("服务未运行。");
            await new WindowsFirstInstallPlatform().WaitForHealthAsync(exe,TimeSpan.FromSeconds(30),default);
        });
        return;
    }
    var options = ParseArgs(args);
    if (progress is not null && options.Command is not ("deploy" or "install" or "upgrade"))
        throw new ArgumentException("Progress is supported for deploy, install and upgrade.");
    // Every mutating command records an advisory heartbeat. It never changes the transaction path.
    using var silent = progress is null && WindowsInstallerActivity.Mutating(options.Command) ? InstallationProgress.Silent() : null;
    var tracked = progress ?? silent;
    if (WindowsInstallerActivity.Mutating(options.Command)) tracked?.Track(WindowsInstallerActivity.Start(options.Command));
    progress?.Report(InstallationProgressStage.Checking);
    switch (options.Command)
    {
        case "status": await ShowStatusAsync(options); break;
        case "diagnostics": await ShowDiagnosticsAsync(); break;
        case "verify": await VerifyPackageAsync(options); break;
        case "install": await InstallAsync(options, tracked); break;
        case "recover-first-install": RecoverFirstInstall(options, tracked); break;
        case "deploy": Deploy(options, tracked); break;
        case "deploy-archive": case "upgrade-signed": case "plugin-archive": DeployArchive(options, tracked); break;
        case "uninstall": case "cold-enter": case "cold-resume": Maintain(options, tracked); break;
        case "upgrade": case "recover": case "recover-plugin": await UpgradeOrRecoverAsync(options, tracked); break;
        case "help": case "--help": case "-h": PrintHelp(); break;
        default: PrintHelp(); Environment.ExitCode = 2; break;
    }
    if (Environment.ExitCode == 0)
    {
        if (options.Command == "uninstall") maintenance.Register(remove:true);
        else if (options.Command is "deploy" or "install" or "upgrade" or "recover-first-install" or "upgrade-signed" ||
            (options.Command is "deploy-archive" or "plugin-archive" && options.Get("--verify-only") is null) ||
            (options.Command is "recover" or "recover-plugin" && options.Positionals.FirstOrDefault() is not (null or "Status")))
            maintenance.Register();
        progress?.Report(InstallationProgressStage.Completed);
    }
}
catch (Exception ex)
{
    progress?.Report(InstallationProgressStage.Failed);
    WriteJson(InstallationFailure.From(ex));
    if (Environment.ExitCode == 0) Environment.ExitCode = 1;
}

static async Task ShowStatusAsync(Arguments options)
{
    var program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background");
    var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
    static string ReadStatus(string name)
    {
        try
        {
            var state = new WindowsServiceManager().GetRegistrationState(name);
            return state == WorkerServiceRegistrationState.Missing ? "NotInstalled" : state.ToString();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5) { return "AccessDenied"; }
    }

    var journal = await new LegacyUpgradeJournalReader().ReadAsync(data);
    var manifestPath = Path.Combine(program, "release.json");
    string? manifestHash = File.Exists(manifestPath)
        ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(manifestPath)))
        : null;
    WriteJson(new { Success = true, ReadOnly = true, ServiceName = "CRSBackgroundService",
        ServiceStatus = ReadStatus(WindowsServiceManager.DefaultServiceName),
        UpdateAgentStatus = ReadStatus(CRS.Update.Contracts.PluginActivationRequest.Service),
        ProgramDirectory = program, DataDirectory = data,
        InstalledManifestSha256 = manifestHash, UpgradeJournal = journal,
        RecoveryCacheDirectory = WindowsRecoveryCache.Root, RecoveryCacheManifestSha256 = WindowsRecoveryCache.Entries(),
        InstallerActivity = WindowsInstallerActivity.Read() });
}

static async Task ShowDiagnosticsAsync()
{
    var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    var workerData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
    var workerProgram = Path.Combine(programFiles, "CRS", "Background");
    var desktopRoot = Path.Combine(programFiles, "CRS", "Desktop");
    var report = await new InstallationDiagnosticsReader().ReadAsync(workerData, desktopRoot);
    var directoryAudit = await new InstallationDirectoryAuditReader().ReadAsync(workerProgram, workerData, desktopRoot);
    WriteJson(new
    {
        Success = true,
        ReadOnly = true,
        report.GeneratedAtUtc,
        report.HasUnresolvedTransactions,
        report.Transactions,
        report.Errors,
        DirectoryAudit = directoryAudit,
        RecoveryNote = "诊断命令只读，不会自动执行恢复或清理。UnknownKeep、UnresolvedKeep、Incomplete 和 TerminalNeedsRetentionReview 均不是删除授权；须结合回执、进程/服务占用和恢复策略人工判定。"
    });
    if (directoryAudit.HasUnknownOrUnresolved) Environment.ExitCode = 2;
}

static async Task InstallAsync(Arguments options, InstallationProgress? progress = null)
{
    if (!OperatingSystem.IsWindows())
        throw new PlatformNotSupportedException("Worker installation requires Windows.");
    using (var identity = WindowsIdentity.GetCurrent())
    {
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Run CRS.Installer.Windows.exe from an elevated Administrator session.");
    }

    var package = options.Positionals.FirstOrDefault() ?? throw new ArgumentException("install requires a package directory.");
    var expectedHash = options.Get("--manifest-sha256") ?? throw new ArgumentException("install requires --manifest-sha256 from a trusted source.");
    if (options.Get("--program") is not null || options.Get("--data") is not null) throw new ArgumentException("Production paths are fixed.");
    var program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background");
    CRS.Update.RunnerRestartGuard.RequireClear(program);
    var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
    var journal = new JsonInstallationJournal(data);
    var log = new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl"));
    var coordinator = new FirstInstallCoordinator(new WorkerPackageVerifier(), journal,
        new WindowsFirstInstallPlatform(progress), log, progress);
    var result = await coordinator.InstallAsync(package, expectedHash, program, data);
    WriteJson(new { Success = true, ReadOnly = false, Transaction = result });
}


static void Deploy(Arguments options, InstallationProgress? progress)
{
    using var identity = WindowsIdentity.GetCurrent();
    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        throw new UnauthorizedAccessException("Run from an elevated Administrator session.");
    var registerManager = options.Get("--register-manager");
    var repairFromVersion = options.Get("--repair-from-version");
    var recoverRetainedData = options.Get("--recover-retained-data");
    if (options.Get("--manifest-sha256") is not { } digest || options.Values.Count != 1 + (registerManager is null ? 0 : 1) + (repairFromVersion is null ? 0 : 1) + (recoverRetainedData is null ? 0 : 1) ||
        (recoverRetainedData is not null && (recoverRetainedData != "true" || repairFromVersion is not null)) ||
        (registerManager is not null && registerManager != "true"))
        throw new ArgumentException("部署需要可信清单摘要，--register-manager 只接受 true。");
    RunWithDeploymentMutex(() =>
    {
        DeployAsync(options.Positionals.Single(), digest, registerManager is not null, progress, repairFromVersion, recoverRetainedData is not null).GetAwaiter().GetResult();
        if (registerManager is not null) new WindowsServiceManager().EnsureAgent();
        RefreshRecoveryCache();
    });
}

static void RefreshRecoveryCache() => WindowsRecoveryCache.Refresh(
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background"),
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background"));

static void RunWithDeploymentMutex(Action action)
{
    // 与旧部署入口共用互斥锁。获取和释放必须由同一线程完成。
    // A SYSTEM maintenance process can temporarily own an inaccessible named object.
    // Retry only opening the lock, never the transaction or a failed permission check inside it.
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    var budget = TimeSpan.FromSeconds(10);
    Mutex handle;
    while (true)
    {
        try
        {
            handle = new Mutex(false, @"Global\CRS.WorkerWindowsDeployment");
            break;
        }
        catch (UnauthorizedAccessException) when (elapsed.Elapsed < budget)
        {
            Thread.Sleep(200);
        }
    }
    using var mutex = handle;
    bool acquired;
    try { acquired = mutex.WaitOne(TimeSpan.FromMilliseconds(Math.Max(0, (budget - elapsed.Elapsed).TotalMilliseconds))); }
    catch (AbandonedMutexException) { acquired = true; }
    if (!acquired)
        throw new InvalidOperationException("Another Windows Worker deployment is in progress.");
    try { action(); }
    finally { mutex.ReleaseMutex(); }
}

static void DeployArchive(Arguments options, InstallationProgress? progress)
{
    using var identity = WindowsIdentity.GetCurrent();
    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        throw new UnauthorizedAccessException("请以管理员身份运行安装管理器。");
    RunWithDeploymentMutex(() =>
    {
        DeployArchiveAsync(options, progress).GetAwaiter().GetResult();
        if (options.Get("--verify-only") is null) RefreshRecoveryCache();
    });
}

static void Maintain(Arguments options, InstallationProgress? progress)
{
    using var identity = WindowsIdentity.GetCurrent();
    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        throw new UnauthorizedAccessException("请以管理员身份运行安装管理器。");
    var uninstall = options.Command == "uninstall";
    var digest = options.Get("--manifest-sha256");
    if (options.Positionals.Count != 0 || options.Values.Count != (uninstall ? 0 : 1) ||
        (!uninstall && (digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigit))))
        throw new ArgumentException("维护命令参数无效，冷恢复需要已安装发行的可信清单摘要。");
    RunWithDeploymentMutex(() => WindowsWorkerMaintenance.ExecuteAsync(options.Command, digest, progress).GetAwaiter().GetResult());
}

static async Task DeployArchiveAsync(Arguments options, InstallationProgress? progress)
{
    var archive = options.Positionals.Single();
    var digest = options.Get("--archive-sha256") ?? throw new ArgumentException("缺少可信压缩包 SHA-256。");
    var signed = options.Command == "upgrade-signed";
    var plugin = options.Get("--plugin");
    var verifyOnly = options.Get("--verify-only");
    var registerManager = options.Get("--register-manager");
    var allowed = options.Command switch
    {
        "upgrade-signed" => new[] { "--archive-sha256", "--version", "--desktop-protocol" },
        "plugin-archive" => new[] { "--archive-sha256", "--plugin", "--verify-only" },
        _ => new[] { "--archive-sha256", "--verify-only", "--register-manager" }
    };
    if (options.Values.Keys.Any(key => !allowed.Contains(key, StringComparer.OrdinalIgnoreCase)) ||
        (options.Command == "plugin-archive" && CRS.Update.Core.PluginRegistry.FindWorker(plugin) is null) ||
        (verifyOnly is not null && verifyOnly != "true") ||
        (registerManager is not null && (registerManager != "true" || verifyOnly is not null)))
        throw new ArgumentException("压缩包命令参数无效。");

    var program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background");
    var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
    using var staged = new WindowsWorkerArchive();
    Environment.ExitCode = 2;
    progress?.Report(InstallationProgressStage.Verifying);
    var candidate = await staged.PrepareAsync(archive, digest, plugin, program, data);
    Action<PackageVerificationResult, WorkerUpgradeRecord?>? verifyPrevious = null;
    if (signed)
    {
        var publisher = WindowsWorkerArchive.ReadPublisher();
        WindowsWorkerArchive.VerifyPublisher(candidate, publisher);
        using var release = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(staged.Package, "release.json")));
        if (candidate.Manifest!.Version != options.Get("--version") ||
            !int.TryParse(options.Get("--desktop-protocol"), out var protocol) || protocol <= 0 ||
            release.RootElement.GetProperty("desktopProtocol").GetInt32() != protocol)
            throw new InvalidDataException("签名发行的版本或桌面协议不符。");
        verifyPrevious = (previous, journal) =>
        {
            if (previous.Manifest!.Development && journal is { Stage: "Committed" or "RolledBack" } &&
                !File.Exists(UpgradeFiles.Child(program, "release.json.p7s")))
                return;
            if (previous.Manifest.Development)
                throw new InvalidDataException("当前开发包缺少已确认维护记录。");
            WindowsWorkerArchive.VerifyPublisher(previous, publisher);
        };
    }
    Environment.ExitCode = 1;
    if (verifyOnly is not null)
        WriteJson(new { Success = true, ReadOnly = true, candidate.ManifestSha256, candidate.Manifest!.Version });
    else if (plugin is not null || signed)
    {
        var coordinator = new UpgradeCoordinator(new WindowsUpgradePlatform(progress), new WorkerPackageVerifier(),
            verifyPrevious: verifyPrevious, progress: progress);
        var result = await coordinator.UpgradeAsync(staged.Package, candidate.ManifestSha256, program, data,
            TimeSpan.FromSeconds(420), plugin);
        WriteJson(new { Success = true, Transaction = result });
    }
    else
    {
        await DeployAsync(staged.Package, candidate.ManifestSha256, registerManager is not null, progress);
        if (registerManager is not null) new WindowsServiceManager().EnsureAgent();
    }
    Environment.ExitCode = 0;
}

static async Task DeployAsync(string package, string digest, bool registerManager = false, InstallationProgress? progress = null,
    string? repairFromVersion = null, bool recoverRetainedData = false)
{
    var services = new WindowsServiceManager();
    var program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background");
    CRS.Update.RunnerRestartGuard.RequireClear(program);
    var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
    var platform = new WindowsFirstInstallPlatform(progress);
    var verifier = new WorkerPackageVerifier();
    var firstJournal = new JsonInstallationJournal(data);
    var first = await firstJournal.ReadAsync(default);
    var serviceExists = services.Exists();
    if (first is { Stage: not (InstallationStage.Committed or InstallationStage.RolledBack) })
    {
        progress?.Report(InstallationProgressStage.Verifying);
        var verified = await verifier.VerifyAsync(package, digest);
        if (!verified.IsValid || verified.Manifest is not { Development: false })
            throw new InvalidDataException("Worker recovery requires a verified production release.");
        if (first.IsRepair && FirstInstallCoordinator.CanRecover(first) &&
            !UpgradeFiles.Equal(first.CandidateManifestSha256, digest))
        {
            var repairCoordinator = new FirstInstallCoordinator(verifier, firstJournal, platform,
                new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl")), progress);
            // Before any download, reject conflicting upgrade or cold holds; recovery rechecks under its lease.
            var pendingUpgrade = await new WorkerUpgradeJournalStore(data).ReadAsync();
            if (pendingUpgrade is { Stage: not ("Committed" or "RolledBack") } ||
                InstallationStateDetector.PathExists(UpgradeFiles.Child(data, "maintenance/cold-recovery.json")))
                throw new InvalidOperationException("An unresolved Worker maintenance operation requires recovery.");
            await RepairThenUpgradeAsync(package, digest, verified, first.CandidateVersion, first.CandidateManifestSha256,
                program, data, registerManager, progress, baseline => repairCoordinator.RecoverAsync(program, data,
                    first.TransactionId, first.Stage, baseline.PackageDirectory, baseline.ManifestSha256));
            return;
        }
        if (!FirstInstallCoordinator.CanRecover(first) || !UpgradeFiles.Equal(first.CandidateManifestSha256, digest))
            throw new InvalidOperationException($"Unresolved Worker installation/repair requires the original trusted release {first.CandidateVersion}.");
        if (registerManager) WindowsManagerRegistration.Register(AppContext.BaseDirectory);
        var coordinator = new FirstInstallCoordinator(verifier, firstJournal, platform,
            new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl")), progress);
        var recovered = await coordinator.RecoverAsync(program, data, first.TransactionId, first.Stage, package, digest);
        WriteJson(new { Success = true, Action = first.IsRepair ? "InstallationRepairRecovered" : "FirstInstallRecovered", Transaction = recovered });
        return;
    }

    var upgradeJournal = await new WorkerUpgradeJournalStore(data).ReadAsync();
    var confirmed = InstallationRepairCoordinator.ConfirmedRelease(first, upgradeJournal);
    var programExists = InstallationStateDetector.PathExists(program);
    progress?.Report(InstallationProgressStage.Verifying);
    var installed = programExists ? await verifier.VerifyAsync(program, confirmed?.Digest) : null;
    var state = InstallationStateDetector.Classify(serviceExists, programExists,
        installed is { IsValid: true }, false, confirmed is not null);
    if (recoverRetainedData && first is null && upgradeJournal is null && !programExists &&
        InstallationRepairCoordinator.HasRetainedData(data))
    {
        var coordinator = new FirstInstallCoordinator(verifier, firstJournal, platform,
            new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl")), progress);
        var recovered = await coordinator.RepairAsync(package, digest, program, data, disasterRecovery: true);
        if (registerManager) WindowsManagerRegistration.Register(AppContext.BaseDirectory);
        WriteJson(new { Success = true, Action = "RetainedDataDisasterRecovery", Transaction = recovered });
        return;
    }
    if (repairFromVersion is not null && first is null && upgradeJournal is null && !programExists &&
        InstallationRepairCoordinator.HasRetainedData(data))
    {
        if (!Version.TryParse(repairFromVersion, out var originalVersion) || originalVersion.Build < 0 ||
            originalVersion.Revision >= 0 || originalVersion.ToString(3) != repairFromVersion)
            throw new InvalidDataException("Confirm the original Worker version in major.minor.patch format.");
        if (InstallationStateDetector.PathExists(UpgradeFiles.Child(data, "maintenance/cold-recovery.json")))
            throw new InvalidOperationException("Cold recovery hold is active.");
        if (serviceExists) services.VerifyRegistration(UpgradeFiles.Child(program, "CRS.Worker.Service.exe"), requireAutomatic: false);
        var candidate = await verifier.VerifyAsync(package, digest);
        if (!candidate.IsValid || candidate.Manifest is not { Development: false } manifest ||
            originalVersion > Version.Parse(manifest.Version))
            throw new InvalidDataException("Recovery requires a verified setup at or above the confirmed original version.");
        var coordinator = new FirstInstallCoordinator(verifier, firstJournal, platform,
            new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl")), progress);
        using var archive = new WindowsWorkerArchive();
        var baseline = candidate;
        if (repairFromVersion != manifest.Version)
        {
            progress?.ReportVersions(repairFromVersion, manifest.Version);
            baseline = await WorkerRecoveryCache.ResolveBaselineAsync(program, repairFromVersion, null, allowInstalled: false,
                WindowsRecoveryCache.Create(), archive.CopyRepairBaselineAsync,
                () => archive.DownloadAdministratorConfirmedBaselineAsync(repairFromVersion), source => ReportBaselineSource(progress, source));
            ReleaseUpgradePolicy.Check(baseline, candidate, null);
        }
        var repaired = await coordinator.RepairAsync(baseline.PackageDirectory, baseline.ManifestSha256,
            program, data, administratorConfirmedOriginalRelease: true);
        if (repairFromVersion != manifest.Version)
        {
            var repairedUpgrade = await new UpgradeCoordinator(new WindowsUpgradePlatform(progress), verifier, progress: progress)
                .UpgradeAsync(package, digest, program, data, TimeSpan.FromSeconds(420));
            if (registerManager) WindowsManagerRegistration.Register(AppContext.BaseDirectory);
            WriteJson(new { Success = true, Action = "InstallationRepairedAndUpgraded", Transaction = repairedUpgrade });
        }
        else
        {
            if (registerManager) WindowsManagerRegistration.Register(AppContext.BaseDirectory);
            WriteJson(new { Success = true, Action = "InstallationRepaired", Transaction = repaired });
        }
        return;
    }
    if (state == InstalledProgramState.New)
    {
        // Both SCM and the program tree may have been deleted. A surviving service
        // key is evidence of an old installation, not authorization to initialize
        // its data under an arbitrary new release without a trusted baseline.
        if (InstallationRepairCoordinator.HasRetainedData(data))
            throw new InvalidOperationException("Worker data survives but no confirmed release was found. Confirm the original Worker version with --repair-from-version or restore the trusted installation/upgrade journal; existing data has not been changed.");
        var candidate = await verifier.VerifyAsync(package, digest);
        if (!candidate.IsValid || candidate.Manifest is not { Development: false })
            throw new InvalidDataException("First-install deployment requires a verified production release.");
        if (registerManager) WindowsManagerRegistration.Register(AppContext.BaseDirectory);
        await InstallAsync(new Arguments("install", new Dictionary<string, string> { ["--manifest-sha256"] = digest }, [package]), progress);
        return;
    }
    // An identical release without a journal must also rebuild its durable baseline,
    // even if the service runs; otherwise a later deletion would lose all evidence.
    if (state == InstalledProgramState.Healthy && UpgradeFiles.Equal(installed!.ManifestSha256, digest))
    {
        using var controller = new ServiceController(WindowsServiceManager.DefaultServiceName);
        if (confirmed is null || controller.Status != ServiceControllerStatus.Running) state = InstalledProgramState.RepairRequired;
    }
    if (state == InstalledProgramState.RepairRequired)
    {
        var coordinator = new FirstInstallCoordinator(verifier, firstJournal, platform,
            new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl")), progress);
        var baselineIdentity = confirmed ?? InstallationRepairCoordinator.SurvivingManifest(program);
        if (baselineIdentity is { } previous && !UpgradeFiles.Equal(previous.Digest, digest))
        {
            var candidate = await verifier.VerifyAsync(package, digest);
            if (InstallationStateDetector.PathExists(UpgradeFiles.Child(data, "maintenance/cold-recovery.json")))
                throw new InvalidOperationException("Cold recovery hold is active.");
            if (serviceExists) services.VerifyRegistration(UpgradeFiles.Child(program, "CRS.Worker.Service.exe"), requireAutomatic: false);
            await RepairThenUpgradeAsync(package, digest, candidate, previous.Version, previous.Digest, program, data,
                registerManager, progress, baseline => coordinator.RepairAsync(baseline.PackageDirectory,
                    baseline.ManifestSha256, program, data), requirePublishedBaseline: confirmed is null);
            return;
        }
        var repaired = await coordinator.RepairAsync(package, digest, program, data);
        if (registerManager) WindowsManagerRegistration.Register(AppContext.BaseDirectory);
        WriteJson(new { Success = true, Action = "InstallationRepaired", Transaction = repaired });
        return;
    }

    var executable = Path.Combine(program, "CRS.Worker.Service.exe");
    var activeManifest = Path.Combine(program, "release.json");
    if (!UpgradeFiles.Equal(UpgradeFiles.Hash(activeManifest), digest))
    {
        var upgraded = await new UpgradeCoordinator(new WindowsUpgradePlatform(progress), verifier, progress: progress)
            .UpgradeAsync(package, digest, program, data, TimeSpan.FromSeconds(420));
        progress?.Report(InstallationProgressStage.Finalizing);
        if (registerManager) WindowsManagerRegistration.Register(AppContext.BaseDirectory);
        WriteJson(new { Success = true, Action = "Upgraded", Transaction = upgraded });
        return;
    }
    progress?.Report(InstallationProgressStage.Verifying);
    var repeatedCandidate = await verifier.VerifyAsync(package, digest);
    if (!repeatedCandidate.IsValid || repeatedCandidate.Manifest is not { Development: false })
        throw new InvalidDataException("The repeated deployment requires a verified production release.");
    services.VerifyRegistration(executable);
    progress?.Report(InstallationProgressStage.PausingCleanup);
    await new WindowsUpgradePlatform(progress).PauseCleanupAsync(program, CancellationToken.None);
    await using (await platform.AcquireMaintenanceLockAsync(data, CancellationToken.None))
    {
        var installation = await new JsonInstallationJournal(data).ReadAsync(default);
        var upgrade = await new WorkerUpgradeJournalStore(data).ReadAsync();
        if (installation is { Stage: not (InstallationStage.Committed or InstallationStage.RolledBack) } ||
            upgrade is { Stage: not ("Committed" or "RolledBack") } ||
            File.Exists(Path.Combine(data, "maintenance", "cold-recovery.json")))
            throw new InvalidOperationException("An unresolved Worker maintenance operation requires recovery.");

        var manifest = Path.Combine(program, "release.json");
        var activeDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(manifest)));
        if (string.Equals(activeDigest, digest, StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report(InstallationProgressStage.Verifying);
            var confirmedDigest = upgrade?.Stage == "RolledBack" ? upgrade.PreviousReleaseHash : upgrade?.CandidateReleaseHash;
            var candidate = await verifier.VerifyAsync(package, digest);
            var active = await verifier.VerifyAsync(program, digest);
            if (!candidate.IsValid || candidate.Manifest is not { Development: false } || !active.IsValid ||
                (confirmedDigest is not null && !string.Equals(confirmedDigest, digest, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The repeated deployment does not match a verified, confirmed Worker release.");
            progress?.ReportVersions(candidate.Manifest.Version, candidate.Manifest.Version);
            services.VerifyRegistration(executable);
            using var controller = new ServiceController(WindowsServiceManager.DefaultServiceName);
            if (controller.Status != ServiceControllerStatus.Running)
                throw new InvalidOperationException("The installed Worker service is stopped.");
            progress?.Report(InstallationProgressStage.CheckingHealth);
            await platform.WaitForHealthAsync(executable, TimeSpan.FromSeconds(45), CancellationToken.None);
            progress?.Report(InstallationProgressStage.Finalizing);
            if (registerManager) WindowsManagerRegistration.Register(AppContext.BaseDirectory);
            WriteJson(new { Success = true, Action = "AlreadyInstalled", ManifestSha256 = activeDigest });
            return;
        }
    }
    var result = await new UpgradeCoordinator(new WindowsUpgradePlatform(progress), verifier, progress: progress)
        .UpgradeAsync(package, digest, program, data, TimeSpan.FromSeconds(420));
    progress?.Report(InstallationProgressStage.Finalizing);
    if (registerManager) WindowsManagerRegistration.Register(AppContext.BaseDirectory);
    WriteJson(new { Success = true, Action = "Upgraded", Transaction = result });
}

static async Task RepairThenUpgradeAsync(string package, string digest, PackageVerificationResult candidate,
    string previousVersion, string previousDigest, string program, string data, bool registerManager,
    InstallationProgress? progress, Func<PackageVerificationResult, Task<InstallationJournalEntry>> repair,
    bool requirePublishedBaseline = false)
{
    if (!candidate.IsValid || candidate.Manifest is not { Development: false } manifest ||
        Version.Parse(manifest.Version) <= Version.Parse(previousVersion) ||
        !manifest.SupportsUpgradeFrom(previousVersion))
        throw new InvalidDataException($"Worker repair needs the original verified {previousVersion} release; the supplied package does not support upgrading from it.");
    progress?.ReportVersions(previousVersion, manifest.Version);
    using var archive = new WindowsWorkerArchive();
    // A surviving manifest without a journal only names a release. The cache holds journal-confirmed
    // releases, so it may stand in for the published copy; the unconfirmed program tree may not.
    var baseline = await WorkerRecoveryCache.ResolveBaselineAsync(program, previousVersion, previousDigest,
        allowInstalled: !requirePublishedBaseline, WindowsRecoveryCache.Create(), archive.CopyRepairBaselineAsync,
        () => archive.DownloadRepairBaselineAsync(previousVersion, previousDigest), source => ReportBaselineSource(progress, source));
    ReleaseUpgradePolicy.Check(baseline, candidate, null);
    await repair(baseline);
    // The exact old generation is now healthy; normal upgrade still takes a snapshot and enforces migration gates.
    var result = await new UpgradeCoordinator(new WindowsUpgradePlatform(progress), new WorkerPackageVerifier(), progress: progress)
        .UpgradeAsync(package, digest, program, data, TimeSpan.FromSeconds(420));
    if (registerManager) WindowsManagerRegistration.Register(AppContext.BaseDirectory);
    WriteJson(new { Success = true, Action = "InstallationRepairedAndUpgraded", Transaction = result });
}

static void ReportBaselineSource(InstallationProgress? progress, string source)
{
    Console.Error.WriteLine("Worker 修复基线来源：" + source);
    progress?.Report(source == "PublishedRelease" ? InstallationProgressStage.DownloadingRepairBaseline
        : InstallationProgressStage.VerifyingPayload);
}

static void RecoverFirstInstall(Arguments options, InstallationProgress? progress)
{
    using var identity = WindowsIdentity.GetCurrent();
    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        throw new UnauthorizedAccessException("Run from an elevated Administrator session.");
    if (options.Positionals.Count != 0 || options.Values.Count != 2 ||
        !Guid.TryParseExact(options.Get("--transaction-id"), "N", out var id) ||
        !Enum.TryParse<InstallationStage>(options.Get("--expected-stage"), false, out var stage) ||
        !Enum.IsDefined(stage))
        throw new ArgumentException("recover-first-install requires --transaction-id <id> --expected-stage <stage>.");

    RunWithDeploymentMutex(() =>
    {
        var program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background");
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
        var coordinator = new FirstInstallCoordinator(new WorkerPackageVerifier(), new JsonInstallationJournal(data),
            new WindowsFirstInstallPlatform(progress), new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl")), progress);
        var result = coordinator.RecoverAsync(program, data, id, stage).GetAwaiter().GetResult();
        WriteJson(new { Success = true, Action = "FirstInstallRecovered", Transaction = result });
    });
}

static async Task UpgradeOrRecoverAsync(Arguments options, InstallationProgress? progress)
{
    var program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background");
    var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
    var pluginRecovery = options.Command == "recover-plugin";
    var recovery = options.Command == "recover" || pluginRecovery;
    var recoveryPlugin = options.Get("--plugin");
    if (pluginRecovery && (!PluginRecoveryScope.Supported(recoveryPlugin) ||
        !Guid.TryParseExact(options.Get("--transaction-id"), "N", out _) || string.IsNullOrWhiteSpace(options.Get("--expected-stage"))))
        throw new ArgumentException("recover-plugin requires --plugin, --transaction-id and --expected-stage.");
    var action = UpgradeRecoveryAction.Status;
    if (recovery && (!Enum.TryParse(options.Positionals.SingleOrDefault() ?? "Status", true, out action) || !Enum.IsDefined(action)))
        throw new ArgumentException("Unknown recovery action.");
    var readOnly = recovery && action == UpgradeRecoveryAction.Status;
    if (!readOnly)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Run from an elevated Administrator session.");
    }
    var allowed = pluginRecovery ? new[] { "--startup-timeout-seconds", "--transaction-id", "--expected-stage", "--plugin" } :
        recovery ? new[] { "--startup-timeout-seconds", "--transaction-id", "--expected-stage" } :
        new[] { "--startup-timeout-seconds", "--manifest-sha256", "--plugin-update" };
    if (options.Values.Keys.Any(x => !allowed.Contains(x, StringComparer.OrdinalIgnoreCase)))
        throw new ArgumentException("Unknown option; production paths are fixed.");
    var timeout = TimeSpan.FromSeconds(int.Parse(options.Get("--startup-timeout-seconds") ?? "300"));
    var upgradeJournal = new WorkerUpgradeJournalStore(data);
    var installerLog = new InstallerLog(Path.Combine(data, "maintenance", "installer.jsonl"));
    var coordinator = new UpgradeCoordinator(new WindowsUpgradePlatform(progress), new WorkerPackageVerifier(), stage =>
    {
        var record = upgradeJournal.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
        Guid? transactionId = Guid.TryParse(record?.Id, out var parsed) ? parsed : null;
        installerLog.WriteAsync("Information", "WorkerUpgrade" + stage, transactionId,
            new Dictionary<string, object?> { ["stage"] = stage, ["candidateVersion"] = record?.CandidateVersion },
            CancellationToken.None).GetAwaiter().GetResult();
    }, progress: progress);
    var result = recovery
        ? await coordinator.RecoverAsync(program, data, action, timeout,
            expectedTransactionId: options.Get("--transaction-id"), expectedStage: options.Get("--expected-stage"), expectedPluginId: recoveryPlugin)
        : await coordinator.UpgradeAsync(options.Positionals.Single(), options.Get("--manifest-sha256") ??
            throw new ArgumentException("upgrade requires an independently trusted manifest digest."), program, data, timeout,
            options.Get("--plugin-update"));
    if (!readOnly)
    {
        // The transaction has already finished. A concurrent deployment refreshes the cache itself.
        try { RunWithDeploymentMutex(RefreshRecoveryCache); }
        catch (InvalidOperationException) { Console.Error.WriteLine("Worker 本地恢复缓存留待正在进行的部署更新。"); }
    }
    WriteJson(new { Success = true, ReadOnly = readOnly, Transaction = result });
}

static async Task VerifyPackageAsync(Arguments options)
{
    var package = options.Positionals.FirstOrDefault() ?? throw new ArgumentException("verify requires a package directory.");
    var expectedHash = options.Get("--manifest-sha256") ?? throw new ArgumentException("verify requires --manifest-sha256 from a trusted source.");
    var result = await new WorkerPackageVerifier().VerifyAsync(package, expectedHash);
    WriteJson(new { Success = result.IsValid, ReadOnly = true,
        IntegrityVerifiedAgainstTrustedManifestDigest = result.IsValid, PublisherAuthenticityVerified = false,
        result.PackageDirectory, result.ManifestSha256, result.Manifest, result.VerifiedFiles, result.Errors });
    if (!result.IsValid) Environment.ExitCode = 1;
}

static void PrintHelp() => Console.WriteLine("""
CRS Installer Windows
  CRS.Installer.Windows.exe status
  CRS.Installer.Windows.exe verify <package-directory> --manifest-sha256 <trusted-sha256>
  CRS.Installer.Windows.exe install <package-directory> --manifest-sha256 <trusted-sha256>
  CRS.Installer.Windows.exe deploy <package-directory> --manifest-sha256 <trusted-sha256> [--repair-from-version <original-version> | --recover-retained-data true]
  CRS.Installer.Windows.exe deploy-archive <archive> --archive-sha256 <trusted-sha256> [--verify-only true | --register-manager true]
  CRS.Installer.Windows.exe upgrade-signed <archive> --archive-sha256 <trusted-sha256> --version <version> --desktop-protocol <number>
  CRS.Installer.Windows.exe plugin-archive <archive> --archive-sha256 <trusted-sha256> --plugin <id> [--verify-only true]
  CRS.Installer.Windows.exe uninstall
  CRS.Installer.Windows.exe cold-enter --manifest-sha256 <trusted-sha256>
  CRS.Installer.Windows.exe cold-resume --manifest-sha256 <trusted-sha256>
  CRS.Installer.Windows.exe upgrade <package-directory> --manifest-sha256 <trusted-sha256> [--plugin-update <id>]
  CRS.Installer.Windows.exe recover <Status|RetryCandidate|RestorePrevious|ResumeConfirmed>
  CRS.Installer.Windows.exe recover-plugin <Status|RetryCandidate|RestorePrevious|ResumeConfirmed> --plugin <id> --transaction-id <id> --expected-stage <stage>
  CRS.Installer.Windows.exe recover-first-install --transaction-id <id> --expected-stage <stage>
status and verify are read-only. install performs a first-install transaction and refuses existing services or program directories.
The verify command checks integrity against an independently trusted release.json digest;
it does not verify publisher authenticity.
""");

static void WriteJson<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));

static Arguments ParseArgs(string[] args)
{
    if (args.Length == 0) return new Arguments("help", new Dictionary<string,string>(), []);
    var values = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
    var positional = new List<string>();
    for (var i=1;i<args.Length;i++)
    {
        if (args[i].StartsWith("--", StringComparison.Ordinal))
        {
            if (i+1>=args.Length || args[i+1].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"Missing value for {args[i]}.");
            values[args[i]]=args[++i];
        }
        else positional.Add(args[i]);
    }
    return new Arguments(args[0].ToLowerInvariant(),values,positional);
}

internal sealed record Arguments(string Command, Dictionary<string,string> Values, List<string> Positionals)
{
    public string? Get(string key) => Values.GetValueOrDefault(key);
}
