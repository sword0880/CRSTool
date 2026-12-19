using System.Text;
using CRS.Installer.Core.Transactions;

namespace CRS.Installer.Core.Packages;

/// <summary>Private disposable staging space. Only marked, unlocked leases in an explicit owner root can be scavenged.</summary>
public sealed class OwnedStagingDirectory : IDisposable
{
    private const string MarkerName = ".crs-lease";
    private static readonly byte[] Marker = Encoding.UTF8.GetBytes("CRS disposable package staging v1");
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private FileStream? marker;
    public string Path { get; }

    private OwnedStagingDirectory(string path, FileStream marker)
    {
        Path = path;
        this.marker = marker;
    }

    public static OwnedStagingDirectory Create(string ownerRoot, bool cleanAbandoned = true)
    {
        var root = System.IO.Path.GetFullPath(ownerRoot);
        UpgradeFiles.RejectLinks(root);
        Directory.CreateDirectory(root);
        if (cleanAbandoned) CleanupAbandoned(root, DateTimeOffset.UtcNow);
        var path = UpgradeFiles.Child(root, "lease-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var markerPath = UpgradeFiles.Child(path, MarkerName);
        var stream = new FileStream(markerPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            stream.Write(Marker);
            stream.Flush(flushToDisk: true);
            return new OwnedStagingDirectory(path, stream);
        }
        catch { stream.Dispose(); throw; }
    }

    /// <summary>Never sweeps system temp, legacy unmarked directories, live leases or transaction evidence.</summary>
    public static int CleanupAbandoned(string ownerRoot, DateTimeOffset now)
    {
        var removed = 0;
        try
        {
            UpgradeFiles.RejectLinks(ownerRoot);
            if (!Directory.Exists(ownerRoot)) return 0;
            foreach (var path in Directory.EnumerateDirectories(ownerRoot, "lease-*"))
            {
                try
                {
                    var name = System.IO.Path.GetFileName(path);
                    if (!name.StartsWith("lease-", StringComparison.Ordinal) ||
                        !Guid.TryParseExact(name[6..], "N", out _)) continue;
                    var markerPath = UpgradeFiles.Child(path, MarkerName);
                    if (!File.Exists(markerPath) || now.UtcDateTime - File.GetLastWriteTimeUtc(markerPath) < Retention) continue;
                    // Open, not OpenOrCreate: a directory without an recognized ownership marker is never eligible.
                    using (var stream = new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        if (stream.Length != Marker.Length) continue;
                        var bytes = new byte[Marker.Length];
                        stream.ReadExactly(bytes);
                        if (!bytes.AsSpan().SequenceEqual(Marker)) continue;
                        DeleteContents(path, markerPath);
                    }
                    File.Delete(markerPath);
                    Directory.Delete(path, recursive: false);
                    removed++;
                }
                catch (Exception error) when (IsCleanupError(error)) { Warn(error); }
            }
        }
        catch (Exception error) when (IsCleanupError(error)) { Warn(error); }
        return removed;
    }

    public void Dispose()
    {
        var stream = Interlocked.Exchange(ref marker, null);
        if (stream is null) return;
        try
        {
            var markerPath = UpgradeFiles.Child(Path, MarkerName);
            using (stream) DeleteContents(Path, markerPath);
            File.Delete(markerPath);
            Directory.Delete(Path, recursive: false);
        }
        catch (Exception error) when (IsCleanupError(error)) { Warn(error); }
        finally { stream.Dispose(); }
    }

    private static void DeleteContents(string path, string markerPath)
    {
        UpgradeFiles.RejectLinks(path);
        // Validate the complete tree before deleting anything. A reparse point leaves evidence intact.
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var parent))
        {
            UpgradeFiles.RejectLinks(parent);
            foreach (var item in Directory.EnumerateFileSystemEntries(parent))
            {
                UpgradeFiles.RejectLinks(item);
                if (Directory.Exists(item)) pending.Push(item);
            }
        }
        foreach (var item in Directory.EnumerateFileSystemEntries(path))
        {
            if (item == markerPath) continue;
            UpgradeFiles.RejectLinks(item);
            if (Directory.Exists(item)) Directory.Delete(item, recursive: true);
            else File.Delete(item);
        }
    }

    private static bool IsCleanupError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException;

    private static void Warn(Exception error) =>
        System.Diagnostics.Trace.TraceWarning("Owned package staging cleanup deferred: {0}", error.GetType().Name);
}
