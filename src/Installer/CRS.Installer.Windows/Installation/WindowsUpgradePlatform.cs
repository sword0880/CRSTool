using System.Diagnostics;
using CRS.Installer.Core.Diagnostics;
using System.ServiceProcess;
using System.Text.Json;
using CRS.Installer.Core.Abstractions;
using CRS.Installer.Core.Packages;
using CRS.Installer.Core.Transactions;
using CRS.Installer.Windows.Security;
using CRS.Installer.Windows.Services;

namespace CRS.Installer.Windows.Installation;

public sealed class WindowsUpgradePlatform(InstallationProgress? progress = null) : IUpgradePlatform
{
    public bool SupportsAutomaticRestore => true;
    private readonly WindowsServiceManager _services = new();
    private readonly WindowsFirstInstallPlatform _files = new(progress);
    private static string Exe(string program) => UpgradeFiles.Child(program, "CRS.Worker.Service.exe");
    public Task ValidateRegistrationAsync(string program, bool requireAutomatic, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // 在暂停清理、停服及切换目录以前检查。恢复旧事务仍允许执行。
        if (requireAutomatic) CRS.Update.RunnerRestartGuard.RequireClear(program);
        _services.VerifyRegistration(Exe(program), requireAutomatic: requireAutomatic);
        return Task.CompletedTask;
    }

    public async Task PauseCleanupAsync(string program, CancellationToken ct)
    {
        using var controller = new ServiceController(WindowsServiceManager.DefaultServiceName);
        if (controller.Status != ServiceControllerStatus.Running) return;
        using var release = JsonDocument.Parse(await File.ReadAllBytesAsync(UpgradeFiles.Child(program, "release.json"), ct));
        if (!release.RootElement.TryGetProperty("automaticCleanupProtocol", out var version)) return;
        if (version.GetInt32() != 1) throw new InvalidDataException("Unsupported automatic cleanup protocol.");
        using var process = Process.Start(new ProcessStartInfo(Exe(program))
        {
            UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "--pause-auto-cleanup" }
        }) ?? throw new InvalidOperationException("Cannot pause automatic cleanup.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        if (process.ExitCode != 0) throw new InvalidOperationException("Automatic cleanup could not be paused.");
    }

    public Task DisableAndStopAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _services.Disable(); // disable first, preventing SCM restart across all rename boundaries
        _services.StopAndWait(TimeSpan.FromSeconds(35));
        return Task.CompletedTask;
    }

    public async Task StageAsync(PackageVerificationResult package, string stage, string active, CancellationToken ct)
    {
        UpgradeFiles.RejectLinks(stage);
        if (Directory.Exists(stage) || File.Exists(stage)) throw new IOException("Stage already exists.");
        Directory.CreateDirectory(stage);
        WindowsDirectoryAcl.ApplyProgramDirectory(stage);
        await _files.CopyVerifiedPackageAsync(package, stage, ct);
    }

    public async Task EnableStartAndWaitHealthyAsync(string program, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _services.Enable();
        _services.VerifyRegistration(Exe(program));
        _services.Start();
        await _files.WaitForHealthAsync(Exe(program), timeout, ct);
        using var controller = new ServiceController(WindowsServiceManager.DefaultServiceName);
        if (controller.Status != ServiceControllerStatus.Running) throw new InvalidOperationException("Worker service not running.");
    }
}
