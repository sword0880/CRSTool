using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Common.Integrity;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;
using CRS.Worker.Service;
using CRS.Worker.Service.Linux;
using Microsoft.Data.Sqlite;
using static CRS.Worker.Service.WindowsSnapshotFormat;

internal static class WindowsSnapshotAuditChecks
{
    private const string SourceRelease = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";

    internal static async Task RunAsync(string workspace, string release, string businessData, byte[] key, CancellationToken token)
    {
        var root = Path.Combine(workspace, "恢复包 # fixture");
        if (OperatingSystem.IsLinux()) Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(root);
        var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        foreach (var relative in new[] { Watch, Market, SourcePolicy })
        {
            var source = Path.Combine(businessData, relative);
            Require(!File.Exists(source + "-wal") && !File.Exists(source + "-shm"), "实际业务库尚未关闭、不能制作冷备夹具。");
            var target = Path.Combine(data, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target);
        }
        using (var schedule = new EncryptedTaskRepository(Path.Combine(data, Scheduler), key))
        {
            schedule.RegisterDefault("crs.national-team", new BackgroundJobDescriptor("evidence-integrity", "Fixture", "0 * * * * ?", "China Standard Time", true));
            var request = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "RunNow", "crs.national-team", "evidence-integrity");
            schedule.AcceptCommand(request, "S-1-5-21-1-2-3-1001");
            schedule.Begin(schedule.Plans().Single(), DateTimeOffset.UtcNow, request.RequestId);
            schedule.AcceptCommand(request with { RequestId = Guid.NewGuid(), QueueIfRunning = true }, "S-1-5-21-1-2-3-1001");
        }
        using (var budget = new SourceBudgetRegistry(new SqliteSourceBudgetStore(data, key)))
            budget.ReportFailure("query.sse.com.cn", 429);

        var rawBytes = new byte[WindowsSnapshotTransfer.BlockSize * 2 + 27];
        rawBytes.AsSpan(WindowsSnapshotTransfer.BlockSize).Fill(0x52);
        "archived source fixture"u8.CopyTo(rawBytes);
        var rawHash = ContentFingerprint.Sha256(rawBytes);
        var raw = Path.Combine(Directory.CreateDirectory(Path.Combine(data, RawDirectory)).FullName, rawHash + ".raw");
        await File.WriteAllBytesAsync(raw, rawBytes, token);
        using (var market = OpenFixture(Path.Combine(data, Market)))
        {
            using var command = market.CreateCommand();
            command.CommandText = "INSERT INTO source_fetch VALUES ('fixture','fixture','2026-12-04T00:00:00+08:00',NULL,'https://example.invalid',$hash,$hash,'Collected','fixture')";
            command.Parameters.AddWithValue("$hash", rawHash);
            command.ExecuteNonQuery();
        }

        using var secret = new TestKey();
        using var wrongSecret = new TestKey();
        var bundleId = Guid.NewGuid();
        await WriteManifestAsync();
        var before = HashFiles(root);
        var report = await VerifyAsync(secret.Bytes);
        Require(report is { BundleId: var id, Files: 6, VerifiableRawFiles: 1, Facts: { TaskPlans: 1, EnabledPlans: 1, PendingCommands: 2,
            ExecutionRows: 1, BudgetRows: 1,
            Authors: > 0, MarketFetches: 1, UnresolvedEvidenceHashes: 0 } } && id == bundleId,
            "真实恢复包的只读对账不符。");
        if (OperatingSystem.IsLinux())
        {
            var response = await ReadCommandAsync<WindowsSnapshotAuditReport>(release, secret.Bytes, token,
                "--verify-windows-snapshot", root, bundleId.ToString("D"), SourceRelease);
            Require(response == report, "Linux 试运行包的验包入口响应不符。");
        }
        await VerifyStagingAsync(workspace, release, root, key, secret.Bytes, wrongSecret.Bytes, report, token);
        Require(HashFiles(root).SequenceEqual(before), "验包修改或创建了文件。");

        await RejectAsync<CryptographicException>(() => VerifyAsync(wrongSecret.Bytes));
        await RejectAsync<InvalidDataException>(() => VerifyAsync(secret.Bytes, new string('C', 64)));
        await File.WriteAllTextAsync(raw, "tampered evidence", token);
        await RejectAsync<InvalidDataException>(() => VerifyAsync(secret.Bytes));
        await File.WriteAllBytesAsync(raw, rawBytes, token);

