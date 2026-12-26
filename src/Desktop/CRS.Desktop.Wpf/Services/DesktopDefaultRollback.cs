using System.Diagnostics;
using System.IO;
using CRS.Installer.Core.Transactions;
using static CRS.Installer.Core.Transactions.UpgradeFiles;
using Attempt = CRS.DesktopClient.Services.DesktopStartupConfirmation.Attempt;

namespace CRS.DesktopClient.Services;

internal static class DesktopDefaultRollback
{
    internal static Action? Capture(Attempt attempt)
    {
        if (!Equal(attempt.Previous,Environment.ProcessPath) || Equal(attempt.Previous,attempt.Target)) return null;
        var system = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (system.Length > 0)
        {
            var root = Child(system,"CRS/Desktop");
            if (Equal(attempt.Target,Child(root,attempt.Version + "/" + DesktopRelease.Executable)))
                return CaptureMachine(attempt,root,(id,version) =>
                {
                    var manager = Child(root,"maintenance/CRS.Desktop.Installer.exe");
                    if (!File.Exists(manager)) throw new FileNotFoundException("缺少桌面管理器。");
                    using var process = Process.Start(new ProcessStartInfo(manager)
                    {
                        UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(manager)!,
                        ArgumentList = { "rollback-default", "--transaction-id", id.ToString("N"), "--previous-version", version }
                    }) ?? throw new InvalidOperationException("无法启动默认版本恢复。");
                    if (!process.WaitForExit(120000) || process.ExitCode != 0)
                        throw new InvalidOperationException("默认版本回退尚未确认。");
                });
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var menu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (local.Length == 0 || menu.Length == 0) return null;
        return CapturePersonal(attempt,Child(local,"CRSTool/DesktopVersions"),menu);
    }

    internal static Action? CaptureMachine(Attempt attempt,string root,Action<Guid,string> rollback)
    {
        var version = Path.GetFileName(Path.GetDirectoryName(attempt.Previous))!;
        if (!InstalledDesktopVersions.TryParseVersion(version,out _) ||
            !Equal(attempt.Previous,Child(root,version + "/" + DesktopRelease.Executable)) ||
            !Equal(attempt.Target,Child(root,attempt.Version + "/" + DesktopRelease.Executable))) return null;
        var active = new JsonInstallationJournal(root,"desktop-installation.json").ReadAsync(default).GetAwaiter().GetResult();
        if (active is not { Stage: InstallationStage.Committed, Product: "CRS.Desktop.Wpf" } ||
            active.CandidateVersion != attempt.Version) return null;
        return () => rollback(active.TransactionId,version);
    }

    internal static Action? CapturePersonal(Attempt attempt,string root,string menu)
    {
        if (!Equal(attempt.Target,Child(root,attempt.Version + "/" + DesktopRelease.Executable)) ||
            !Equal(Path.GetFileName(attempt.Previous),DesktopRelease.Executable)) return null;
        var library = Path.ChangeExtension(attempt.Previous,".dll");
        var exeHash = Hash(attempt.Previous);
        var dllHash = Hash(library);
        return () =>
        {
            if (!Equal(Hash(attempt.Previous),exeHash) || !Equal(Hash(library),dllHash))
                throw new InvalidDataException("原版程序已变化。");
            DesktopUpdateVerifier.RestoreStartMenuShortcut(attempt.Previous,menu,attempt.Target);
        };
    }
}
