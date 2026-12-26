using System.Diagnostics;
using CRS.Installer.Core.Transactions;
using static CRS.Installer.Core.Transactions.UpgradeFiles;

namespace CRS.Installer.Windows.Installation;

internal static partial class DesktopPackageInstaller
{
    internal static void RollbackDefault(Guid expected, string version)
    {
        EnsureAdministrator();
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        if (string.IsNullOrEmpty(programFiles) || string.IsNullOrEmpty(programs))
            throw new InvalidOperationException("无法确定系统安装路径。");
        var root = Child(programFiles, "CRS/Desktop");
        if (!Equal(Environment.ProcessPath, Child(root,"maintenance/CRS.Desktop.Installer.exe")))
            throw new InvalidOperationException("仅允许已安装的桌面管理器回退默认版本。");
        RollbackDefaultAt(root, programs, expected, version);
    }

    internal static void RollbackDefaultAt(string root, string programs, Guid expected, string previousVersion,
        Action<string>? checkpoint = null)
    {
        if (!IsVersion(previousVersion) || expected == Guid.Empty) throw new ArgumentException("回退参数无效。");
        var maintenance = Child(root,"maintenance");
        var shortcut = Child(programs,"小财牛 (CRSTool).lnk");
        void Protect(string path)
        {
            WindowsDirectoryMaintenance.RequireProtected(new DirectoryInfo(Path.GetDirectoryName(path)!));
            WindowsDirectoryMaintenance.RequireProtected(new FileInfo(path));
        }
        WindowsDirectoryMaintenance.RequireProtected(new DirectoryInfo(root));
        WindowsDirectoryMaintenance.RequireProtected(new DirectoryInfo(maintenance));
        using var operation = AcquireInstallationLock(maintenance, InstallationLockTimeout);
        Protect(Child(maintenance,"desktop-installation.json"));
        var active = new JsonInstallationJournal(root,"desktop-installation.json").ReadAsync(default).GetAwaiter().GetResult();
        if (active is not { Stage: InstallationStage.Committed } || active.TransactionId != expected)
            throw new InvalidOperationException("已不是请求回退的安装事务。");
        var failed = Child(root,active.CandidateVersion + "/" + ExecutableName);
        bool Matches(string directory) => TryShortcutPointsTo(shortcut, Child(directory,ExecutableName)) == true;
        void RequireExited()
        {
            // 另一用户仍在运行此版本时不能把本次失败扩大为机器级切换。
            var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExecutableName));
            try
            {
                foreach (var process in processes)
                {
                    if (process.HasExited) continue;
                    var image = process.MainModule?.FileName;
                    if (image is null || Equal(image,failed))
                        throw new InvalidOperationException("无法排除新版仍在使用，保留默认版本。");
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        RequireExited();
        var job = new InstallationMaintenance(root,maintenance,false,_ => throw new InvalidOperationException(),
            DateTimeOffset.UtcNow,default,protectEvidence: Protect);
        var target = job.PrepareDefaultRollback(expected,previousVersion,Matches, directory =>
        {
            Protect(Child(directory,ExecutableName));
            Protect(Child(directory,"CRS.Desktop.Wpf.dll"));
            VerifyDesktopPayload(directory,previousVersion);
        });
        if (Matches(target)) return;
        checkpoint?.Invoke("RollbackPrepared");
        RequireExited();
        ReplaceShortcut(Child(target,ExecutableName),programs,null,checkpoint,failed);
        checkpoint?.Invoke("RollbackSwitched");
        if (!Matches(target)) throw new InvalidOperationException("回退后开始菜单目标核验失败。");
    }
}
