using System.IO;
using CRS.Installer.Core.Transactions;

namespace CRS.DesktopClient.Services;

internal static class DesktopVersionRetention
{
    internal static int CleanupForCurrentProcess()
    {
        try
        {
            var active = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            var root = Directory.GetParent(active);
            if (root is null || (root.Name is not ("Desktop" or "DesktopVersions")) ||
                !InstalledDesktopVersions.TryParseVersion(Path.GetFileName(active), out _))
                return 0;

            var maintenance = UpgradeFiles.Child(root.FullName, "maintenance");
            Directory.CreateDirectory(maintenance);
            using var operation = new FileStream(UpgradeFiles.Child(maintenance, "installation.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return Cleanup(root.FullName, active);
        }
        catch (Exception) { return 0; }
    }

    internal static int Cleanup(string versionsDirectory, string activeDirectory) =>
        InstalledDesktopVersions.Cleanup(versionsDirectory, activeDirectory);
}
