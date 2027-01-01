using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using CRS.Common.Integrity;
using CRS.IO;
using static CRS.Worker.Service.WindowsSnapshotFormat;

namespace CRS.Worker.Service;

/// <summary>仅暂存，调用方须提供独立受限空目录和已核验的发行指纹。禁止用于活动目录或直接启动。</summary>
internal static class WindowsRecoveryStaging
{
    private const string Pending = "pending";
    private const string Ready = "verified";
    private const string KeyFolder = "target-key";

    internal static async Task<WindowsSnapshotFacts> StageAsync(Stream transfer, string root, Guid id, string source,
        string target, byte[] secret, CancellationToken token, Action? keyFlushed = null)
    {
        CheckRoot(root, target, token);
        if (Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("暂存目录必须为空。");
        using var lease = new FileStream(Path.Combine(root, "stage.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var pending = Directory.CreateDirectory(Path.Combine(root, Pending)).FullName;
        WindowsSnapshotTransfer.Extract(transfer, pending, id, source, secret, token);
        var facts = await CheckAsync(root, pending, id, source, target, secret, true, token, keyFlushed);
        token.ThrowIfCancellationRequested();
        Directory.Move(pending, Path.Combine(root, Ready));
        return facts;
    }

    internal static async Task<WindowsSnapshotFacts> VerifyAsync(string root, Guid id, string source,
        string target, byte[] secret, CancellationToken token)
    {
        CheckRoot(root, target, token);
        using var lease = new FileStream(Path.Combine(root, "stage.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (Path.Exists(Path.Combine(root, Pending)) || !Directory.Exists(Path.Combine(root, Ready)))
            throw new InvalidDataException("未完成的暂存不能使用。");
        return await CheckAsync(root, Path.Combine(root, Ready), id, source, target, secret, false, token, null);
    }

    private static void CheckRoot(string root, string target, CancellationToken token)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = (SecurityIdentifier)new NTAccount("NT SERVICE", "CRSBackgroundService").Translate(typeof(SecurityIdentifier));
        if (!ContentFingerprint.IsSha256Hex(target) || identity.User?.IsWellKnown(WellKnownSidType.LocalServiceSid) != true ||
            !new WindowsPrincipal(identity).IsInRole(sid)) throw new UnauthorizedAccessException("目标服务身份不符。");
        StorageSecurity.Validate(root, false, token);
    }

    private static async Task<WindowsSnapshotFacts> CheckAsync(string root, string stage, Guid id, string source,
        string target, byte[] secret, bool create, CancellationToken token, Action? keyFlushed)
    {
        StorageSecurity.Validate(root, false, token);
        var manifest = ReadBounded(Path.Combine(stage, Manifest), MaxManifestBytes);
        var files = ReadManifest(manifest, id, source);
        var data = Path.Combine(stage, "data");
        await CheckDataFilesAsync(data, files, (path, _) => StorageSecurity.RejectLinks(path), token);
        var digest = SHA256.HashData(manifest);
        using var recovered = ServiceKeyRecoveryEnvelope.Open(ReadBounded(Path.Combine(stage, Envelope),
            ServiceKeyRecoveryEnvelope.Size), secret, id, digest);
        var key = recovered.Copy();
        try
        {
            var facts = WindowsSnapshotDatabaseChecks.Read(data, files, key, token);
            if (facts.UnresolvedEvidenceHashes != 0) throw new InvalidDataException("恢复包缺少原件。");
            // 密钥与数据分目录，暂存内容不能被当作已安装的 Worker 数据目录。
            var folder = Path.Combine(stage, KeyFolder);
            var receipt = Path.Combine(stage, "receipt.bin");
            var binding = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Format = 1, id, source, target, digest, facts }));
            if (create)
            {
                Directory.CreateDirectory(folder);
                ServiceKey.WriteNew(folder, key);
                keyFlushed?.Invoke();
                using var output = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                output.Write(ServiceKeyRecoveryEnvelope.Seal(key, secret, id, binding));
                output.Flush(true);
            }
            StorageSecurity.Validate(root, false, token);
            using var proof = ServiceKeyRecoveryEnvelope.Open(ReadBounded(receipt, ServiceKeyRecoveryEnvelope.Size), secret, id, binding);
            var local = ServiceKey.OpenExisting(folder);
            try
            {
                var signed = proof.Copy();
                try
                {
                    if (!CryptographicOperations.FixedTimeEquals(local, key) || !CryptographicOperations.FixedTimeEquals(local, signed) ||
                        WindowsSnapshotDatabaseChecks.Read(data, files, local, token) != facts)
                        throw new InvalidDataException("目标密钥与恢复资料不符。");
                }
                finally { CryptographicOperations.ZeroMemory(signed); }
            }
            finally { CryptographicOperations.ZeroMemory(local); }
            return facts;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] ReadBounded(string path, int limit)
    {
        StorageSecurity.RejectLinks(path);
        using var input = File.OpenRead(path);
        if (input.Length < 1 || input.Length > limit) throw new InvalidDataException("暂存元数据长度无效。");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }
}
