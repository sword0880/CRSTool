using System.Diagnostics;
using System.ServiceProcess;
using System.Text.Json;
using CRS.Installer.Core.Diagnostics;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;
using CRS.Installer.Windows.Security;
using CRS.Installer.Windows.Services;

namespace CRS.Installer.Windows.Installation;

internal static class WindowsWorkerMaintenance
{
    internal static async Task ExecuteAsync(string action, string? digest, InstallationProgress? progress = null)
    {
        var program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "Background");
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
        var executable = UpgradeFiles.Child(program, "CRS.Worker.Service.exe");
        var services = new WindowsServiceManager();
        var platform = new WindowsUpgradePlatform(progress);
        var installer = new WindowsFirstInstallPlatform(progress);
        progress?.Report(InstallationProgressStage.Checking);
        services.VerifyRegistration(executable, requireAutomatic: false);
        // Pause only before trying the lock owned by active automatic cleanup.
        // The journal, installed package and marker are still rechecked under the lease.
        if (action == "uninstall" || (action == "cold-enter" &&
            !File.Exists(UpgradeFiles.Child(data, "maintenance/cold-recovery.json"))))
        {
            if (action == "cold-enter" && !(await new WorkerPackageVerifier().VerifyAsync(program, digest)).IsValid)
                throw new InvalidDataException("已安装发行与传入摘要不符。");
            await platform.PauseCleanupAsync(program, default);
        }
        await using var maintenance = await installer.AcquireMaintenanceLockAsync(data, default);
        services.VerifyRegistration(executable, requireAutomatic: false);
        var upgrade = await new WorkerUpgradeJournalStore(data).ReadAsync();
        var install = await new JsonInstallationJournal(data).ReadAsync(default);
        if (upgrade is { Stage: not ("Committed" or "RolledBack") } ||
            install is { Stage: not (InstallationStage.Committed or InstallationStage.RolledBack) })
            throw new InvalidOperationException("存在未解决的安装或升级事务。");

        var marker = UpgradeFiles.Child(data, "maintenance/cold-recovery.json");
        if (Directory.Exists(marker))
            throw new InvalidDataException("冷恢复标记路径是目录。");
        if (action == "uninstall")
        {
            if (File.Exists(marker)) throw new InvalidOperationException("冷恢复模式下不能卸载 Worker。");
            _ = UpgradeFiles.Inventory(program, live: false);
            await platform.DisableAndStopAsync(default);
            using var owner = OpenOwner(data);
            services.VerifyRegistration(executable, requireAutomatic: false);
            _ = UpgradeFiles.Inventory(program, live: false);
            services.RemoveAgent();
            services.Delete();
            Directory.Delete(program, recursive: true);
            Console.WriteLine("Worker 服务和程序已卸载，数据目录与密钥予以保留。");
            return;
        }

        var candidate = await new WorkerPackageVerifier().VerifyAsync(program, digest);
        var confirmed = upgrade?.Stage == "RolledBack" ? upgrade.PreviousReleaseHash : upgrade?.CandidateReleaseHash;
        if (!candidate.IsValid || (confirmed is not null && !UpgradeFiles.Equal(confirmed, candidate.ManifestSha256)))
            throw new InvalidDataException("已安装发行与传入摘要或已确认事务不符。");
        using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(UpgradeFiles.Child(program, "release.json")));
        if (!manifest.RootElement.TryGetProperty("coldRecoveryProtocol", out var version) || version.GetInt32() != 1)
            throw new InvalidDataException("已安装的 Worker 不支持冷备维护协议。");

        var recovery = UpgradeFiles.Child(Path.GetDirectoryName(data)!, "BackgroundRecovery");
        if (action == "cold-enter")
        {
            if (!Directory.Exists(recovery))
                WindowsDirectoryAcl.ApplyDataDirectory(recovery);
            if (!File.Exists(marker))
            {
                using var controller = new ServiceController(WindowsServiceManager.DefaultServiceName);
                var wasRunning = controller.Status == ServiceControllerStatus.Running;
                try
                {
                    await platform.DisableAndStopAsync(default);
                    using var owner = OpenOwner(data);
                    Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                    UpgradeFiles.WriteNewJson(marker, new { Format = 1, SourceReleaseSha256 = candidate.ManifestSha256 });
                }
                catch
                {
                    if (wasRunning && !File.Exists(marker))
                    {
                        services.Enable();
                        services.Start();
                    }
                    throw;
                }
            }
            else
                VerifyMarker(marker, candidate.ManifestSha256);

            services.Enable();
            services.Start();
            await WaitForColdProbe(executable, candidate.ManifestSha256);
        }
        else
        {
            VerifyMarker(marker, candidate.ManifestSha256);
            await platform.DisableAndStopAsync(default);
            using (OpenOwner(data))
                File.Delete(marker);
            await platform.EnableStartAndWaitHealthyAsync(program, TimeSpan.FromMinutes(5), default);
        }
        Console.WriteLine(JsonSerializer.Serialize(new { Action = action, SourceReleaseSha256 = candidate.ManifestSha256,
            EncryptedOutputDirectory = recovery }));
    }

    private static FileStream OpenOwner(string data) =>
        new(UpgradeFiles.Child(data, "owner.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static void VerifyMarker(string path, string digest)
    {
        if (new FileInfo(path).Length is <= 0 or > 4096)
            throw new InvalidDataException("冷恢复标记大小无效。");
        using var marker = JsonDocument.Parse(File.ReadAllBytes(path));
        var value = marker.RootElement;
        if (value.GetProperty("Format").GetInt32() != 1 ||
            !UpgradeFiles.Equal(value.GetProperty("SourceReleaseSha256").GetString(), digest))
            throw new InvalidDataException("冷恢复标记与当前发行指纹不符。");
    }

    private static async Task WaitForColdProbe(string executable, string digest)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        while (true)
        {
            using var probe = Process.Start(new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "--probe-cold-recovery", digest }
            }) ?? throw new InvalidOperationException("无法启动冷恢复探针。");
            try { await probe.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                if (!probe.HasExited) probe.Kill(entireProcessTree: true);
                throw new System.TimeoutException("Worker 未确认冷恢复模式。");
            }
            if (probe.ExitCode == 0) return;
            await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
        }
    }
}
