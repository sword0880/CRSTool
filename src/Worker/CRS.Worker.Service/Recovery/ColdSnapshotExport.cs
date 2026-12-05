using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Common.Integrity;
using CRS.IO;
using CRS.Worker.Ipc;
using Microsoft.Data.Sqlite;
using static CRS.Worker.Service.WindowsSnapshotFormat;

namespace CRS.Worker.Service;

/// <summary>供可信维护宿主使用。调用者身份来自已验证的令牌，工作目录须预先设有本机私有 ACL。</summary>
internal sealed class ColdSnapshotExport : IDisposable
{
    private readonly object gate = new();
    private readonly Guid prepareId;
    private readonly string stage;
    private readonly string destination;
    private readonly string sourceRelease;
    private readonly byte[] manifest;
    private readonly byte[] digest;
    private readonly byte[] challenge;
    private readonly DurableRecoveryExportCoordinator authorization;
    private readonly FileStream maintenance;
    private readonly FileStream ownership;
    private bool disposed;

    private ColdSnapshotExport(Guid prepareId, string stage, string destination, string sourceRelease, byte[] manifest, byte[] digest,
        byte[] challenge, WindowsSnapshotFacts facts,
        DurableRecoveryExportCoordinator authorization, FileStream maintenance, FileStream ownership)
    {
        this.prepareId = prepareId;
        this.stage = stage;
        this.destination = destination;
        this.sourceRelease = sourceRelease;
        this.manifest = manifest;
        this.digest = digest;
        this.challenge = challenge;
        this.authorization = authorization;
        this.maintenance = maintenance;
        this.ownership = ownership;
        Facts = facts;
    }

    internal WindowsSnapshotFacts Facts { get; }
    internal string ManifestSha256 => Convert.ToHexString(digest);

