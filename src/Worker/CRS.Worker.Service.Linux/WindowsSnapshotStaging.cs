using System.Security.Cryptography;
using System.Text.Json;
using CRS.Common.Integrity;
using CRS.IO;
using CRS.Worker.Ipc;

namespace CRS.Worker.Service.Linux;

internal sealed record WindowsSnapshotStageReceipt(int Format, Guid BundleId, string SourceManifestSha256,
    string TargetReleaseSha256, WindowsSnapshotAuditReport SourceAudit);

internal static class WindowsSnapshotStaging
{
    internal const string PendingMarker = "restore-pending";
    internal const string ReceiptName = "stage.json";
    internal const string EnvelopeName = "staged-service-key.envelope";
    internal const string SourceManifestName = "source-manifest.json";
    private const string StateDirectory = "state";
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static Task<WindowsSnapshotStageReceipt> StageAsync(string bundle, Guid expectedId, string sourceRelease,
        string stagingDirectory, string targetProgram, string targetRelease, byte[] recoverySecret, CancellationToken token) =>
        StageFromAsync(bundle, expectedId, sourceRelease, stagingDirectory, targetProgram, targetRelease, recoverySecret, encrypted: false, token);

    internal static Task<WindowsSnapshotStageReceipt> StageTransferAsync(string transfer, Guid expectedId, string sourceRelease,
        string stagingDirectory, string targetProgram, string targetRelease, byte[] recoverySecret, CancellationToken token) =>
        StageFromAsync(transfer, expectedId, sourceRelease, stagingDirectory, targetProgram, targetRelease, recoverySecret, encrypted: true, token);

    private static async Task<WindowsSnapshotStageReceipt> StageFromAsync(string source, Guid expectedId, string sourceRelease,
        string stagingDirectory, string targetProgram, string targetRelease, byte[] recoverySecret, bool encrypted, CancellationToken token)
    {
        var staging = RequireStagingRoot(stagingDirectory, source);
        var destination = PhysicalPathGuard.Child(staging, expectedId.ToString("N"));
        var targetFingerprint = await ReadTargetFingerprintAsync(targetProgram, targetRelease, token);
        using var lease = new FileStream(PhysicalPathGuard.Child(staging, "staging.lock"), FileOptionsFor(FileMode.OpenOrCreate, FileAccess.Write));
        RequireAbsent(destination);
        if (!encrypted)
            return await StageBundleAsync(source, expectedId, sourceRelease, staging, destination, targetFingerprint, recoverySecret, token);

        var transfer = PhysicalPathGuard.RejectLinks(source);
        if (OperatingSystem.IsLinux()) LinuxSocketIdentity.RequirePrivateDirectory(Path.GetDirectoryName(transfer)!);
        WindowsSnapshotAudit.RequireEntry(transfer, directory: false);
        var receiveName = ".receive-" + Guid.NewGuid().ToString("N");
        var scratch = CreatePrivateDirectory(PhysicalPathGuard.Child(staging, receiveName));
        try
        {
            using (var input = new FileStream(transfer, FileMode.Open, FileAccess.Read, FileShare.Read))
                WindowsSnapshotTransfer.Extract(input, scratch, expectedId, sourceRelease, recoverySecret, token);
            return await StageBundleAsync(scratch, expectedId, sourceRelease, staging, destination, targetFingerprint, recoverySecret, token);
        }
        finally { Directory.Delete(PhysicalPathGuard.Child(staging, receiveName), recursive: true); }
    }

    private static async Task<WindowsSnapshotStageReceipt> StageBundleAsync(string bundle, Guid expectedId, string sourceRelease, string staging,
        string destination, string targetFingerprint, byte[] recoverySecret, CancellationToken token)
    {
        using var verified = await WindowsSnapshotAudit.OpenVerifiedAsync(bundle, expectedId, sourceRelease, recoverySecret, token);

        var scratchName = ".stage-" + Guid.NewGuid().ToString("N");
        var scratch = PhysicalPathGuard.Child(staging, scratchName);
        CreatePrivateDirectory(scratch);
        var published = false;
        try
        {
            var state = CreatePrivateDirectory(Path.Combine(scratch, StateDirectory));
            var scheduled = CreatePrivateDirectory(Path.Combine(state, LinuxWorkerHost.ScheduledBusinessDirectory));
            // 暂存目录、状态根和可直接指定的业务状态目录均拒绝正常 Worker 启动。
            foreach (var directory in new[] { scratch, state, scheduled })
                await WritePrivateAsync(Path.Combine(directory, PendingMarker), expectedId.ToByteArray(), token);
            await CopyDataAsync(verified.Data, scheduled, verified.Files, fromStaging: false, token);
            if (verified.ReadTarget(scheduled, token) != verified.Report.Facts)
                throw new InvalidDataException("暂存资料的只读对账与源包不符。");

            var receipt = new WindowsSnapshotStageReceipt(1, expectedId, ContentFingerprint.Sha256(verified.Manifest), targetFingerprint, verified.Report);
            var receiptBytes = JsonSerializer.SerializeToUtf8Bytes(receipt);
            await WritePrivateAsync(Path.Combine(scratch, SourceManifestName), verified.Manifest, token);
            await WritePrivateAsync(Path.Combine(scratch, ReceiptName), receiptBytes, token);
            await WritePrivateAsync(Path.Combine(scratch, EnvelopeName), verified.SealReceipt(receiptBytes, recoverySecret), token);
            token.ThrowIfCancellationRequested();
            RequireAbsent(destination);
            Directory.Move(scratch, destination);
            published = true;
            return receipt;
        }
        finally
        {
            if (!published) Directory.Delete(PhysicalPathGuard.Child(staging, scratchName), recursive: true);
        }
    }

