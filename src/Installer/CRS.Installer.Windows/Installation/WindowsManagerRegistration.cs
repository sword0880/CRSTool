using System.Security.AccessControl;
using System.Security.Principal;
using CRS.Installer.Core.Transactions;
using CRS.Installer.Windows.Services;

namespace CRS.Installer.Windows.Installation;

/// <summary>在系统程序目录保留独立管理器，供桌面签名升级和本机维护使用。</summary>
internal static class WindowsManagerRegistration
{
    internal static void Register(string source)
    {
        var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CRS");
        var active = UpgradeFiles.Child(parent, "WorkerInstaller");
        if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)), active,
            StringComparison.OrdinalIgnoreCase))
            return;
        var transaction = UpgradeFiles.TransactionProgramRoot(active, Guid.NewGuid());
        Directory.CreateDirectory(transaction);
        var staged = UpgradeFiles.Child(transaction, "staged");
        var previous = UpgradeFiles.Child(transaction, "previous");
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        foreach (var (identity, rights) in new[]
        {
            (WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl),
            (WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl),
            (WellKnownSidType.BuiltinUsersSid, FileSystemRights.ReadAndExecute)
        })
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(identity, null), rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));

        new DirectoryInfo(staged).Create(acl);
        try
        {
            foreach (var (relative, hash) in UpgradeFiles.Inventory(source, live: false))
            {
                var candidate = UpgradeFiles.Child(staged, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(candidate)!);
                File.Copy(UpgradeFiles.Child(source, relative), candidate);
                if (!UpgradeFiles.Equal(hash, UpgradeFiles.Hash(candidate)))
                    throw new InvalidDataException("安装管理器复制后的文件指纹不符。");
            }
            var services = new WindowsServiceManager();
            var restart = services.StopAgentForReplacement();
            try
            {
                if (Directory.Exists(active)) DirectoryActivation.Move(parent, active, previous);
                DirectoryActivation.Move(parent, staged, active);
            }
            catch
            {
                if (Directory.Exists(previous))
                    DirectoryActivation.Move(parent, previous, active);
                if (restart) services.EnsureAgent();
                throw;
            }
        }
        finally { DeleteStaging(staged); }
        DeleteStaging(previous);
        if (!Directory.EnumerateFileSystemEntries(transaction).Any())
            Directory.Delete(transaction);
    }

    private static void DeleteStaging(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            _ = UpgradeFiles.Inventory(path, live: false);
            Directory.Delete(path, recursive: true);
        }
        catch (IOException) { Console.Error.WriteLine("安装管理器暂存目录保留，待句柄释放后清理。"); }
        catch (UnauthorizedAccessException) { Console.Error.WriteLine("无法清理安装管理器暂存目录。"); }
    }
}