    internal byte[] CopyChallenge()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return challenge.ToArray();
        }
    }

    internal static async Task<ColdSnapshotExport> PrepareAsync(BackgroundCaller caller, Guid prepareId, Guid bundleId,
        string source, string sourceProgram, string expectedSourceRelease, string workRoot, bool console,
        Action auditFault, CancellationToken token = default)
    {
        if (!caller.CanManage || string.IsNullOrWhiteSpace(caller.Sid) || caller.Sid.Length > 184)
            throw new RecoveryExportRefusedException(RecoveryExportFailure.Forbidden);
        if (prepareId == Guid.Empty || bundleId == Guid.Empty || !ContentFingerprint.IsSha256Hex(expectedSourceRelease))
            throw new RecoveryExportRefusedException(RecoveryExportFailure.InvalidRequest);
        ArgumentNullException.ThrowIfNull(auditFault);
        var platform = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "win-x64",
            Architecture.Arm64 => "win-arm64",
            _ => throw new PlatformNotSupportedException("Windows 源发行架构不受支持。")
        };
        source = Path.TrimEndingDirectorySeparator(PhysicalPathGuard.RejectLinks(source));
        workRoot = Path.TrimEndingDirectorySeparator(PhysicalPathGuard.RejectLinks(workRoot));
        sourceProgram = Path.TrimEndingDirectorySeparator(PhysicalPathGuard.RejectLinks(sourceProgram));
        if (Within(source, workRoot) || Within(workRoot, source) || Within(sourceProgram, workRoot) || Within(workRoot, sourceProgram))
            throw new InvalidDataException("导出工作目录必须独立于源数据及程序。");
        StorageSecurity.Validate(workRoot, console, token);

        var destination = PhysicalPathGuard.Child(workRoot, bundleId.ToString("N") + WindowsSnapshotTransfer.Extension);
        var stage = PhysicalPathGuard.Child(workRoot, ".pending-" + Guid.NewGuid().ToString("N"));
        if (Path.Exists(destination) || Path.Exists(stage)) throw new IOException("恢复包目的目录已经存在。");
        // 与升级和原机恢复按相同顺序持锁，防止源发行在导出期间被切换。
        var maintenance = new FileStream(PhysicalPathGuard.Child(source, "maintenance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        FileStream? ownership = null;
        byte[]? key = null;
        DurableRecoveryExportCoordinator? authorization = null;
        var created = false;
        var prepared = false;
        try
        {
            ownership = new FileStream(PhysicalPathGuard.Child(source, "owner.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            StorageSecurity.Validate(source, console, token);
            if (new WorkerUpgradeJournal(source).Read() is { Stage: not ("Committed" or "RolledBack") })
                throw new InvalidDataException("源 Worker 仍有未完成的升级事务。");
            RequireRelease(sourceProgram, expectedSourceRelease);

            Directory.CreateDirectory(stage);
            created = true;
            var data = Directory.CreateDirectory(PhysicalPathGuard.Child(stage, "data")).FullName;
            foreach (var path in RequiredFiles)
            {
                RequireColdDatabase(PhysicalPathGuard.Child(source, path));
                await CopyAsync(source, data, path, token);
            }
            var raw = PhysicalPathGuard.Child(source, RawDirectory);
            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (Path.Exists(raw))
            {
                RequireEntry(raw, true);
                foreach (var item in Directory.EnumerateFileSystemEntries(raw))
                {
                    token.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(item);
                    // 证据根也可包含业务临时文件。仅固定正式的内容寻址原件。
                    if (!name.EndsWith(".raw", StringComparison.OrdinalIgnoreCase)) continue;
                    var relative = RawDirectory + "/" + name;
                    if (files.Count >= MaxFiles - RequiredFiles.Count || !ContentFingerprint.IsSha256Hex(Path.GetFileNameWithoutExtension(name)))
                        throw new InvalidDataException("国家队原件文件名或文件数量超出恢复包格式。");
                    await CopyAsync(source, data, relative, token);
                    var hash = Convert.ToHexString(await HashFileAsync(PhysicalPathGuard.Child(data, relative), token));
                    if (relative != RawRelativePath(hash)) throw new InvalidDataException("国家队原件文件名与内容摘要不符。");
                    files.Add(relative, hash);
                }
            }

            key = ServiceKey.OpenExisting(source);
            RemoveWatchLogin(data, key, token);
            foreach (var path in RequiredFiles)
            {
                RequireColdDatabase(PhysicalPathGuard.Child(source, path));
                var copy = PhysicalPathGuard.Child(data, path);
                RequireColdDatabase(copy);
                files.Add(path, Convert.ToHexString(await HashFileAsync(copy, token)));
            }
            var facts = WindowsSnapshotDatabaseChecks.Read(data, files, key, token);
            await CheckDataFilesAsync(data, files, RequireEntry, token);
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Format = 1, BundleId = bundleId, SourcePlatform = platform, SourceReleaseSha256 = expectedSourceRelease, Files = files
            });
            if (manifest.Length > MaxManifestBytes) throw new InvalidDataException("恢复包清单长度超限。");
            WriteNew(PhysicalPathGuard.Child(stage, Manifest), manifest);
            RequireRelease(sourceProgram, expectedSourceRelease);
            token.ThrowIfCancellationRequested();

            // 审计位置固定在源端，换导出目录也不能绕过历史编号检查。
            var audit = Directory.CreateDirectory(PhysicalPathGuard.Child(source, "maintenance/recovery-export")).FullName;
            authorization = new DurableRecoveryExportCoordinator(audit, key, auditFault);
            var digest = SHA256.HashData(manifest);
            var challenge = authorization.Prepare(caller, prepareId, bundleId, digest, () => ServiceKey.OpenExisting(source));
            var export = new ColdSnapshotExport(prepareId, stage, destination, expectedSourceRelease, manifest, digest, challenge, facts,
                authorization, maintenance, ownership);
            prepared = true;
            return export;
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (!prepared)
            {
                try { authorization?.Dispose(); }
                finally
                {
                    ownership?.Dispose();
                    maintenance.Dispose();
                    if (created) DeleteStage(stage);
                }
            }
        }
    }

    internal string Confirm(BackgroundCaller caller, Guid confirmationId, Guid expectedBundleId, ReadOnlySpan<byte> expectedDigest,
        ReadOnlySpan<byte> suppliedChallenge, ReadOnlySpan<byte> recoverySecret, bool explicitlyConfirmed, CancellationToken token = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            try
            {
                if (Directory.EnumerateFileSystemEntries(stage).Count() != 2)
                    throw new InvalidDataException("待确认恢复包含未列出的文件。");
                var manifestFile = PhysicalPathGuard.Child(stage, Manifest);
                using (var check = new FileStream(manifestFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (check.Length != manifest.Length || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(check), digest))
                        throw new InvalidDataException("恢复包清单在确认前发生变化。");
                }
                var envelope = authorization.Confirm(caller, prepareId, confirmationId, expectedBundleId, expectedDigest,
                    suppliedChallenge, recoverySecret, explicitlyConfirmed, token);
                authorization.Dispose();
                token.ThrowIfCancellationRequested();
                var transfer = PhysicalPathGuard.Child(stage, "transfer.tmp");
                using (var output = new FileStream(transfer, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    // 在加密时核对清单中的每个文件，确认期限内只做授权和清单认证。
                    var data = PhysicalPathGuard.Child(stage, "data");
                    WindowsSnapshotTransfer.Write(output, data, manifest, envelope, expectedBundleId, sourceRelease, recoverySecret, token);
                    output.Flush(flushToDisk: true);
                }
                token.ThrowIfCancellationRequested();
                // 只有完整的加密包才以公开编号出现，不覆盖以往导出。
                File.Move(PhysicalPathGuard.RejectLinks(transfer), PhysicalPathGuard.RejectLinks(destination));
                return destination;
            }
            finally { Dispose(); }
        }
    }

    private static async Task CopyAsync(string source, string data, string relative, CancellationToken token)
    {
        var inputPath = PhysicalPathGuard.Child(source, relative);
        RequireEntry(inputPath, false);
        var outputPath = PhysicalPathGuard.Child(data, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        await using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
        await input.CopyToAsync(output, token);
        output.Flush(true);
    }

    private static void RemoveWatchLogin(string data, byte[] key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        SQLitePCL.Batteries_V2.Init();
        var watchKey = new WorkerPluginContext("crs.xueqiu-watch", data, key).OpenDataKey();
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = PhysicalPathGuard.Child(data, Watch), Password = Convert.ToHexString(watchKey),
                Mode = SqliteOpenMode.ReadWrite, Pooling = false
            }.ToString());
            db.Open();
            using var cancellation = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA cipher_version;";
            if (command.ExecuteScalar() is not string { Length: > 0 }) throw new InvalidDataException("缺少 SQLCipher。");
            command.CommandText = "PRAGMA journal_mode=DELETE;";
            if (command.ExecuteScalar() is not "delete") throw new InvalidDataException("迁移副本仍处于 WAL 日志模式。");
            command.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY; PRAGMA secure_delete=ON; DELETE FROM login_session; VACUUM;";
            command.ExecuteNonQuery();
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 9 && token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally { CryptographicOperations.ZeroMemory(watchKey); }
    }

    private static void RequireRelease(string directory, string fingerprint)
    {
        if (!string.Equals(WorkerUpgradeJournal.ReleaseHash(directory), fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("源 Worker 发行指纹与已核验指纹不一致。");
    }

    private static void RequireColdDatabase(string file)
    {
        RequireEntry(file, false);
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            if (Path.Exists(PhysicalPathGuard.RejectLinks(file + suffix)))
                throw new InvalidDataException("源库或迁移副本仍有 SQLite 日志文件，请先正常关闭 Worker。");
    }

    private static void RequireEntry(string path, bool directory)
    {
        PhysicalPathGuard.RejectLinks(path);
        if (directory ? !Directory.Exists(path) : !File.Exists(path))
            throw new InvalidDataException("源数据或恢复包的文件类型不符。");
    }

    private static bool Within(string parent, string path) => path.Equals(parent, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void WriteNew(string file, byte[] bytes)
    {
        using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes);
        output.Flush(true);
    }

    private static void DeleteStage(string path)
    {
        if (Directory.Exists(PhysicalPathGuard.RejectLinks(path))) Directory.Delete(path, recursive: true);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            CryptographicOperations.ZeroMemory(challenge);
            try { authorization.Dispose(); }
            finally
            {
                ownership.Dispose();
                maintenance.Dispose();
                DeleteStage(stage);
            }
        }
    }
}
