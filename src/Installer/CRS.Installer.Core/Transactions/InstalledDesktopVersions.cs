namespace CRS.Installer.Core.Transactions;

/// <summary>保留活动桌面版本和最近两个正式版本，只在已核对的版本目录中清理。</summary>
public static class InstalledDesktopVersions
{
    public static int Cleanup(string versionsDirectory, string activeDirectory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(versionsDirectory));
        var active = Path.TrimEndingDirectorySeparator(Path.GetFullPath(activeDirectory));
        if (!string.Equals(Path.GetDirectoryName(active), root, StringComparison.OrdinalIgnoreCase) ||
            !TryParseVersion(Path.GetFileName(active), out _) || !Directory.Exists(active))
            return 0;

        UpgradeFiles.RejectLinks(root);
        UpgradeFiles.RejectLinks(active);
        var versions = Directory.EnumerateDirectories(root)
            .Select(path => (Path: path, Version: TryParseVersion(Path.GetFileName(path), out var v) ? v : null))
            .Where(item => item.Version is not null)
            .OrderByDescending(item => item.Version)
            .ToArray();

        var removed = 0;
        foreach (var (candidate, _) in versions.Skip(2))
        {
            if (string.Equals(candidate, active, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                _ = UpgradeFiles.Inventory(candidate, live: false);
                Directory.Delete(candidate, recursive: true);
                removed++;
            }
            catch (IOException) { /* 锁定的旧版本由后续维护重新检查。 */ }
            catch (InvalidDataException) { /* 保留包含链接或范围异常的目录。 */ }
            catch (UnauthorizedAccessException) { /* 目录清理失败不影响已安装版本。 */ }
        }

        return removed;
    }

    public static bool TryParseVersion(string value, out Version? version) =>
        Version.TryParse(value, out version) && version.Build >= 0 && version.Revision < 0 &&
        value == version.ToString(3);
}
