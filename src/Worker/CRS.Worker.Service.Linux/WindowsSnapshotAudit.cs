using System.Security.Cryptography;
using System.Text.Json;
using CRS.Common.Integrity;
using CRS.IO;
using CRS.Worker.Ipc;

namespace CRS.Worker.Service.Linux;

internal sealed record WindowsSnapshotAuditReport(Guid BundleId, string SourceReleaseSha256, int Files,
    int VerifiableRawFiles, WindowsSnapshotFacts Facts);

internal sealed class VerifiedWindowsSnapshot(string root, string data, byte[] manifest, IReadOnlyDictionary<string, string> files,
    ServiceKeyRecoveryEnvelope.RecoveredKey key, WindowsSnapshotAuditReport report) : IDisposable
{
    internal string Root { get; } = root;
    internal string Data { get; } = data;
    internal byte[] Manifest { get; } = manifest;
    internal IReadOnlyDictionary<string, string> Files { get; } = files;
    internal WindowsSnapshotAuditReport Report { get; } = report;

    internal WindowsSnapshotFacts ReadTarget(string dataPath, CancellationToken token)
    {
        var bytes = key.Copy();
        try { return WindowsSnapshotDatabaseChecks.Read(dataPath, Files, bytes, token, LinuxWorkerHost.Database); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal byte[] SealReceipt(byte[] receipt, byte[] recoverySecret)
    {
        var bytes = key.Copy();
        try { return ServiceKeyRecoveryEnvelope.Seal(bytes, recoverySecret, Report.BundleId, SHA256.HashData(receipt)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public void Dispose() => key.Dispose();
}

internal static class WindowsSnapshotAudit
{
    internal const string Scheduler = "scheduler-config.db";
    internal const string Budgets = "source-budgets.db";
    internal const string Watch = "plugins/crs.xueqiu-watch/opinions.db";
    internal const string Market = "plugins/crs.national-team/data/market.db";
    internal const string SourcePolicy = "plugins/crs.national-team/data/source-policy.db";
    internal const string RawDirectory = "plugins/crs.national-team/raw";
    private const string Manifest = "bundle.json";
    private const string Envelope = "service-key.envelope";
    private static readonly string[] RequiredFiles = [Scheduler, Budgets, Watch, Market, SourcePolicy];
    private static readonly string[] Directories =
        ["plugins", "plugins/crs.xueqiu-watch", "plugins/crs.national-team", "plugins/crs.national-team/data", RawDirectory];

    internal static async Task<WindowsSnapshotAuditReport> VerifyAsync(string bundlePath, Guid expectedId, string expectedSourceRelease,
        byte[] recoverySecret, CancellationToken token)
    {
        using var verified = await OpenVerifiedAsync(bundlePath, expectedId, expectedSourceRelease, recoverySecret, token);
        return verified.Report;
    }

    internal static async Task<VerifiedWindowsSnapshot> OpenVerifiedAsync(string bundlePath, Guid expectedId, string expectedSourceRelease,
        byte[] recoverySecret, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(bundlePath) || expectedId == Guid.Empty || !ContentFingerprint.IsSha256Hex(expectedSourceRelease))
            throw new ArgumentException("缺少有效的恢复包绝对路径、预期包标识或源发行指纹。");
        var root = PhysicalPathGuard.RejectLinks(bundlePath);
        if (OperatingSystem.IsLinux()) LinuxSocketIdentity.RequirePrivateDirectory(root);
        var manifest = await ReadMetadataAsync(root, Manifest, 32 * 1024 * 1024, token);
        var envelope = await ReadMetadataAsync(root, Envelope, ServiceKeyRecoveryEnvelope.Size, token);
        var recovered = ServiceKeyRecoveryEnvelope.Open(envelope, recoverySecret, expectedId, SHA256.HashData(manifest));
        try
        {
            var files = ReadManifest(manifest, expectedId, expectedSourceRelease);
            var data = PhysicalPathGuard.Child(root, "data");
            await CheckFilesAsync(root, data, files, token);

            var key = recovered.Copy();
            WindowsSnapshotFacts facts;
            try { facts = WindowsSnapshotDatabaseChecks.Read(data, files, key, token); }
            finally { CryptographicOperations.ZeroMemory(key); }

            // 只对未发生变化的冷备份出具摘要。验包不创建工作库或保存解封后的密钥。
            await CheckFilesAsync(root, data, files, token);
            var checkedManifest = await ReadMetadataAsync(root, Manifest, 32 * 1024 * 1024, token);
            var checkedEnvelope = await ReadMetadataAsync(root, Envelope, ServiceKeyRecoveryEnvelope.Size, token);
            if (!manifest.AsSpan().SequenceEqual(checkedManifest) || !envelope.AsSpan().SequenceEqual(checkedEnvelope))
                throw new InvalidDataException("恢复包元数据在检查期间改变。");
            var report = new WindowsSnapshotAuditReport(expectedId, expectedSourceRelease.ToLowerInvariant(), files.Count,
                files.Count - RequiredFiles.Length, facts);
            return new(root, data, manifest, files, recovered, report);
        }
        catch
        {
            recovered.Dispose();
            throw;
        }
    }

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
            if (files.Count >= 100_000 || !ContentFingerprint.IsSha256Hex(hash) || !portableNames.Add(entry.Name) || !AllowedDataFile(entry.Name, hash!))
                throw new InvalidDataException("恢复包清单含未获支持的路径、摘要或重复文件。");
            files.Add(entry.Name, hash!);
        }
        if (RequiredFiles.Any(path => !files.ContainsKey(path))) throw new InvalidDataException("恢复包缺少必需的业务或调度库。");
        return files;
    }

    private static bool AllowedDataFile(string path, string digest)
    {
        if (RequiredFiles.Contains(path, StringComparer.Ordinal)) return true;
        return string.Equals(path, $"{RawDirectory}/{digest.ToUpperInvariant()}.raw", StringComparison.Ordinal);
    }

    private static async Task CheckFilesAsync(string root, string data, Dictionary<string, string> files, CancellationToken token)
    {
        RequireEntries(root, [Manifest, "data", Envelope]);
        await CheckDataFilesAsync(data, files, token);
    }

    internal static async Task CheckDataFilesAsync(string data, IReadOnlyDictionary<string, string> files, CancellationToken token,
        bool staged = false)
    {
        var remaining = files.Keys.ToHashSet(StringComparer.Ordinal);
        await WalkAsync(data, "");
        if (remaining.Count != 0) throw new InvalidDataException("恢复包缺少清单文件。");

        async Task WalkAsync(string directory, string prefix)
        {
            RequireEntry(directory, directory: true);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                var relative = prefix + Path.GetFileName(entry);
                if (Directories.Contains(relative, StringComparer.Ordinal))
                {
                    await WalkAsync(entry, relative + "/");
                    continue;
                }
                if (staged && relative == WindowsSnapshotStaging.PendingMarker) continue;
                if (staged && relative == Scheduler) throw new InvalidDataException("暂存调度库应采用 Linux 文件名。");
                if (staged && relative == LinuxWorkerHost.Database) relative = Scheduler;
                if (!remaining.Remove(relative)) throw new InvalidDataException("恢复包包含清单外文件或目录。");
                RequireEntry(entry, directory: false);
                await using var stream = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
                var digest = await SHA256.HashDataAsync(stream, token);
                if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(files[relative])))
                    throw new InvalidDataException("恢复包文件摘要不符。");
            }
        }
    }

    internal static void RequireEntries(string directory, string[] expected)
    {
        RequireEntry(directory, directory: true);
        if (!Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal)
            .SequenceEqual(expected.Order(StringComparer.Ordinal)))
            throw new InvalidDataException("恢复包目录与已知文件集合不符。");
    }

    internal static async Task<byte[]> ReadMetadataAsync(string root, string name, int maxLength, CancellationToken token)
    {
        var path = PhysicalPathGuard.Child(root, name);
        RequireEntry(path, directory: false);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        if (stream.Length is 0 || stream.Length > maxLength) throw new InvalidDataException("恢复包元数据长度无效。");
        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, token);
        if (stream.Length != bytes.Length) throw new InvalidDataException("恢复包元数据长度变化。");
        return bytes;
    }

    internal static void RequireEntry(string path, bool directory)
    {
        PhysicalPathGuard.RejectLinks(path);
        if (OperatingSystem.IsLinux()) LinuxSocketIdentity.RequireSnapshotEntry(path, directory);
        else if (directory ? !Directory.Exists(path) : !File.Exists(path)) throw new InvalidDataException("恢复包文件类型不符。");
    }
}
