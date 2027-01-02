using System.Text.Json;
using CRS.Installer.Core.Transactions;

namespace CRS.Installer.Core.Packages;

/// <summary>
/// Protected copies of journal-confirmed Worker releases that survive deletion of the program directory.
/// Entries are named by manifest SHA-256 and fully re-verified on every read. Unchanged files may be
/// hard-linked between cache entries, never to the live program tree. Entries are removed only after
/// the current confirmed release has been verified in the cache.
/// </summary>
public sealed class WorkerRecoveryCache(string root, Func<string, string, bool>? link = null,
    Func<string, long>? availableBytes = null, Func<string, bool, bool>? trustedRoot = null)
{
    // The cache shares the system volume with Worker data. Never let it consume the last gigabyte.
    private const long Reserve = 1024L * 1024 * 1024;
    private const long MaximumManifestBytes = 2 * 1024 * 1024;
    private const string StagingPrefix = ".staging-";
    private readonly WorkerPackageVerifier verifier = new();
    private readonly Func<string, long> available = availableBytes ??
        (path => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace);
    private readonly Func<string, bool, bool> trusted = trustedRoot ?? ((path, create) =>
    {
        if (create) Directory.CreateDirectory(path);
        return Directory.Exists(path);
    });

    public string Root { get; } = Path.GetFullPath(root);

    /// <summary>Returns a verified production release, or null when the cache cannot prove one.
    /// Without a digest the version must identify exactly one valid entry.</summary>
    public async Task<PackageVerificationResult?> FindAsync(string version, string? digest, CancellationToken ct = default)
    {
        UpgradeFiles.RejectLinks(Root);
        if (!Directory.Exists(Root) || !trusted(Root, false)) return null;
        if (digest is not null && !IsHash(digest)) return null;
        var names = digest is not null ? [digest.ToUpperInvariant()] : Entries();
        var matches = new List<PackageVerificationResult>();
        foreach (var name in names)
        {
            var entry = UpgradeFiles.Child(Root, name);
            if (!Directory.Exists(entry)) continue;
            if (await VerifyAsync(entry, name, ct) is { } result && result.Manifest!.Version == version)
                matches.Add(result);
        }
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>Caches the verified production release at <paramref name="source"/>.</summary>
    public async Task<bool> StoreAsync(string source, string digest, CancellationToken ct = default)
    {
        if (!IsHash(digest)) throw new ArgumentException("A trusted manifest digest is required.", nameof(digest));
        var name = digest.ToUpperInvariant();
        UpgradeFiles.RejectLinks(Root);
        if (!trusted(Root, true)) return false;
        foreach (var staging in Directory.EnumerateDirectories(Root, StagingPrefix + "*"))
        {
            // 仅回收本缓存使用的 GUID 暂存名，保留同前缀的未知目录。
            var leaf = Path.GetFileName(staging);
            if (leaf.Length == StagingPrefix.Length + 32 && leaf.StartsWith(StagingPrefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(leaf.AsSpan(StagingPrefix.Length), "N", out var id) && leaf == StagingPrefix + id.ToString("N"))
                Discard(staging);
        }
        var target = UpgradeFiles.Child(Root, name);
        // A verified entry is independent of the source, which may since have been damaged.
        if (Directory.Exists(target) && await VerifyAsync(target, name, ct) is not null) return true;
        var package = await verifier.VerifyAsync(source, name, ct);
        if (!package.IsValid || package.Manifest is not { Development: false }) return false;
        if (Directory.Exists(target)) Discard(target);

        var donors = Donors(name);
        var needed = Payload(package).Sum(relative => link is null || Donor(donors, package, relative) is null
            ? new FileInfo(UpgradeFiles.Child(package.PackageDirectory, relative)).Length : 0);
        var initialSpace = available(Root);
        if (initialSpace < checked(needed + Reserve)) return false;
        var spareForFallback = initialSpace - Reserve - needed;
        // A damaged donor only fails verification. Rebuild once by copying from the verified source.
        foreach (var useLinks in link is null ? [false] : new[] { true, false })
        {
            if (!useLinks && link is not null && available(Root) < checked(Payload(package)
                    .Sum(relative => new FileInfo(UpgradeFiles.Child(package.PackageDirectory, relative)).Length) + Reserve))
                return false;
            var staging = UpgradeFiles.Child(Root, StagingPrefix + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(staging);
                foreach (var relative in Payload(package))
                {
                    ct.ThrowIfCancellationRequested();
                    var destination = UpgradeFiles.Child(staging, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    if (useLinks && Donor(donors, package, relative) is { } donor)
                    {
                        if (link!(UpgradeFiles.Child(donor, relative), destination)) continue;
                        // 预检仅为不能复用的文件留了复制空间。累计扣减回退开销，并复查卷上剩余空间。
                        var extra = new FileInfo(UpgradeFiles.Child(package.PackageDirectory, relative)).Length;
                        if (extra > spareForFallback || available(Root) < checked(Reserve + extra)) return false;
                        spareForFallback -= extra;
                    }
                    await using var input = new FileStream(UpgradeFiles.Child(package.PackageDirectory, relative),
                        FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await input.CopyToAsync(output, ct);
                    output.Flush(flushToDisk: true);
                }
                if (await VerifyAsync(staging, name, ct) is null) continue;
                ct.ThrowIfCancellationRequested();
                if (available(Root) < Reserve) return false;
                Directory.Move(staging, target);
                return true;
            }
            finally
            {
                if (Directory.Exists(staging)) Discard(staging);
            }
        }
        return false;
    }

    /// <summary>
    /// Caches the generation proven by the Worker journals and, after a committed upgrade, its previous
    /// generation. Other entries are removed only when the current release is verified in the cache.
    /// Best effort: a cache failure never changes a transaction result.
    /// </summary>
    public async Task<bool> RefreshAsync(string program, string data, CancellationToken ct = default)
    {
        try
        {
            var first = await new JsonInstallationJournal(data).ReadAsync(ct);
            var upgrade = await new WorkerUpgradeJournalStore(data).ReadAsync(ct);
            (string Version, string Digest)? confirmed;
            try { confirmed = InstallationRepairCoordinator.ConfirmedRelease(first, upgrade); }
            catch (InvalidOperationException) { return false; }
            if (confirmed is not { } current) return false;
            var keep = new List<string> { current.Digest };
            var stored = await StoreAsync(program, current.Digest, ct);
            if (upgrade is { Stage: "Committed" } && !UpgradeFiles.Equal(upgrade.PreviousReleaseHash, current.Digest))
            {
                keep.Add(upgrade.PreviousReleaseHash);
                var previous = UpgradeFiles.Paths(program, upgrade).Previous;
                if (Directory.Exists(previous)) await StoreAsync(previous, upgrade.PreviousReleaseHash, ct);
            }
            if (!stored)
            {
                Console.Error.WriteLine("Worker 本地恢复缓存未更新：发行校验未通过、目录不受信任或空间不足。");
                return false;
            }
            Retain(keep);
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.Error.WriteLine("Worker 本地恢复缓存未更新：" + error.GetType().Name);
            return false;
        }
    }

    public void Retain(IEnumerable<string> digests)
    {
        UpgradeFiles.RejectLinks(Root);
        if (!Directory.Exists(Root)) return;
        var allowed = digests.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in Entries().Where(x => !allowed.Contains(x)))
        {
            try { Discard(UpgradeFiles.Child(Root, name)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            { Console.Error.WriteLine("保留旧恢复缓存：" + error.GetType().Name); }
        }
    }

    /// <summary>
    /// Selects the exact old release for repair: the verified installed program, then this cache, then the
    /// pinned published release. Local sources are copied to private staging and re-verified by
    /// <paramref name="copy"/>. When every source fails, the download error propagates and nothing changes.
    /// </summary>
    public static async Task<PackageVerificationResult> ResolveBaselineAsync(string program, string version, string? digest,
        bool allowInstalled, WorkerRecoveryCache? cache, Func<PackageVerificationResult, Task<PackageVerificationResult>> copy,
        Func<Task<PackageVerificationResult>> download, Action<string>? source = null, CancellationToken ct = default)
    {
        if (allowInstalled && digest is not null && InstallationStateDetector.PathExists(program))
        {
            var installed = await new WorkerPackageVerifier().VerifyAsync(program, digest, ct);
            if (installed is { IsValid: true, Manifest: { Development: false } manifest } && manifest.Version == version)
            {
                source?.Invoke("InstalledProgram");
                return await copy(installed);
            }
        }
        if (cache is not null && await cache.FindAsync(version, digest, ct) is { } cached)
        {
            source?.Invoke("RecoveryCache");
            return await copy(cached);
        }
        source?.Invoke("PublishedRelease");
        return await download();
    }

    private async Task<PackageVerificationResult?> VerifyAsync(string entry, string digest, CancellationToken ct)
    {
        var result = await verifier.VerifyAsync(entry, digest, ct);
        return result is { IsValid: true, Manifest.Development: false } ? result : null;
    }

    private string[] Entries() => Directory.EnumerateDirectories(Root)
        .Select(Path.GetFileName).OfType<string>().Where(IsHash).ToArray();

    private static IEnumerable<string> Payload(PackageVerificationResult package)
    {
        foreach (var relative in package.VerifiedFiles) yield return relative;
        yield return "release.json";
        if (File.Exists(UpgradeFiles.Child(package.PackageDirectory, "release.json.p7s"))) yield return "release.json.p7s";
    }

    // Read only the declared inventory of other entries. Final verification of the new entry is authoritative.
    private List<(string Directory, Dictionary<string, string> Files)> Donors(string exclude)
    {
        var donors = new List<(string, Dictionary<string, string>)>();
        foreach (var name in Entries().Where(x => !x.Equals(exclude, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var entry = UpgradeFiles.Child(Root, name);
                var manifest = UpgradeFiles.Child(entry, "release.json");
                if (new FileInfo(manifest).Length is <= 0 or > MaximumManifestBytes) continue;
                using var json = JsonDocument.Parse(File.ReadAllBytes(manifest));
                var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in json.RootElement.GetProperty("files").EnumerateObject())
                    if (file.Value.GetString() is { } hash && IsHash(hash)) files[file.Name.Replace('\\', '/')] = hash;
                donors.Add((entry, files));
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or
                KeyNotFoundException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return donors;
    }

    private static string? Donor(List<(string Directory, Dictionary<string, string> Files)> donors,
        PackageVerificationResult package, string relative) =>
        package.Manifest!.Files.TryGetValue(relative, out var hash)
            ? donors.FirstOrDefault(x => x.Files.TryGetValue(relative, out var other) && UpgradeFiles.Equal(hash, other)).Directory
            : null;

    private static void Discard(string directory)
    {
        // Rejects links before deleting. Deleting a hard-linked file only removes this entry's name.
        _ = UpgradeFiles.Inventory(directory, live: false);
        Directory.Delete(directory, recursive: true);
    }

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