        File.Delete(raw);
        await WriteManifestAsync();
        Require((await VerifyAsync(secret.Bytes)).Facts.UnresolvedEvidenceHashes == 1, "验包未报告原件引用缺口。");
        await File.WriteAllBytesAsync(raw, rawBytes, token);
        await WriteManifestAsync();

        var wal = Path.Combine(data, Scheduler + "-wal");
        await File.WriteAllTextAsync(wal, "extra WAL fixture", token);
        await RejectAsync<InvalidDataException>(() => VerifyAsync(secret.Bytes));
        File.Delete(wal);

        // 仅修改夹具副本，确认重新封装正确的包也不能携带有效登录配置。
        var watchContext = new WorkerPluginContext("crs.xueqiu-watch", data, key);
        using var watchKey = new TestKey(watchContext.OpenDataKey());
        using (var watch = OpenFixture(Path.Combine(data, Watch), watchKey.Bytes))
        {
            using var command = watch.CreateCommand();
            command.CommandText = "INSERT INTO login_session VALUES (1,'synthetic-fixture-only',0)";
            command.ExecuteNonQuery();
        }
        await WriteManifestAsync();
        await RejectAsync<InvalidDataException>(() => VerifyAsync(secret.Bytes));
        Console.WriteLine("Windows 冷备验包通过：真实调度和业务库只读对账、原件哈希以及错误密钥、附加 WAL 和登录配置拒绝。");

        Task<WindowsSnapshotAuditReport> VerifyAsync(byte[] value, string sourceRelease = SourceRelease) =>
            WindowsSnapshotAudit.VerifyAsync(root, bundleId, sourceRelease, value, token);

