using System.Security.Cryptography;
using System.Text.Json;
using CRS.Common.Integrity;

namespace CRS.Worker.Service;

internal static class WindowsSnapshotFormat
{
    internal const string Scheduler = "scheduler-config.db";
    internal const string Budgets = "source-budgets.db";
    internal const string Watch = "plugins/crs.xueqiu-watch/opinions.db";
    internal const string Market = "plugins/crs.national-team/data/market.db";
    internal const string SourcePolicy = "plugins/crs.national-team/data/source-policy.db";
    internal const string RawDirectory = "plugins/crs.national-team/raw";
    internal const string Manifest = "bundle.json";
    internal const string Envelope = "service-key.envelope";
    internal const int MaxFiles = 100_000;
    internal const int MaxManifestBytes = 32 * 1024 * 1024;
    internal static IReadOnlyList<string> RequiredFiles { get; } = Array.AsReadOnly(new[] { Scheduler, Budgets, Watch, Market, SourcePolicy });
    private static readonly string[] Directories =
        ["plugins", "plugins/crs.xueqiu-watch", "plugins/crs.national-team", "plugins/crs.national-team/data", RawDirectory];

    internal static Dictionary<string, string> ReadManifest(byte[] json, Guid expectedId, string expectedSourceRelease)
    {
        using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
        var manifest = parsed.RootElement.EnumerateObject().ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal);
        if (manifest.Count != 5 || !manifest.TryGetValue("Format", out var format) || format.GetInt32() != 1 ||
            !manifest.TryGetValue("SourcePlatform", out var platform) || platform.GetString() is not ("win-x64" or "win-arm64") ||
            !manifest.TryGetValue("BundleId", out var bundle) || bundle.GetGuid() != expectedId ||
            !manifest.TryGetValue("SourceReleaseSha256", out var release) ||
            !string.Equals(release.GetString(), expectedSourceRelease, StringComparison.OrdinalIgnoreCase) ||
            !manifest.TryGetValue("Files", out var listedFiles))
            throw new InvalidDataException("恢复包格式、身份或源发行指纹不符。");

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var portableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in listedFiles.EnumerateObject())
        {
            var hash = entry.Value.GetString();
            if (files.Count >= MaxFiles || !ContentFingerprint.IsSha256Hex(hash) || !portableNames.Add(entry.Name) ||
                !(RequiredFiles.Contains(entry.Name, StringComparer.Ordinal) || entry.Name == RawRelativePath(hash!)))
                throw new InvalidDataException("恢复包清单含未获支持的路径、摘要或重复文件。");
            files.Add(entry.Name, hash!);
        }
        if (RequiredFiles.Any(path => !files.ContainsKey(path))) throw new InvalidDataException("恢复包缺少必需的业务或调度库。");
        return files;
    }

    internal static string RawRelativePath(string digest) => $"{RawDirectory}/{digest.ToUpperInvariant()}.raw";

    internal static async Task CheckDataFilesAsync(string data, IReadOnlyDictionary<string, string> files, Action<string, bool> requireEntry,
        CancellationToken token, Func<string, string?>? map = null)
    {
        var remaining = files.Keys.ToHashSet(StringComparer.Ordinal);
        await WalkAsync(data, "").ConfigureAwait(false);
        if (remaining.Count != 0) throw new InvalidDataException("恢复包缺少清单文件。");

        async Task WalkAsync(string directory, string prefix)
        {
            requireEntry(directory, true);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                var relative = prefix + Path.GetFileName(entry);
                if (Directories.Contains(relative, StringComparer.Ordinal))
                {
                    await WalkAsync(entry, relative + "/").ConfigureAwait(false);
                    continue;
                }
                if (map is not null)
                {
                    var mapped = map(relative);
                    if (mapped is null) continue;
                    relative = mapped;
                }
                if (!remaining.Remove(relative)) throw new InvalidDataException("恢复包包含清单外文件或目录。");
                requireEntry(entry, false);
                var digest = await HashFileAsync(entry, token).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(files[relative])))
                    throw new InvalidDataException("恢复包文件摘要不符。");
            }
        }
    }

    internal static async Task<byte[]> HashFileAsync(string file, CancellationToken token)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        return await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
    }
}
