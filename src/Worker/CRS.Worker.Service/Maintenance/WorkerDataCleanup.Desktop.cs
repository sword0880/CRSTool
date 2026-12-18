using System.Text.RegularExpressions;
using CRS.Maintenance;

namespace CRS.Worker.Service;

public sealed partial class WorkerDataCleanup
{
    private const string DesktopVersionCategory = "DesktopVersion";
    private static readonly Regex DesktopVersionName = new(@"^\d+\.\d+\.\d+$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private void ScanDesktopVersions(List<DataCleanupEntry> entries, List<Target> targets,
        CancellationToken token, Operation operation)
    {
        Phase(operation, "ScanningDesktopVersions", "正在扫描 Desktop 安装目录，保留最新版本和最近一个回滚版本。");
        var desktopRoot = desktopInstallRoot;
        if (!Directory.Exists(desktopRoot)) return;
        StorageSecurity.RejectLinks(desktopRoot);

        var versions = new List<(DirectoryInfo Directory, Version Version)>();
        foreach (var directory in new DirectoryInfo(desktopRoot).EnumerateDirectories())
        {
            token.ThrowIfCancellationRequested();
            StorageSecurity.RejectLinks(directory.FullName);
            if (!TryParseDesktopVersion(directory.Name, out var version)) continue;
            versions.Add((directory, version));
        }

        var retained = versions.OrderByDescending(x => x.Version).Take(2)
            .Select(x => Path.GetFullPath(x.Directory.FullName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var item in versions.OrderBy(x => x.Version))
        {
            token.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(item.Directory.FullName);
            var eligible = !retained.Contains(path) && IsSafeDesktopVersionDirectory(path, desktopRoot);
            long bytes = 0;
            int files = 0;
            if (eligible)
            {
                foreach (var file in EnumerateDesktopFiles(path, token))
                {
                    bytes = checked(bytes + file.Length);
                    files++;
                    ScannedFile(operation, file);
                }
            }

            var entry = new DataCleanupEntry(
                "desktop:" + item.Directory.Name,
                DesktopVersionCategory,
                "Desktop 旧版本 " + item.Directory.Name,
                "ProgramFiles/CRS/Desktop/" + item.Directory.Name,
                bytes,
                files,
                eligible,
                eligible,
                eligible
                    ? "不是最新版本，也不是最近一个回滚版本；可清理。"
                    : retained.Contains(path)
                        ? "保留最新版本和最近一个回滚版本。"
                        : "目录包含链接或无法安全核验，保留。");
            entries.Add(entry);
            if (eligible) targets.Add(new(entry, path, null, null, null, bytes));
        }
    }

    private static IEnumerable<FileInfo> EnumerateDesktopFiles(string directory, CancellationToken token)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(directory));
        while (pending.TryPop(out var current))
        {
            token.ThrowIfCancellationRequested();
            StorageSecurity.RejectLinks(current.FullName);
            foreach (var entry in current.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                StorageSecurity.RejectLinks(entry.FullName);
                if (entry is DirectoryInfo child) pending.Push(child);
                else yield return (FileInfo)entry;
            }
        }
    }

    private static bool IsSafeDesktopVersionDirectory(string candidate, string desktopRoot)
    {
        if (!string.Equals(Path.GetDirectoryName(candidate), desktopRoot, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(candidate) || !TryParseDesktopVersion(Path.GetFileName(candidate), out _))
            return false;
        try
        {
            foreach (var _ in EnumerateDesktopFiles(candidate, CancellationToken.None)) { }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryParseDesktopVersion(string name, out Version version)
    {
        version = new Version(0, 0, 0);
        return DesktopVersionName.IsMatch(name) && Version.TryParse(name, out version!) &&
            version.Build >= 0 && version.Revision < 0 && name == version.ToString(3);
    }

    private void DeleteDesktopVersion(Target target)
    {
        var desktopRoot = desktopInstallRoot;
        var candidate = Path.GetFullPath(target.FullPath);
        if (!string.Equals(Path.GetDirectoryName(candidate), desktopRoot, StringComparison.OrdinalIgnoreCase) ||
            !TryParseDesktopVersion(Path.GetFileName(candidate), out _) ||
            !string.Equals(target.Entry.Id, "desktop:" + Path.GetFileName(candidate), StringComparison.Ordinal))
            throw new InvalidDataException("拒绝清理 Desktop 安装范围之外的目录。");

        // Re-evaluate the latest two versions at execution time: a newer install may have
        // completed after preview, in which case the selected directory is no longer eligible.
        var latestTwo = new DirectoryInfo(desktopRoot).EnumerateDirectories()
            .Where(x => TryParseDesktopVersion(x.Name, out _))
            .Select(x => (Path: Path.GetFullPath(x.FullName), Version: Version.Parse(x.Name)))
            .OrderByDescending(x => x.Version).Take(2)
            .Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (latestTwo.Contains(candidate))
            throw new InvalidDataException("Desktop 版本在预览后成为最新版本或回滚版本，拒绝删除。");
        // Re-scan immediately before deletion; never follow junctions or symbolic links.
        if (!IsSafeDesktopVersionDirectory(candidate, desktopRoot))
            throw new InvalidDataException("Desktop 旧版本目录包含链接或无法安全核验。");
        Directory.Delete(candidate, recursive: true);
    }
}
