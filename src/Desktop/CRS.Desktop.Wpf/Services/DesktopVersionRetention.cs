using System.IO;
using System.Text.RegularExpressions;

namespace CRS.DesktopClient.Services;

/// <summary>
/// Keeps the newest installed desktop version and one rollback version.
/// Only direct, canonical x.y.z version directories are eligible for removal.
/// </summary>
internal static class DesktopVersionRetention
{
    private static readonly Regex VersionDirectory = new(@"^\\d+\\.\\d+\\.\\d+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static int CleanupForCurrentProcess()
    {
        try
        {
            var activeDirectory = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var root = Directory.GetParent(activeDirectory);
            if (root is null || (root.Name is not ("Desktop" or "DesktopVersions")) ||
                !TryParseVersion(Path.GetFileName(activeDirectory), out _))
                return 0;

            return Cleanup(root.FullName, activeDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Retention is housekeeping. A cleanup failure must never prevent the desktop from starting.
            return 0;
        }
    }

    internal static int Cleanup(string versionsDirectory, string activeDirectory)
    {
        var root = Path.GetFullPath(versionsDirectory);
        var active = Path.GetFullPath(activeDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.Equals(Path.GetDirectoryName(active), root, StringComparison.OrdinalIgnoreCase))
            return 0;

        var versions = new List<(string Path, Version Version)>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(directory);
            if (TryParseVersion(name, out var version))
                versions.Add((directory, version));
        }

        var retained = versions
            .OrderByDescending(item => item.Version)
            .Take(2)
            .Select(item => Path.GetFullPath(item.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Never remove the directory containing the process that is currently executing.
        retained.Add(active);

        var removed = 0;
        foreach (var item in versions)
        {
            var candidate = Path.GetFullPath(item.Path);
            if (retained.Contains(candidate) || !IsSafeVersionDirectory(candidate, root))
                continue;

            try
            {
                Directory.Delete(candidate, recursive: true);
                removed++;
            }
            catch (IOException) { /* A running/locked older copy can be removed on a later launch. */ }
            catch (UnauthorizedAccessException) { /* Housekeeping must not block startup. */ }
        }

        return removed;
    }

    private static bool TryParseVersion(string? value, out Version version)
    {
        version = new Version(0, 0, 0);
        return value is not null &&
            VersionDirectory.IsMatch(value) &&
            Version.TryParse(value, out version!) &&
            version.Build >= 0 &&
            version.Revision < 0 &&
            value == version.ToString(3);
    }

    private static bool IsSafeVersionDirectory(string candidate, string root)
    {
        if (!string.Equals(Path.GetDirectoryName(candidate), root, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(candidate))
            return false;

        var rootInfo = new DirectoryInfo(candidate);
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            return false;

        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(candidate, "*", SearchOption.AllDirectories))
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }

        return true;
    }
}
