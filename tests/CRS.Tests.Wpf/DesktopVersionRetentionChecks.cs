using CRS.DesktopClient.Services;
using System.IO;

internal static class DesktopVersionRetentionChecks
{
    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("crs-desktop-retention-");
        try
        {
            var version = root.CreateSubdirectory("Desktop/1.0.5");
            var exe = Path.Combine(version.FullName,"CRS.Desktop.Wpf.exe");
            File.WriteAllText(exe,"旧版");
            using (var lease = DesktopVersionRetention.AcquireLease(version.FullName))
            {
                if (lease is null) throw new Exception("版本租约缺失。");
                try
                {
                    using var other = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.None);
                    throw new Exception("运行中的版本允许独占。");
                }
                catch (IOException) { }
            }
            using var released = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        finally { root.Delete(recursive: true); }
    }
}