    internal static async Task<WindowsSnapshotStageReceipt> VerifyAsync(string stagePath, Guid expectedId, string sourceRelease,
        string targetProgram, string targetRelease, byte[] recoverySecret, CancellationToken token)
        => await WithVerifiedAsync(stagePath, expectedId, sourceRelease, targetProgram, targetRelease, recoverySecret, null, token);

    internal static async Task<WindowsSnapshotStageReceipt> WithVerifiedAsync(string stagePath, Guid expectedId, string sourceRelease,
        string targetProgram, string targetRelease, byte[] recoverySecret,
        Func<string, IReadOnlyDictionary<string, string>, WindowsSnapshotStageReceipt, byte[], Task>? use, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(stagePath) || !ContentFingerprint.IsSha256Hex(sourceRelease))
            throw new ArgumentException("暂存路径或源发行指纹无效。");
        var stage = PhysicalPathGuard.RejectLinks(stagePath);
        if (OperatingSystem.IsLinux()) LinuxSocketIdentity.RequirePrivateDirectory(stage);
        var targetFingerprint = await ReadTargetFingerprintAsync(targetProgram, targetRelease, token);
        WindowsSnapshotAudit.RequireEntries(stage, [StateDirectory, PendingMarker, SourceManifestName, ReceiptName, EnvelopeName]);
        var state = PhysicalPathGuard.Child(stage, StateDirectory);
        WindowsSnapshotAudit.RequireEntries(state, [PendingMarker, LinuxWorkerHost.ScheduledBusinessDirectory]);
        var scheduled = PhysicalPathGuard.Child(state, LinuxWorkerHost.ScheduledBusinessDirectory);
        var receiptBytes = await WindowsSnapshotAudit.ReadMetadataAsync(stage, ReceiptName, 64 * 1024, token);
        var envelope = await WindowsSnapshotAudit.ReadMetadataAsync(stage, EnvelopeName, ServiceKeyRecoveryEnvelope.Size, token);
        using var recovered = ServiceKeyRecoveryEnvelope.Open(envelope, recoverySecret, expectedId, SHA256.HashData(receiptBytes));
        var receipt = JsonSerializer.Deserialize<WindowsSnapshotStageReceipt>(receiptBytes);
        var sourceManifest = await WindowsSnapshotAudit.ReadMetadataAsync(stage, SourceManifestName, 32 * 1024 * 1024, token);
        if (receipt is not { Format: 1, SourceAudit: { } audit } || receipt.BundleId != expectedId || audit.BundleId != expectedId ||
            !string.Equals(audit.SourceReleaseSha256, sourceRelease, StringComparison.OrdinalIgnoreCase) ||
            receipt.TargetReleaseSha256 != targetFingerprint || receipt.SourceManifestSha256 != ContentFingerprint.Sha256(sourceManifest))
            throw new InvalidDataException("暂存回执与源包或目标发行不符。");

        var files = WindowsSnapshotFormat.ReadManifest(sourceManifest, expectedId, sourceRelease);
        if (files.Count != audit.Files || files.Keys.Count(path => path.StartsWith(WindowsSnapshotFormat.RawDirectory + "/", StringComparison.Ordinal)) != audit.VerifiableRawFiles)
            throw new InvalidDataException("暂存回执的文件统计与验证清单不符。");
        await CheckPendingStateAsync();
        var key = recovered.Copy();
        try
        {
            if (WindowsSnapshotDatabaseChecks.Read(scheduled, files, key, token, LinuxWorkerHost.Database) != audit.Facts)
                throw new InvalidDataException("暂存资料与认证的对账结果不符。");

            await CheckPendingStateAsync();
            await RequireUnchangedAsync(ReceiptName, receiptBytes, 64 * 1024);
            await RequireUnchangedAsync(EnvelopeName, envelope, ServiceKeyRecoveryEnvelope.Size);
            await RequireUnchangedAsync(SourceManifestName, sourceManifest, 32 * 1024 * 1024);
            if (use is not null) await use(scheduled, files, receipt, key);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
        return receipt;

        async Task CheckPendingStateAsync()
        {
            foreach (var directory in new[] { stage, state, scheduled })
            {
                var marker = await WindowsSnapshotAudit.ReadMetadataAsync(directory, PendingMarker, 16, token);
                if (!marker.AsSpan().SequenceEqual(expectedId.ToByteArray())) throw new InvalidDataException("暂存待激活标记无效。");
            }
            await WindowsSnapshotAudit.CheckDataFilesAsync(scheduled, files, token, staged: true);
        }

        async Task RequireUnchangedAsync(string name, byte[] before, int length)
        {
            var after = await WindowsSnapshotAudit.ReadMetadataAsync(stage, name, length, token);
            if (!before.AsSpan().SequenceEqual(after)) throw new InvalidDataException("暂存元数据在检查期间改变。");
        }
    }