        async Task WriteManifestAsync()
        {
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Format = 1, BundleId = bundleId, SourcePlatform = "win-x64", SourceReleaseSha256 = SourceRelease, Files = HashFiles(data)
            });
            await File.WriteAllBytesAsync(Path.Combine(root, "bundle.json"), manifest, token);
            var envelope = ServiceKeyRecoveryEnvelope.Seal(key, secret.Bytes, bundleId, SHA256.HashData(manifest));
            await File.WriteAllBytesAsync(Path.Combine(root, "service-key.envelope"), envelope, token);
        }
    }

    private static async Task VerifyStagingAsync(string workspace, string release, string bundle, byte[] key, byte[] secret, byte[] wrongSecret,
        WindowsSnapshotAuditReport audit, CancellationToken token)
    {
        var staging = PrivateDirectory(Path.Combine(workspace, "restore-staging"));
        var target = release;
        if (OperatingSystem.IsWindows())
        {
            target = PrivateDirectory(Path.Combine(workspace, "target-release-fixture"));
            await File.WriteAllTextAsync(Path.Combine(target, "SHA256SUMS"), "target manifest fixture\n", token);
        }
        var id = audit.BundleId;
        var targetRelease = ContentFingerprint.Sha256(await File.ReadAllBytesAsync(Path.Combine(target, "SHA256SUMS"), token));
        var published = Path.Combine(staging, id.ToString("N"));
        var transfer = Path.Combine(workspace, "source" + WindowsSnapshotTransfer.Extension);
        var manifest = await File.ReadAllBytesAsync(Path.Combine(bundle, Manifest), token);
        var bundleEnvelope = await File.ReadAllBytesAsync(Path.Combine(bundle, Envelope), token);
        var data = Path.Combine(bundle, "data");
        await using (var output = new FileStream(transfer, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            WindowsSnapshotTransfer.Write(output, data, manifest, bundleEnvelope, id, SourceRelease, secret, token);

        var ciphertext = await File.ReadAllBytesAsync(transfer, token);
        Require(ciphertext.AsSpan().IndexOf("archived source fixture"u8) < 0 &&
            ciphertext.AsSpan().IndexOf("scheduler-config.db"u8) < 0, "传输包暴露了原件内容或清单。");
        await RejectAsync<InvalidDataException, WindowsSnapshotStageReceipt>(() => StageAsync(secret, new string('C', 64)));
        await RejectAsync<CryptographicException, WindowsSnapshotStageReceipt>(() => StageAsync(wrongSecret, targetRelease));
        await RejectAsync<CryptographicException, WindowsSnapshotStageReceipt>(() => WindowsSnapshotStaging.StageTransferAsync(transfer, id,
            new string('C', 64), staging, target, targetRelease, secret, token));
        await RejectAsync<InvalidDataException, WindowsSnapshotStageReceipt>(() => WindowsSnapshotStaging.StageTransferAsync(transfer, Guid.NewGuid(),
            SourceRelease, staging, target, targetRelease, secret, token));
        var corrupted = ciphertext.ToArray();
        corrupted[^1] ^= 1; // 消费全部资料之后，仍须核验最终帧。
        await RejectVariantAsync<CryptographicException>(corrupted);
        await RejectVariantAsync<EndOfStreamException>(ciphertext[..^1]);
        await RejectVariantAsync<InvalidDataException>([.. ciphertext, 1]);

        // 调换同一原件的两个完整数据帧，保持长度及每帧原来的 tag。
        var raw = Directory.EnumerateFiles(Path.Combine(data, RawDirectory)).Select(path => Path.GetRelativePath(data, path).Replace('\\', '/')).Single();
        var preceding = ReadManifest(manifest, id, SourceRelease).Keys.Order(StringComparer.Ordinal).TakeWhile(path => path != raw);
        var offset = 56 + 24 + FrameBytes(manifest.Length) + FrameBytes(bundleEnvelope.Length) + 24;
        foreach (var relative in preceding) offset += 24 + FrameBytes(checked((int)new FileInfo(Path.Combine(data, relative)).Length));
        var blockFrame = WindowsSnapshotTransfer.BlockSize + 16;
        var reordered = ciphertext.ToArray();
        ciphertext.AsSpan(offset, blockFrame).CopyTo(reordered.AsSpan(offset + blockFrame));
        ciphertext.AsSpan(offset + blockFrame, blockFrame).CopyTo(reordered.AsSpan(offset));
        await RejectVariantAsync<CryptographicException>(reordered);
        Require(!Directory.Exists(published), "错误授权产生了已发布暂存。");

        var receipt = OperatingSystem.IsLinux()
            ? await ReadCommandAsync<WindowsSnapshotStageReceipt>(release, secret, token, "--stage-windows-transfer", transfer,
                id.ToString("D"), SourceRelease, staging, targetRelease)
            : await StageAsync(secret, targetRelease);
        Require(receipt is { Format: 1 } && receipt.BundleId == id && receipt.SourceAudit == audit &&
            receipt.TargetReleaseSha256 == targetRelease.ToLowerInvariant(), "暂存回执未绑定本次对账与目标发行。");
        var checkedReceipt = OperatingSystem.IsLinux()
            ? await ReadCommandAsync<WindowsSnapshotStageReceipt>(release, secret, token, "--verify-staged-windows-snapshot", published,
                id.ToString("D"), SourceRelease, targetRelease)
            : await VerifyStagedAsync();
        Require(checkedReceipt == receipt, "重新验读暂存回执不符。");
        var stagedFiles = HashFiles(published);
        Require(!Directory.EnumerateDirectories(staging, ".receive-*").Any(), "成功暂存后仍有额外解密目录。");
        await RejectAsync<IOException, WindowsSnapshotStageReceipt>(() => StageAsync(secret, targetRelease));
        Require(HashFiles(published).SequenceEqual(stagedFiles), "重试覆盖了已发布暂存。");

        var state = Path.Combine(published, "state");
        var scheduled = Path.Combine(state, LinuxWorkerHost.ScheduledBusinessDirectory);
        foreach (var root in new[] { published, state, scheduled })
            Require(File.Exists(Path.Combine(root, WindowsSnapshotStaging.PendingMarker)), "暂存缺少启用前标记。");
        var inputFiles = HashFiles(Path.Combine(bundle, "data"));
        var stagedData = HashFiles(scheduled);
        Require(stagedData.Count == inputFiles.Count + 1 && inputFiles.All(file =>
            stagedData.GetValueOrDefault(file.Key == Scheduler ? LinuxWorkerHost.Database : file.Key) == file.Value),
            "Linux 暂存没有保留已认证的源资料。");

        var receiptBytes = await File.ReadAllBytesAsync(Path.Combine(published, WindowsSnapshotStaging.ReceiptName), token);
        var envelope = await File.ReadAllBytesAsync(Path.Combine(published, WindowsSnapshotStaging.EnvelopeName), token);
        using var recovered = ServiceKeyRecoveryEnvelope.Open(envelope, secret, id, SHA256.HashData(receiptBytes));
        using var roundTrip = new TestKey(recovered.Copy());
        Require(roundTrip.Bytes.AsSpan().SequenceEqual(key), "暂存封装无法重新取得正确服务密钥。");
        Require(WindowsSnapshotDatabaseChecks.Read(scheduled, inputFiles, roundTrip.Bytes, token, LinuxWorkerHost.Database) == audit.Facts,
            "重新解封后暂存资料的事实发生变化。");
        await VerifyRestorePreparationAsync(workspace, published, target, targetRelease, key, secret, receipt, token);
        var receiptPath = Path.Combine(published, WindowsSnapshotStaging.ReceiptName);
        await File.AppendAllTextAsync(receiptPath, " ", token);
        await RejectAsync<CryptographicException, WindowsSnapshotStageReceipt>(VerifyStagedAsync);
        await File.WriteAllBytesAsync(receiptPath, receiptBytes, token);

        var rawPath = Directory.EnumerateFiles(Path.Combine(scheduled, RawDirectory), "*.raw").Single();
        var bytes = await File.ReadAllBytesAsync(rawPath, token);
        await File.AppendAllTextAsync(rawPath, "tampered", token);
        await RejectAsync<InvalidDataException, WindowsSnapshotStageReceipt>(VerifyStagedAsync);
        await File.WriteAllBytesAsync(rawPath, bytes, token);

        if (OperatingSystem.IsLinux()) await VerifyStartupGuardAsync(workspace, release, [published, state, scheduled], token);
        Require(HashFiles(published).SequenceEqual(stagedFiles), "暂存回读或拒绝启动修改了资料。");
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("CRS_TEST_RESTORE_FIXTURE") is { Length: > 0 } fixture)
            await WriteServiceFixtureAsync(fixture, published, id, SourceRelease, secret, token);
        Console.WriteLine("历史资料暂存验证通过：目标布局、只读回读、加密回执与重复暂存保护。");

        Task<WindowsSnapshotStageReceipt> StageAsync(byte[] value, string fingerprint) =>
            WindowsSnapshotStaging.StageTransferAsync(transfer, id, SourceRelease, staging, target, fingerprint, value, token);
        Task<WindowsSnapshotStageReceipt> VerifyStagedAsync() =>
            WindowsSnapshotStaging.VerifyAsync(published, id, SourceRelease, target, targetRelease, secret, token);

        async Task RejectVariantAsync<TException>(byte[] bytes) where TException : Exception
        {
            var variant = Path.Combine(workspace, Guid.NewGuid().ToString("N") + WindowsSnapshotTransfer.Extension);
            await File.WriteAllBytesAsync(variant, bytes, token);
            try
            {
                await RejectAsync<TException, WindowsSnapshotStageReceipt>(() =>
                    WindowsSnapshotStaging.StageTransferAsync(variant, id, SourceRelease, staging, target, targetRelease, secret, token));
                Require(!Directory.EnumerateDirectories(staging, ".receive-*").Any() && !Directory.Exists(published),
                    "传输验证失败留下了解密工作目录或暂存。");
            }
            finally { File.Delete(variant); }
        }

        static int FrameBytes(int size) => size + 16 * ((size + WindowsSnapshotTransfer.BlockSize - 1) / WindowsSnapshotTransfer.BlockSize);
    }

    private static async Task VerifyRestorePreparationAsync(string workspace, string staged, string target, string targetRelease, byte[] key,
        byte[] secret, WindowsSnapshotStageReceipt receipt, CancellationToken token)
    {
        var output = PrivateDirectory(Path.Combine(workspace, "restore-installation-fixture"));
        var prepared = await WindowsRestoreMaterializer.PrepareAsync(staged, receipt.BundleId, SourceRelease, output, target, targetRelease, secret,
            async (restoredKey, path, cancellation) =>
            {
                Require(restoredKey.AsSpan().SequenceEqual(key), "目标凭据封装没收到原 Worker 密钥。");
                await File.WriteAllTextAsync(path, "test protector only", cancellation);
            }, token);
        Require(prepared.Staging == receipt && prepared.RestoredFacts == (receipt.SourceAudit.Facts with { EnabledPlans = 0, PendingCommands = 0 }),
            "恢复准备没有保留旧账或阻止重放。");
        VerifyInterruptedWork(output, key);
    }

    internal static void VerifyInterruptedWork(string prepared, byte[] key)
    {
        var database = Path.Combine(prepared, "state", LinuxWorkerHost.ScheduledBusinessDirectory, LinuxWorkerHost.Database);
        using var db = OpenFixture(database, key);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM command_request WHERE state='Completed' AND code='Interrupted'";
        Require(Convert.ToInt64(command.ExecuteScalar()) == 2, "旧机运行中或排队命令没有保留中断回执。");
        command.CommandText = "SELECT count(*) FROM execution WHERE result='Interrupted' AND ended IS NOT NULL";
        Require(Convert.ToInt64(command.ExecuteScalar()) == 1, "执行记录未保留为中断。");
    }

    internal static void VerifyRestoredFailureNotice(string prepared, byte[] key)
    {
        var database = Path.Combine(prepared, "state", LinuxWorkerHost.ScheduledBusinessDirectory, LinuxWorkerHost.Database);
        using var db = OpenFixture(database, key);
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT count(*) FROM task_failure_notice n JOIN execution e ON e.id=n.id
            WHERE n.job='evidence-integrity' AND n.result='AccessBlocked' AND e.result=n.result
            """;
        Require(Convert.ToInt64(command.ExecuteScalar()) == 1, "目标库未保留可按执行 ID 对账的失败通知。");
    }

    internal static async Task WriteServiceFixtureAsync(string output, string staged, Guid id, string sourceRelease, byte[] secret,
        CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(output) || Path.Exists(output)) throw new InvalidDataException("服务夹具需要全新的绝对路径。");
        PrivateDirectory(output);
        var target = PrivateDirectory(Path.Combine(output, "staged"));
        foreach (var file in Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(staged, file));
            PrivateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        await WindowsSnapshotStaging.WritePrivateAsync(Path.Combine(output, "fixture-secret"), secret, token);
        await File.WriteAllTextAsync(Path.Combine(output, "bundle-id"), id.ToString("D"), token);
        await File.WriteAllTextAsync(Path.Combine(output, "windows-source-sha256"), sourceRelease, token);
    }

    [SupportedOSPlatform("linux")]
    private static async Task VerifyStartupGuardAsync(string workspace, string release, string[] roots, CancellationToken token)
    {
        var runtime = PrivateDirectory(Path.Combine(workspace, "restore-guard-runtime"));
        var credentials = PrivateDirectory(Path.Combine(workspace, "restore-guard-credentials"));
        foreach (var root in roots)
        {
            try
            {
                await LinuxWorkerHost.RunAsync(root, runtime, credentials, release, LinuxWorkerMode.ScheduledBusiness, token);
                throw new InvalidOperationException("暂存资料进入了服务启动路径。");
            }
            catch (InvalidDataException error) when (error.Message == "暂存的历史资料需要单独激活。") { }
        }
    }

    internal static string PrivateDirectory(string path) => OperatingSystem.IsLinux()
        ? Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName
        : Directory.CreateDirectory(path).FullName;

    internal static async Task<T> ReadCommandAsync<T>(string release, byte[] secret, CancellationToken token, params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("缺少 dotnet 路径。"))
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(release, "CRS.Worker.Service.Linux.dll"));
        foreach (var value in arguments) start.ArgumentList.Add(value);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动迁移验包入口。");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var errors = process.StandardError.ReadToEndAsync(token);
            await process.StandardInput.BaseStream.WriteAsync(secret, token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            Require(process.ExitCode == 0 && (await errors).Length == 0, "Linux 试运行包的历史资料入口执行失败。");
            return JsonSerializer.Deserialize<T>(await output) ?? throw new InvalidDataException("Linux 试运行包的历史资料入口缺少响应。");
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    private static Dictionary<string, string> HashFiles(string directory) => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).ToDictionary(path => Path.GetRelativePath(directory, path).Replace('\\', '/'),
            path => ContentFingerprint.Sha256(File.ReadAllBytes(path)), StringComparer.Ordinal);

    private static SqliteConnection OpenFixture(string path, byte[]? key = null)
    {
        var options = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadWrite };
        if (key is not null) options.Password = Convert.ToHexString(key);
        var db = new SqliteConnection(options.ToString());
        db.Open();
        return db;
    }

    private static async Task RejectAsync<TException>(Func<Task<WindowsSnapshotAuditReport>> operation) where TException : Exception
        => await RejectAsync<TException, WindowsSnapshotAuditReport>(operation);

    private static async Task RejectAsync<TException, TResult>(Func<Task<TResult>> operation) where TException : Exception
    {
        try { await operation(); }
        catch (TException) { return; }
        throw new InvalidOperationException("不可接受的恢复包通过了只读检查。");
    }

    private static void Require(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }
}
