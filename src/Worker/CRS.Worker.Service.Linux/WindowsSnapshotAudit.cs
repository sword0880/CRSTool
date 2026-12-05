using System.Security.Cryptography;
using CRS.Common.Integrity;
using CRS.IO;
using CRS.Worker.Ipc;
using static CRS.Worker.Service.WindowsSnapshotFormat;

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
        var manifest = await ReadMetadataAsync(root, Manifest, MaxManifestBytes, token);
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
            var checkedManifest = await ReadMetadataAsync(root, Manifest, MaxManifestBytes, token);
            var checkedEnvelope = await ReadMetadataAsync(root, Envelope, ServiceKeyRecoveryEnvelope.Size, token);
            if (!manifest.AsSpan().SequenceEqual(checkedManifest) || !envelope.AsSpan().SequenceEqual(checkedEnvelope))
                throw new InvalidDataException("恢复包元数据在检查期间改变。");
            var report = new WindowsSnapshotAuditReport(expectedId, expectedSourceRelease.ToLowerInvariant(), files.Count,
                files.Count - RequiredFiles.Count, facts);
            return new(root, data, manifest, files, recovered, report);
        }
        catch
        {
            recovered.Dispose();
            throw;
        }
    }

    private static async Task CheckFilesAsync(string root, string data, Dictionary<string, string> files, CancellationToken token)
    {
        RequireEntries(root, [Manifest, "data", Envelope]);
        await CheckDataFilesAsync(data, files, token);
    }

    internal static Task CheckDataFilesAsync(string data, IReadOnlyDictionary<string, string> files, CancellationToken token,
        bool staged = false) => WindowsSnapshotFormat.CheckDataFilesAsync(data, files, RequireEntry, token, staged ? MapStagedFile : null);

    private static string? MapStagedFile(string relative) => relative switch
    {
        WindowsSnapshotStaging.PendingMarker => null,
        Scheduler => throw new InvalidDataException("暂存调度库应采用 Linux 文件名。"),
        LinuxWorkerHost.Database => Scheduler,
        _ => relative
    };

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
