using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CRS.Common.Integrity;
using CRS.Worker.Ipc;
using Microsoft.Win32;

namespace CRS.DesktopClient.Services;

internal enum WorkerInstallResult { Completed, Cancelled, InstallerUnavailable, PackageRejected, MaintenanceFailed }

internal static class WorkerReleaseInstaller
{
    internal static bool HasTrustedPublisher()
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var policy = machine.OpenSubKey(@"SOFTWARE\CRS\WorkerUpdates");
            return policy?.GetValue("PublisherThumbprint") is string { Length: 40 } thumbprint &&
                thumbprint.All(char.IsAsciiHexDigit);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static bool SupportsPackage => RuntimeInformation.OSArchitecture == Architecture.X64;

    private static string ManagerPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS", "WorkerInstaller", "CRS.Installer.Windows.exe");
    internal static bool HasInstaller => File.Exists(ManagerPath);

    internal static async Task<WorkerInstallResult> InstallAsync(WorkerGitHubRelease release, string path)
    {
        if (!ContentFingerprint.IsSha256Hex(release.Sha256)) return WorkerInstallResult.PackageRejected;
        if (release.UsesSetup)
        {
            // 持有只读句柄直到安装向导退出，防止校验后、本机管理员确认前安装文件被替换。
            await using var setup = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            if (setup.Length != release.Bytes ||
                !Convert.ToHexString(await SHA256.HashDataAsync(setup).ConfigureAwait(false)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                return WorkerInstallResult.PackageRejected;
            return await RunInstallerAsync(new ProcessStartInfo(path)
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory
            }, usesSetup: true).ConfigureAwait(false);
        }
        if (!HasInstaller) return WorkerInstallResult.InstallerUnavailable;
        var start = new ProcessStartInfo(ManagerPath)
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Environment.SystemDirectory
        };
        foreach (var argument in new[] { "upgrade-signed", path, "--archive-sha256", release.Sha256,
            "--version", release.Version.ToString(3), "--desktop-protocol",
            WorkerProtocol.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(argument);
        return await RunInstallerAsync(start).ConfigureAwait(false);
    }

    private static async Task<WorkerInstallResult> RunInstallerAsync(ProcessStartInfo start, bool usesSetup = false)
    {
        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动后台安装。");
            // 管理员进程开始后让它完成维护事务，桌面会话取消不能终止服务升级。
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode switch
            {
                0 => WorkerInstallResult.Completed,
                2 when usesSetup => WorkerInstallResult.Cancelled,
                2 => WorkerInstallResult.PackageRejected,
                _ => WorkerInstallResult.MaintenanceFailed
            };
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            return WorkerInstallResult.Cancelled;
        }
    }
}
