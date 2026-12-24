using System.Security.Cryptography;
using System.Text.Json;

namespace CRS.Installer.Core.Transactions;

/// <summary>停机快照与格式 1 日志相容，保留所有活动数据。</summary>
public static class UpgradeFiles
{
    public sealed record SnapshotManifest(int Format, string ReleaseHash, Dictionary<string, string> Files);
    public sealed record Generations(string Active, string Stage, string Previous, string Failed);
    public static Generations Paths(string program, WorkerUpgradeRecord record)
    {
        var id = Guid.ParseExact(record.Id, "N").ToString("N");
        var active = Path.GetFullPath(program);
        var result = record.ProgramLayout switch
        {
            null => new Generations(active, active + ".stage-" + id, active + ".previous-" + id, active + ".failed-" + id),
            1 => MaintenancePaths(active, id),
            _ => throw new InvalidDataException("未知的程序事务目录格式。")
        };
        foreach (var path in new[] { result.Active, result.Stage, result.Previous, result.Failed }) RejectLinks(path);
        return result;
    }

    private static Generations MaintenancePaths(string active, string id)
    {
        var root = TransactionProgramRoot(active, Guid.ParseExact(id, "N"));
        return new Generations(active, Child(root, "staged"), Child(root, "previous"), Child(root, "failed"));
    }

    public static string TransactionProgramRoot(string productRoot, Guid id)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(productRoot));
        return Child(Path.GetDirectoryName(full)!, $"Maintenance/{Path.GetFileName(full)}/{id:N}");
    }

    public static void RejectLinks(string path)
    {
        for (string? item = Path.GetFullPath(path); item is not null; item = Path.GetDirectoryName(item))
        {
            try
            {
                if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Maintenance path contains a link.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    public static string Child(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':') ||
            relative.Replace('\\', '/').Split('/').Any(x => x is "" or "." or ".." || x.EndsWith('.') || x.EndsWith(' ')))
            throw new InvalidDataException("Invalid maintenance path.");
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('\\', '/')));
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Maintenance path escapes its root.");
        RejectLinks(path);
        return path;
    }

    public static string Hash(string path)
    {
        RejectLinks(path);
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    public static Dictionary<string,string> Inventory(string root, bool live, CancellationToken ct = default)
    {
        var result = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relative, entry) in PayloadFiles(root, live, ct))
            if (!result.TryAdd(relative, Hash(entry))) throw new InvalidDataException("Duplicate maintenance path.");
        return result;
    }

    // Measure open databases without opening their contents. The snapshot will hash them under the owner lock.
    internal static long LiveBytes(string data, CancellationToken ct)
    {
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relative, entry) in PayloadFiles(data, true, ct))
            if (!sizes.TryAdd(relative, new FileInfo(entry).Length)) throw new InvalidDataException("Duplicate maintenance path.");
        RequireEssential(sizes);
        return sizes.Values.Sum();
    }

    private static IEnumerable<(string Relative, string Path)> PayloadFiles(string root, bool live, CancellationToken ct)
    {
        RejectLinks(root);
        var pending = new Stack<string>();
        pending.Push(root);
        int count = 0;
        while (pending.TryPop(out var directory))
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            ct.ThrowIfCancellationRequested();
            var attr = File.GetAttributes(entry);
            if ((attr & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Maintenance tree contains a link.");
            var relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
            if (live && (relative.Equals("maintenance", StringComparison.OrdinalIgnoreCase) ||
                relative.Equals("owner.lock", StringComparison.OrdinalIgnoreCase) ||
                relative.Equals("maintenance.lock", StringComparison.OrdinalIgnoreCase))) continue;
            if (++count > 100000) throw new InvalidDataException("Maintenance tree exceeds limit.");
            if ((attr & FileAttributes.Directory) != 0) pending.Push(entry);
            else yield return (relative, entry);
        }
    }

    public static bool Same(IReadOnlyDictionary<string,string> a, IReadOnlyDictionary<string,string> b) =>
        a.Count == b.Count && a.All(x => b.TryGetValue(x.Key, out var hash) && Equal(x.Value, hash));
    public static bool Equal(string? a, string? b) => a is not null && b is not null &&
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static void WriteNewJson<T>(string path, T value)
    {
        RejectLinks(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(output, value);
            output.Flush(true);
        }
        File.Move(temporary, path);
    }

    public static WorkerUpgradeRecord Snapshot(string data, WorkerUpgradeRecord record, CancellationToken ct, CRS.Installer.Core.Diagnostics.InstallationProgress? progress = null)
    {
        var original = Inventory(data, true, ct);
        RequireEssential(original);
        var root = Child(data, "maintenance/" + Guid.ParseExact(record.Id, "N").ToString("N"));
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("Snapshot transaction directory already exists.");
        var dest = Child(root, "snapshot");
        var bytes = original.Keys.Sum(x => new FileInfo(Child(data, x)).Length);
        if (new DriveInfo(Path.GetPathRoot(data)!).AvailableFreeSpace < checked(bytes + 64L * 1024 * 1024))
            throw new IOException("Insufficient free space for a complete snapshot.");
        Directory.CreateDirectory(dest);
        var completed = 0;
        progress?.ReportFiles(0, original.Count);
        foreach (var (relative, hash) in original)
        {
            ct.ThrowIfCancellationRequested();
            var source = Child(data, relative);
            var target = Child(dest, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var input = File.OpenRead(source))
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { input.CopyTo(output); output.Flush(true); }
            if (!Equal(hash, Hash(target)) || !Equal(hash, Hash(source))) throw new IOException("Snapshot changed during copy.");
            if (++completed % 20 == 0 || completed == original.Count) progress?.ReportFiles(completed, original.Count);
        }
        var manifest = Child(root, "snapshot.json");
        WriteNewJson(manifest, new SnapshotManifest(1, record.PreviousReleaseHash, original));
        record = record with { BackupManifestHash = Hash(manifest) };
        if (!Same(VerifySnapshot(data, record, ct), Inventory(data, true, ct)))
            throw new IOException("Live data changed during snapshot.");
        return record;
    }

    public static Dictionary<string,string> VerifySnapshot(string data, WorkerUpgradeRecord record, CancellationToken ct, CRS.Installer.Core.Diagnostics.InstallationProgress? progress = null)
    {
        var root = Child(data, "maintenance/" + Guid.ParseExact(record.Id, "N").ToString("N"));
        var path = Child(root, "snapshot.json");
        if (new FileInfo(path).Length > 32L * 1024 * 1024 || !Equal(Hash(path), record.BackupManifestHash))
            throw new InvalidDataException("Snapshot manifest digest mismatch.");
        var manifest = JsonSerializer.Deserialize<SnapshotManifest>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("Snapshot manifest missing.");
        if (manifest.Format != 1 || manifest.ReleaseHash != record.PreviousReleaseHash || manifest.Files is null ||
            manifest.Files.Count is < 2 or > 100000) throw new InvalidDataException("Snapshot manifest invalid.");
        RequireEssential(manifest.Files);
        var actual = Inventory(Child(root, "snapshot"), false, ct);
        foreach (var relative in manifest.Files.Keys) _ = Child(root, "snapshot/" + relative);
        if (!Same(manifest.Files, actual)) throw new InvalidDataException("Snapshot file inventory differs from manifest.");
        return actual;
    }

    private static void RequireEssential<T>(IReadOnlyDictionary<string,T> files)
    {
        if (!files.ContainsKey("service-key.dpapi") || !files.ContainsKey("scheduler-config.db"))
            throw new InvalidDataException("Worker key or scheduler database missing.");
    }
}
