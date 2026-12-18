using CRS.DesktopClient.Services;

using System.IO;

internal static class DesktopVersionRetentionChecks
{
    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("crs-desktop-retention-");
        try
        {
            foreach (var version in new[] { "1.0.5", "1.0.6", "1.0.7", "1.0.8" })
            {
                var directory = Directory.CreateDirectory(Path.Combine(root.FullName, version));
                File.WriteAllText(Path.Combine(directory.FullName, "version.txt"), version);
            }

            // Non-version housekeeping directories must never be mistaken for installed releases.
            Directory.CreateDirectory(Path.Combine(root.FullName, ".backup-1.0.5-before-plugin-repair"));
            Directory.CreateDirectory(Path.Combine(root.FullName, ".update-verification-1.0.7"));

            var active = Path.Combine(root.FullName, "1.0.8");
            var removed = DesktopVersionRetention.Cleanup(root.FullName, active);
            var remaining = Directory.EnumerateDirectories(root.FullName)
                .Select(Path.GetFileName)
                .Order(StringComparer.Ordinal)
                .ToArray();

            if (removed != 2 || !remaining.Contains("1.0.7") || !remaining.Contains("1.0.8") ||
                remaining.Contains("1.0.5") || remaining.Contains("1.0.6") ||
                !remaining.Contains(".backup-1.0.5-before-plugin-repair") ||
                !remaining.Contains(".update-verification-1.0.7"))
                throw new Exception("桌面版本清理必须只保留最新版本和一个回滚版本，并保留非版本目录。");

            // If an old copy is still running, keep its directory until a later launch can safely remove it.
            var activeOldCopy = Path.Combine(root.FullName, "1.0.5");
            Directory.CreateDirectory(activeOldCopy);
            removed = DesktopVersionRetention.Cleanup(root.FullName, activeOldCopy);
            if (Directory.Exists(activeOldCopy) is false || Directory.Exists(Path.Combine(root.FullName, "1.0.8")) is false ||
                Directory.Exists(Path.Combine(root.FullName, "1.0.7")) is false)
                throw new Exception("版本清理不得删除当前进程目录或最新两个版本。");

            if (DesktopVersionRetention.Cleanup(root.FullName, Path.Combine(root.FullName, "not-a-version")) != 0)
                throw new Exception("版本清理必须拒绝不受控的活动目录。");
        }
        finally
        {
            root.Delete(recursive: true);
        }

        Console.WriteLine("桌面版本保留策略通过：只保留最新版本和一个回滚版本。");
    }
}