    internal static async Task CopyDataAsync(string source, string destination, IReadOnlyDictionary<string, string> files,
        bool fromStaging, CancellationToken token)
    {
        foreach (var (relative, digest) in files)
        {
            var mapped = relative == WindowsSnapshotFormat.Scheduler ? LinuxWorkerHost.Database : relative;
            var input = PhysicalPathGuard.Child(source, fromStaging ? mapped : relative);
            WindowsSnapshotAudit.RequireEntry(input, directory: false);
            var target = PhysicalPathGuard.Child(destination, mapped);
            EnsurePrivateParents(destination, mapped);
            await CopyVerifiedAsync(input, target, digest, token);
        }
    }

    private static string RequireStagingRoot(string path, string bundle)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(bundle))
            throw new ArgumentException("暂存目录和源恢复包需要绝对路径。");
        var staging = Path.TrimEndingDirectorySeparator(PhysicalPathGuard.RejectLinks(path));
        var source = Path.TrimEndingDirectorySeparator(PhysicalPathGuard.RejectLinks(bundle));
        if (Contains(staging, source) || Contains(source, staging))
            throw new InvalidDataException("暂存目录与源恢复包必须独立。");
        if (OperatingSystem.IsLinux())
        {
            LinuxSocketIdentity.RequirePrivateDirectory(staging);
            foreach (var reserved in new[] { "/var/lib/crs-worker-trial", "/var/lib/crs-worker-trial-maintenance", "/etc/crs-worker-trial", "/run/crs-worker-trial", "/opt/crs-worker-trial" })
                if (Contains(reserved, staging) || Contains(staging, reserved))
                    throw new InvalidDataException("暂存目录与试运行服务目录必须独立。");
        }
        else if (!Directory.Exists(staging)) throw new DirectoryNotFoundException("暂存目录缺失。");
        for (var ancestor = staging; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
            if (Path.Exists(Path.Combine(ancestor, "owner.lock")) || Path.Exists(Path.Combine(ancestor, PendingMarker)))
                throw new InvalidDataException("不能在 Worker 状态或已有暂存中创建恢复点。");
        return staging;
    }

    private static bool Contains(string parent, string child)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return parent.Equals(child, comparison) || child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, comparison);
    }

    private static async Task<string> ReadTargetFingerprintAsync(string targetProgram, string expected, CancellationToken token)
    {
        if (!ContentFingerprint.IsSha256Hex(expected)) throw new ArgumentException("目标发行指纹无效。");
        var path = PhysicalPathGuard.Child(targetProgram, "SHA256SUMS");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, FileOptions.Asynchronous);
        if (stream.Length is < 1 or > 1024 * 1024) throw new InvalidDataException("目标发行清单长度无效。");
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
        if (!digest.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("目标发行清单指纹不符。");
        return digest.ToLowerInvariant();
    }

    private static void EnsurePrivateParents(string root, string relative)
    {
        var parts = relative.Split('/');
        for (var index = 0; index < parts.Length - 1; index++)
            root = CreatePrivateDirectory(PhysicalPathGuard.Child(root, parts[index]));
    }

    internal static string CreatePrivateDirectory(string path) => OperatingSystem.IsLinux()
        ? Directory.CreateDirectory(path, PrivateDirectory).FullName : Directory.CreateDirectory(path).FullName;

    private static FileStreamOptions FileOptionsFor(FileMode mode, FileAccess access)
    {
        var options = new FileStreamOptions { Mode = mode, Access = access, Options = FileOptions.Asynchronous, Share = FileShare.None };
        if (OperatingSystem.IsLinux()) options.UnixCreateMode = PrivateFile;
        return options;
    }

    private static async Task CopyVerifiedAsync(string inputPath, string outputPath, string expected, CancellationToken token)
    {
        await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        await using var output = new FileStream(outputPath, FileOptionsFor(FileMode.CreateNew, FileAccess.ReadWrite));
        await input.CopyToAsync(output, token);
        output.Flush(flushToDisk: true);
        output.Position = 0;
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(output, token));
        if (!digest.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("暂存文件与已认证清单不符。");
    }

    internal static async Task WritePrivateAsync(string path, byte[] content, CancellationToken token)
    {
        await using var output = new FileStream(path, FileOptionsFor(FileMode.CreateNew, FileAccess.Write));
        await output.WriteAsync(content, token);
        output.Flush(flushToDisk: true);
    }

    private static void RequireAbsent(string destination)
    {
        PhysicalPathGuard.RejectLinks(destination);
        if (Path.Exists(destination)) throw new IOException("此恢复包已存在暂存，保留原有资料。");
    }
}
