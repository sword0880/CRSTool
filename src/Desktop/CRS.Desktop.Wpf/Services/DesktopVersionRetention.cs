using System.IO;
using CRS.Installer.Core.Transactions;

namespace CRS.DesktopClient.Services;

internal static class DesktopVersionRetention
{
    // 与安装器的独占探测互斥，进程退出后由系统自动释放。
    internal static FileStream? AcquireLease(string active)
    {
        var version = new DirectoryInfo(active);
        if (version.Parent?.Name != "Desktop" ||
            !InstalledDesktopVersions.TryParseVersion(version.Name, out _)) return null;
        return new FileStream(UpgradeFiles.Child(version.FullName, "CRS.Desktop.Wpf.exe"),
            FileMode.Open, FileAccess.Read, FileShare.Read);
    }
}
