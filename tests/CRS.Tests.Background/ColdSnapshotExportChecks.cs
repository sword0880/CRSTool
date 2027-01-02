using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using CRS.Common.Integrity;
using CRS.IO;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Jobs;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;
using CRS.Worker.PluginHost;
using CRS.Worker.Service;
using Microsoft.Data.Sqlite;
using static CRS.Worker.Service.WindowsSnapshotFormat;

internal static class ColdSnapshotExportChecks
{
    private static readonly BackgroundCaller Admin = new("S-1-5-21-1-2-3-1000", true);

    internal static async Task RunAsync(string? package = null, bool joint = false, Guid? scratchVolume = null, bool postCommit = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "CRS.ColdSnapshotExport", Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source");
        var work = Path.Combine(root, WindowsRecoveryMode.DirectoryName);
        var program = package is null ? Path.Combine(root, "program") : Path.GetFullPath(package);
        StorageSecurity.Prepare(source, true);
        StorageSecurity.Prepare(work, true);
        if (package is null)
        {
            Directory.CreateDirectory(program);
            await File.WriteAllTextAsync(Path.Combine(program, "release.json"), "synthetic installed release");
        }
        var release = WorkerUpgradeJournal.ReleaseHash(program);
        var lease = Path.Combine(source, "owner.lock");
        await File.WriteAllBytesAsync(lease, []);
        var sourceKey = ServiceKey.Open(source);
        var secret = RandomNumberGenerator.GetBytes(32);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        try
        {
            var raw = CreateSource(source, sourceKey, token);
            var frozenFiles = RequiredFiles.Append(Path.GetRelativePath(source, raw)).Append("service-key.dpapi").ToArray();
            var sourceHashes = frozenFiles.Select(file => ContentFingerprint.Sha256(File.ReadAllBytes(Path.Combine(source, file)))).ToArray();

            await RejectAsync<RecoveryExportRefusedException>(() => Prepare(Guid.NewGuid(), Guid.NewGuid(), Admin with { CanManage = false }));
            await RejectAsync<InvalidDataException>(() => Prepare(Guid.NewGuid(), Guid.NewGuid(), fingerprint: new string('0', 64)));
            using (new FileStream(Path.Combine(source, "maintenance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                await RejectAsync<IOException>(() => Prepare(Guid.NewGuid(), Guid.NewGuid()));
            using (new FileStream(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await RejectAsync<IOException>(() => Prepare(Guid.NewGuid(), Guid.NewGuid()));
            var wal = Path.Combine(source, Scheduler + "-wal");
            await File.WriteAllTextAsync(wal, "unclean synthetic WAL", token);
            await RejectAsync<InvalidDataException>(() => Prepare(Guid.NewGuid(), Guid.NewGuid()));
            File.Delete(wal);
            var rawBytes = await File.ReadAllBytesAsync(raw, token);
            await File.WriteAllTextAsync(raw, "tampered raw", token);
            await RejectAsync<InvalidDataException>(() => Prepare(Guid.NewGuid(), Guid.NewGuid()));
            await File.WriteAllBytesAsync(raw, rawBytes, token);
            Require(!Directory.EnumerateFileSystemEntries(work).Any(), "预检失败不应留下导出文件。");

            var refusedId = Guid.NewGuid();
            using (var refused = await Prepare(Guid.NewGuid(), refusedId))
            {
                var challenge = refused.CopyChallenge();
                try
                {
                    Reject<RecoveryExportRefusedException>(() => refused.Confirm(Admin with { Sid = Admin.Sid + "1" },
                        Guid.NewGuid(), refusedId, Convert.FromHexString(refused.ManifestSha256), challenge, secret, true, token));
                }
                finally { CryptographicOperations.ZeroMemory(challenge); }
            }
            var tamperedId = Guid.NewGuid();
            using (var tampered = await Prepare(Guid.NewGuid(), tamperedId))
            {
                var stage = Directory.EnumerateDirectories(work, ".pending-*").Single();
                await File.AppendAllTextAsync(Path.Combine(stage, "data", Market), "tampered copy", token);
                var challenge = tampered.CopyChallenge();
                try
                {
                    Reject<InvalidDataException>(() => tampered.Confirm(Admin, Guid.NewGuid(), tamperedId,
                        Convert.FromHexString(tampered.ManifestSha256), challenge, secret, true, token));
                }
                finally { CryptographicOperations.ZeroMemory(challenge); }
            }
            Require(!Directory.EnumerateFileSystemEntries(work).Any(), "确认失败不应留下导出文件。");

            var prepareId = Guid.NewGuid();
            var bundleId = Guid.NewGuid();
            using var export = await Prepare(prepareId, bundleId);
            var fileName = bundleId.ToString("N") + WindowsSnapshotTransfer.Extension;
            Require(!Path.Exists(Path.Combine(work, fileName)), "确认前不应发布恢复包。");
            Reject<IOException>(() => new FileStream(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
            var authorizedChallenge = export.CopyChallenge();
            string bundle;
            try
            {
                bundle = export.Confirm(Admin, Guid.NewGuid(), bundleId, Convert.FromHexString(export.ManifestSha256),
                    authorizedChallenge, secret, true, token);
            }
            finally { CryptographicOperations.ZeroMemory(authorizedChallenge); }
            using (new FileStream(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }

            Require(Directory.EnumerateFileSystemEntries(work).Select(Path.GetFileName).SequenceEqual([fileName]),
                "导出后应仅保留加密文件。");
            // 合成包所有资料都已写完，但最后一个字节未到。残留文件不能代替完整传输。
            var partial = Directory.CreateDirectory(Path.Combine(root, "partial")).FullName;
            var bytes = await File.ReadAllBytesAsync(bundle, token);
            using (var truncated = new MemoryStream(bytes, 0, bytes.Length - 1, writable: false))
                Reject<EndOfStreamException>(() => WindowsSnapshotTransfer.Extract(truncated, partial, bundleId, release, secret, token));
            Require(Directory.EnumerateFiles(Path.Combine(partial, "data"), "*", SearchOption.AllDirectories).Any() &&
                !Path.Exists(Path.Combine(partial, Manifest)) && !Path.Exists(Path.Combine(partial, Envelope)),
                "传输截断后不应发布清单或密钥封装。");
            using (var retry = File.OpenRead(bundle))
            {
                Reject<InvalidDataException>(() => WindowsSnapshotTransfer.Extract(retry, partial, bundleId, release, secret, token));
                Require(retry.Position == 0, "恢复不得覆盖上一次失败留下的资料。");
            }
            var extracted = Directory.CreateDirectory(Path.Combine(root, "round-trip")).FullName;
            using (var transfer = File.OpenRead(bundle))
                WindowsSnapshotTransfer.Extract(transfer, extracted, bundleId, release, secret, token);
            var manifest = await File.ReadAllBytesAsync(Path.Combine(extracted, Manifest), token);
            var files = ReadManifest(manifest, bundleId, release);
            var data = Path.Combine(extracted, "data");
            await CheckDataFilesAsync(data, files, RequireEntry, token);
            using var recovered = ServiceKeyRecoveryEnvelope.Open(await File.ReadAllBytesAsync(Path.Combine(extracted, Envelope), token),
                secret, bundleId, SHA256.HashData(manifest));
            var recoveredKey = recovered.Copy();
            try
            {
                Require(CryptographicOperations.FixedTimeEquals(recoveredKey, sourceKey), "目标解封的密钥应与源密钥相符。");
                var facts = WindowsSnapshotDatabaseChecks.Read(data, files, recoveredKey, token);
                Require(facts == export.Facts && facts is { TaskPlans: 1, EnabledPlans: 1, BudgetRows: 1, PostLeads: 1,
                    MarketFetches: 1, UnresolvedEvidenceHashes: 0, MarketSourcePolicyRows: 1 }, $"合成冷备业务对账不符。{facts}");
                if (joint)
                    await WindowsActivationChecks.RunJointAsync(extracted, bundleId, release, recoveredKey, secret, facts, token, scratchVolume, postCommit);
                else
                    await WindowsActivationChecks.RunAsync(extracted, bundleId, release, recoveredKey, secret, facts, token);
            }
            finally { CryptographicOperations.ZeroMemory(recoveredKey); }

            Require(Directory.EnumerateFileSystemEntries(extracted).Select(Path.GetFileName).Order(StringComparer.Ordinal)
                .SequenceEqual(new[] { Manifest, "data", Envelope }.Order(StringComparer.Ordinal)), "恢复包目录含无关数据。");
            Require(sourceHashes.SequenceEqual(frozenFiles.Select(file => ContentFingerprint.Sha256(File.ReadAllBytes(Path.Combine(source, file))))),
                "生成恢复包不应改写旧业务库、原件或 DPAPI 文件。");
            await RejectAsync<RecoveryExportRefusedException>(() => Prepare(prepareId, Guid.NewGuid()));
            await RejectAsync<IOException>(() => Prepare(Guid.NewGuid(), bundleId));
            if (package is not null) await CheckMaintenanceHostAsync(source, program, work, release, Guid.NewGuid(), secret, token);
            Console.WriteLine("Windows 冷备导出验证通过，覆盖独占停写、源发行、原件与库完整性、登录配置清除、持久防重放、原子发布及传输截断后换目录重试。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sourceKey);
            CryptographicOperations.ZeroMemory(secret);
            Directory.Delete(root, recursive: true);
        }

        Task<ColdSnapshotExport> Prepare(Guid prepare, Guid bundle, BackgroundCaller? caller = null, string? fingerprint = null) =>
            ColdSnapshotExport.PrepareAsync(caller ?? Admin, prepare, bundle, source, program, fingerprint ?? release, work,
                console: true, auditFault: () => throw new InvalidOperationException("合成测试发生意外审计故障。"), token: token);
    }

    internal static async Task ExportHandoffAsync(string package, string output)
    {
        var program = PhysicalPathGuard.RejectLinks(package);
        var destination = PhysicalPathGuard.RejectLinks(output);
        if (Path.Exists(destination)) throw new IOException("跨机合成夹具必须写入新目录。");
        var root = Directory.CreateTempSubdirectory("crs-windows-handoff-").FullName;
        var source = Path.Combine(root, "source");
        var work = Path.Combine(root, WindowsRecoveryMode.DirectoryName);
        var id = Guid.NewGuid();
        var secret = WindowsColdRecoveryHandoff.FixtureSecret(id);
        byte[]? sourceKey = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        try
        {
            StorageSecurity.Prepare(source, true);
            StorageSecurity.Prepare(work, true);
            await File.WriteAllBytesAsync(Path.Combine(source, "owner.lock"), [], token);
            sourceKey = ServiceKey.Open(source);
            await InitializeMarketAsync(source, program, sourceKey, token);
            CreateSource(source, sourceKey, token, nativeMarket: true);
            Directory.CreateDirectory(Path.Combine(source, "maintenance"));

            var release = WorkerUpgradeJournal.ReleaseHash(program);
            var transfer = await CheckMaintenanceHostAsync(source, program, work, release, id, secret, token);
            await using var ciphertext = File.OpenRead(transfer);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(ciphertext, token));
            var metadata = new WindowsColdRecoveryHandoff(1, id, release, hash);
            Directory.CreateDirectory(destination);
            File.Copy(transfer, PhysicalPathGuard.Child(destination, WindowsColdRecoveryHandoff.TransferName));
            await File.WriteAllBytesAsync(PhysicalPathGuard.Child(destination, WindowsColdRecoveryHandoff.MetadataName),
                JsonSerializer.SerializeToUtf8Bytes(metadata), token);
            Console.WriteLine("Windows 实际维护进程已生成合成跨机档案和校验清单。");
        }
        finally
        {
            if (sourceKey is not null) CryptographicOperations.ZeroMemory(sourceKey);
            CryptographicOperations.ZeroMemory(secret);
            Directory.Delete(PhysicalPathGuard.RejectLinks(root), recursive: true);
        }
    }

    private static async Task InitializeMarketAsync(string source, string program, byte[] key, CancellationToken token)
    {
        const string id = "crs.national-team";
        var plugins = PhysicalPathGuard.Child(program, "Plugins");
        var trust = PhysicalPathGuard.Child(program, "trusted-background-plugins.json");
        var packages = JsonSerializer.Deserialize<TrustedPackage[]>(await File.ReadAllBytesAsync(trust, token),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidDataException("合成夹具需要完整的 Worker 发行。");
        var descriptor = packages.Single(plugin => plugin.Id == id);
        using var sources = new SourceBudgetRegistry(new SqliteSourceBudgetStore(source, key));
        await using var session = new IsolatedPluginSession(PhysicalPathGuard.Child(program, "Runner/CRS.Worker.PluginRunner.exe"),
            plugins, trust, descriptor, new WorkerPluginContext(id, source, key, sources: sources));
        // 只让真实插件建库。没有 Quartz、采集任务或对外查询。
        await session.StartAsync(token);
    }

    private static async Task<string> CheckMaintenanceHostAsync(string source, string program, string work, string release, Guid id,
        byte[] secret, CancellationToken token)
    {
        Require(WindowsRecoveryMode.Read(source, program) is null, "普通启动应没有维护标记。");
        var marker = Path.Combine(source, WindowsRecoveryMode.Marker);
        await File.WriteAllTextAsync(marker, """{"Format":1,"SourceReleaseSha256":"invalid"}""", token);
        Reject<InvalidDataException>(() => WindowsRecoveryMode.Read(source, program));
        await File.WriteAllTextAsync(marker, JsonSerializer.Serialize(new WindowsRecoveryMode(1, release)), token);
        var pipe = "CRS.ColdRecovery.Test." + Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo(Path.Combine(program, "CRS.Worker.Service.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var arg in new[] { "--console", "--data", source, "--pipe", pipe }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("冷备测试宿主未启动。");
        try
        {
            Require((await ProbeAsync(process)).Code == "Ready", "真实程序未运行在冷备维护模式。");
            using (var ordinary = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                try { await ordinary.ConnectAsync(300, token); throw new InvalidOperationException("冷备期间开放了普通业务管道。"); }
                catch (TimeoutException) { }
            }
            await RequireRefusedAsync(() => WindowsRecoveryPipe.RunClientAsync(pipe, release, Guid.Empty, null, verifyService: true, token));
            using (var slowReader = new NamedPipeClientStream(".", pipe + WindowsRecoveryPipe.Suffix, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation))
            {
                await slowReader.ConnectAsync(3000, token);
                var request = new WindowsRecoveryPipe.Request(1, Guid.NewGuid(), "Status", Guid.Empty, release);
                await Framing.WriteAsync(slowReader, request, token);
                // 故意晚读，防止服务端写完就断开而丢掉 Windows 管道中的回执。
                await Task.Delay(250, token);
                var ready = await Framing.ReadAsync<WindowsRecoveryPipe.Reply>(slowReader, token);
                Require(ready.Code == "Ready" && ready.RequestId == request.RequestId, "慢读客户端丢失了维护回执。");
            }

            using (var unverified = new NamedPipeClientStream(".", pipe + WindowsRecoveryPipe.Suffix, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                await unverified.ConnectAsync(3000, token);
                var request = new WindowsRecoveryPipe.Request(1, Guid.NewGuid(), "Status", Guid.Empty, release);
                await Framing.WriteAsync(unverified, request, token);
                await RequireRefusedAsync(() => Framing.ReadAsync<WindowsRecoveryPipe.Reply>(unverified, token));
            }
            using (var abandoned = new NamedPipeClientStream(".", pipe + WindowsRecoveryPipe.Suffix, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation))
            {
                await abandoned.ConnectAsync(3000, token);
                var request = new WindowsRecoveryPipe.Request(1, Guid.NewGuid(), "Prepare", Guid.NewGuid(), release);
                await Framing.WriteAsync(abandoned, request, token);
                var prepared = await Framing.ReadAsync<WindowsRecoveryPipe.Reply>(abandoned, token);
                Require(prepared.Code == "Prepared" && prepared.RequestId == request.RequestId, "管理员未收到准备回执。");
            }
            await ProbeAsync(process);
            Require(!Directory.EnumerateDirectories(work, ".pending-*").Any(), "客户端断开后留下了未确认副本。");

            using var input = new MemoryStream(secret, writable: false);
            var result = await WindowsRecoveryPipe.RunClientAsync(pipe, release, id, input, verifyService: false, token);
            Require(result is { Code: "Published", BundleId: var published, FileName: { } artifact } && published == id &&
                File.Exists(Path.Combine(work, artifact)), "实际程序未发布已认证的加密冷备。");
            Require(WindowsRecoveryMode.Read(source, program) is not null, "导出完成后源机停写标记丢失。");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Require(WindowsRecoveryMode.Read(source, program) is not null, "进程退出不能自动解除停写保护。");
        using (var restarted = Process.Start(start) ?? throw new InvalidOperationException("冷备测试宿主未重启。"))
        {
            try { Require((await ProbeAsync(restarted)).Code == "Ready", "崩溃重启后未继续进入冷备模式。"); }
            finally
            {
                if (!restarted.HasExited) restarted.Kill(entireProcessTree: true);
                await restarted.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        Console.WriteLine("Windows 冷备维护程序验证通过，真实进程认证、断连清理、私有管道、发布和持久停写。");
        return PhysicalPathGuard.Child(work, id.ToString("N") + WindowsSnapshotTransfer.Extension);

        async Task<WindowsRecoveryPipe.Reply> ProbeAsync(Process candidate)
        {
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (true)
            {
                try { return await WindowsRecoveryPipe.RunClientAsync(pipe, release, Guid.Empty, null, verifyService: false, token); }
                catch (Exception error) when (DateTime.UtcNow < deadline && !candidate.HasExited && (error is IOException or OperationCanceledException))
                {
                    await Task.Delay(150, token);
                }
            }
        }

        static async Task RequireRefusedAsync(Func<Task<WindowsRecoveryPipe.Reply>> operation)
        {
            try { await operation(); }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.ComponentModel.Win32Exception) { return; }
            throw new InvalidOperationException("冷备端点接受了未经核验的连接。");
        }
    }

    private static string CreateSource(string root, byte[] key, CancellationToken token, bool nativeMarket = false)
    {
        using (var schedule = new EncryptedTaskRepository(Path.Combine(root, Scheduler), key))
        {
            schedule.RegisterDefault("crs.national-team", new BackgroundJobDescriptor("evidence-integrity", "Fixture", "0 * * * * ?", "China Standard Time", true));
            {
                var request = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "RunNow", "crs.national-team", "evidence-integrity");
                // 先生成真实的终态通知，再保留另一条运行中记录供目标端验证停写接管。
                var exhausted = schedule.Plans().Single() with { Failures = TaskRetryPolicy.MaximumRetries };
                var failure = schedule.Begin(exhausted, DateTimeOffset.UtcNow);
                schedule.End(failure, exhausted, new("AccessBlocked", "synthetic-notice-detail"));
                schedule.AcceptCommand(request, Admin.Sid);
                schedule.Begin(schedule.Plans().Single(), DateTimeOffset.UtcNow, request.RequestId);
                schedule.AcceptCommand(request with { RequestId = Guid.NewGuid(), QueueIfRunning = true }, Admin.Sid);
            }
        }
        using (var budget = new SourceBudgetRegistry(new SqliteSourceBudgetStore(root, key)))
            budget.ReportFailure("query.sse.com.cn", 429);

        var watch = new WorkerPluginContext("crs.xueqiu-watch", root, key);
        var watchKey = watch.OpenDataKey();
        try
        {
            var now = WatchProtocol.BeijingNow;
            using (var opinions = new WatchStore(watch.DataDirectory, watchKey))
            {
                var author = opinions.LeadAuthors().First();
                Require(opinions.SaveTimeline(author.Account, new("Read", now, [new("123456789", "Fixture", "", "synthetic history", now)], 1),
                    token) == 1, "合成观点未写入源库。");
            }
            Execute(Path.Combine(root, Watch), "INSERT INTO login_session VALUES (1,'fixture-only-not-a-credential',0)", watchKey);
        }
        finally { CryptographicOperations.ZeroMemory(watchKey); }

        var original = "synthetic historical source"u8.ToArray();
        var hash = ContentFingerprint.Sha256(original);
        var path = Path.Combine(root, RawRelativePath(hash));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, original);
        if (nativeMarket)
        {
            Execute(Path.Combine(root, Market), $"""
                INSERT INTO source_fetch VALUES ('fixture','fixture','2026-12-04T00:00:00+08:00',NULL,'https://example.invalid','{hash}','{hash}','Collected','fixture');
                """);
            Execute(Path.Combine(root, SourcePolicy), """
                INSERT INTO source_policy VALUES ('fixture','2026-12-04T00:00:00+00:00','2026-12-04T00:00:00+00:00',1);
                """);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, Market))!);
            Execute(Path.Combine(root, Market), $"""
                PRAGMA user_version=2;
                CREATE TABLE source_fetch(sha256 TEXT NOT NULL, original_sha256 TEXT NOT NULL);
                INSERT INTO source_fetch VALUES ('{hash}','{hash}');
                """);
            Execute(Path.Combine(root, SourcePolicy), "PRAGMA user_version=1; CREATE TABLE source_policy(id INTEGER); INSERT INTO source_policy VALUES (1);");
        }
        return path;
    }

    private static void Execute(string file, string sql, byte[]? key = null)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Password = key is null ? "" : Convert.ToHexString(key), Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void RequireEntry(string path, bool directory) =>
        Require(directory ? Directory.Exists(path) : File.Exists(path), "恢复包的文件类型不符。");

    private static async Task RejectAsync<T>(Func<Task<ColdSnapshotExport>> call) where T : Exception
    {
        try { using var unexpected = await call(); }
        catch (T) { return; }
        throw new InvalidOperationException($"预期拒绝：{typeof(T).Name}");
    }

    private static void Reject<T>(Action call) where T : Exception
    {
        try { call(); }
        catch (T) { return; }
        throw new InvalidOperationException($"预期拒绝：{typeof(T).Name}");
    }

    private static void Require(bool result, string error)
    {
        if (!result) throw new InvalidOperationException(error);
    }
}
