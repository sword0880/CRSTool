using System.Diagnostics;
using System.Security.Cryptography;
using CRS.Worker.Service;
using Microsoft.Data.Sqlite;
using static CRS.Worker.Service.WindowsSnapshotFormat;

// 合成演练中两个进程独立开库。只切换同卷的一层父目录，不触碰安装目录或现有服务。
internal static partial class WindowsActivationChecks
{
    internal static async Task RunJointAsync(string extracted, Guid bundle, string source, byte[] key, byte[] secret,
        WindowsSnapshotFacts before, CancellationToken token, Guid? scratchVolume, bool postCommit)
    {
        var id = Guid.NewGuid();
        var root = TestRoot(id);
        StorageSecurity.Prepare(root, true);
        try
        {
            var output = Path.Combine(root, "cut");
            StorageSecurity.Prepare(output, true);
            await VaultProcessAsync(id, "create", token);
            var approval = new Approval(id, bundle, source, new string('A', 64),
                Convert.ToHexString(await HashFileAsync(Path.Combine(extracted, Manifest), token)), before)
            {
                DesktopArchive = await ArchiveHashAsync(id, token)
            };
            if (postCommit)
            {
                Require(scratchVolume is null);
                await CheckCommittedChangeAsync(extracted, output, approval, key, secret, token);
                return;
            }
            var pending = Path.Combine(output, "pending");
            var active = Path.Combine(output, "active");
            // 两侧已恢复，回执写了一部分就退出。原目录既不能切换也不能直接覆盖。
            await PrepareAsync(extracted, output, approval, approval, key, secret, true, token, deferJointProof: true);
            await CrashAsync(id, "joint-proof", 79, token, approval, secret);
            var partial = Path.Combine(pending, "proof.bin");
            var length = new FileInfo(partial).Length;
            Require(length > 0 && !Path.Exists(active));
            var hash = await HashFileAsync(partial, token);
            await Reject<CryptographicException>(() => PromoteAsync(output, approval, secret, true, token));
            await Reject<IOException>(() => PrepareAsync(extracted, output, approval, approval, key, secret, true, token));
            Require(!Path.Exists(active) && await ArchiveHashAsync(id, token) == approval.DesktopArchive);
            var failed = Path.Combine(root, "interrupted");
            Directory.Move(output, failed);
            StorageSecurity.Prepare(output, true);
            await PrepareAsync(extracted, output, approval, approval, key, secret, true, token);
            Require(new FileInfo(partial).Length == length * 2);
            Console.WriteLine("PASS 联合回执：持锁半写退出、拒绝切换与覆盖、保留失败目录后从原备份重试。");
            // 各自缺件时都不得切换。再模拟同名桌面文件内容变化，避免只检查存在性。
            foreach (var path in new[] { Path.Combine(pending, "desktop", "vault.json"), Path.Combine(pending, "service-key.dpapi") })
            {
                File.Move(path, path + ".held");
                try
                {
                    try { await PromoteAsync(output, approval, secret, true, token); throw new Exception("缺件仍然提交。"); }
                    catch (Exception e) when (e is FileNotFoundException or InvalidDataException) { }
                    Require(!Path.Exists(active) && !Path.Exists(path));
                }
                finally { File.Move(path + ".held", path); }
            }
            var envelope = Path.Combine(pending, "desktop", "vault.json");
            var original = await File.ReadAllBytesAsync(envelope, token);
            await File.AppendAllTextAsync(envelope, " ", token);
            await Reject<CryptographicException>(() => PromoteAsync(output, approval, secret, true, token));
            Require(!Path.Exists(active));
            await File.WriteAllBytesAsync(envelope, original, token);

            await CrashAsync(id, "promoted", 77, token, approval, secret);
            await VerifyAsync(output, approval, secret, true, token);
            if (scratchVolume is Guid volume)
            {
                var schedule = Path.Combine(active, "data", Scheduler);
                var beforeWrite = await HashFileAsync(schedule, token);
                CheckActiveVolume(root, active, volume);
                var afterWrite = await HashFileAsync(schedule, token);
                if (beforeWrite.SequenceEqual(afterWrite))
                    await VerifyAsync(output, approval, secret, true, token);
                else
                {
                    // 业务行回滚不等于加密数据库逐字节还原。禁止给已改变的副本补签回执。
                    await Reject<CryptographicException>(() => VerifyAsync(output, approval, secret, true, token));
                    Console.WriteLine("PASS 计划库摘要变化时旧联合回执被拒。");
                }
                var isolated = Path.Combine(root, "after-full");
                Directory.Move(output, isolated);
                StorageSecurity.Prepare(output, true);
                await PrepareAsync(extracted, output, approval, approval, key, secret, true, token);
                await PromoteAsync(output, approval, secret, true, token);
                await VerifyAsync(output, approval, secret, true, token);
                var kept = await HashFileAsync(Path.Combine(isolated, "active", "data", Scheduler), token);
                Require(kept.SequenceEqual(afterWrite));
                Console.WriteLine("PASS 独立 NTFS 虚拟卷：切换后计划库写满、释放空间重试、原备份重建与五库回执复验。");
            }
            await VaultProcessAsync(id, "active", token);
            await VaultProcessAsync(id, "source", token);
            Require(await ArchiveHashAsync(id, token) == approval.DesktopArchive);
            Require(!Directory.Exists(pending) && Directory.Exists(Path.Combine(active, "desktop")));
            var retained = await HashFileAsync(Path.Combine(failed, "pending", "proof.bin"), token);
            Require(!Path.Exists(Path.Combine(failed, "active")) && hash.SequenceEqual(retained));
            Console.WriteLine("PASS 联合恢复：桌面备份故障重试、恢复后强退、两侧缺件及替换拒绝、同卷切换后强退、五库复验和绩效冻结重放。");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // 仅由 Test-JointRecoveryVolume.ps1 在新建的 192 MiB 测试镜像内启用。
    private static void CheckActiveVolume(string root, string active, Guid volume)
    {
        var drive = new DriveInfo(Path.GetPathRoot(root)!);
        Require(volume != Guid.Empty && drive.DriveFormat == "NTFS" && drive.VolumeLabel == "CRS" + volume.ToString("N")[..20]);
        Require(drive.TotalSize is > 160 * 1024 * 1024 and <= 192 * 1024 * 1024 &&
                drive.Name != Path.GetPathRoot(Environment.SystemDirectory));
        var data = Path.Combine(active, "data");
        var key = ServiceKey.OpenExisting(active);
        try
        {
            // 用新连接逐行检查两张表被写入的字段，单独对比文件摘要。
            string[] ReadState()
            {
                using var db = Open(data, key);
                using var query = db.CreateCommand();
                query.CommandText = "PRAGMA integrity_check";
                Require(query.ExecuteScalar() as string == "ok");
                query.CommandText = """
                    SELECT (SELECT revision FROM task), request, state, code, typeof(payload), hex(payload)
                    FROM command_request ORDER BY request
                    """;
                using var reader = query.ExecuteReader();
                var rows = new List<string>();
                while (reader.Read())
                {
                    var values = new object[reader.FieldCount];
                    reader.GetValues(values);
                    rows.Add(System.Text.Json.JsonSerializer.Serialize(values));
                }
                Require(rows.Count == 2);
                return rows.ToArray();
            }

            var schedule = Path.Combine(data, Scheduler);
            var state = ReadState();
            var initial = SHA256.HashData(File.ReadAllBytes(schedule));
            // 不设 max_page_count。先改一行计划，再迫使后续命令写入超出虚拟卷剩余空间。
            void Exercise(bool full)
            {
                using var db = Open(data, key);
                using var cmd = db.CreateCommand();
                cmd.CommandText = "PRAGMA cache_size=64";
                cmd.ExecuteNonQuery();
                using var tx = db.BeginTransaction();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE task SET revision=revision+1";
                Require(cmd.ExecuteNonQuery() == 1);
                cmd.CommandText = "UPDATE command_request SET payload=zeroblob(8388608) WHERE code='Interrupted'";
                int changed;
                try { changed = cmd.ExecuteNonQuery(); }
                catch (SqliteException e) when (full && e.SqliteErrorCode == 13) { return; }
                Require(!full && changed == 2);
                tx.Rollback(); // 仅验证空间释放后同一写入能够完成，保留原回执对应的业务状态。
            }

            var free = drive.AvailableFreeSpace;
            Require(free is > 32 * 1024 * 1024 and <= 192 * 1024 * 1024);
            using (var filler = new FileStream(Path.Combine(root, "scratch.bin"), FileMode.CreateNew,
                       FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose))
            {
                filler.SetLength(free - 2 * 1024 * 1024);
                filler.Flush(true);
                Require(drive.AvailableFreeSpace <= 3 * 1024 * 1024);
                Exercise(true);
            }
            Require(drive.AvailableFreeSpace > 32 * 1024 * 1024);
            Require(state.SequenceEqual(ReadState()));
            var rolledBack = SHA256.HashData(File.ReadAllBytes(schedule));
            Console.WriteLine($"PASS SQLITE_FULL(13) 后计划、命令及完整性复核，计划库摘要一致={initial.SequenceEqual(rolledBack)}。");
            Exercise(false);
            Require(state.SequenceEqual(ReadState()));
            var retried = SHA256.HashData(File.ReadAllBytes(schedule));
            Console.WriteLine($"PASS 同一写入重试后主动回滚，计划库摘要与首次写入前一致={initial.SequenceEqual(retried)}。");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void InterruptJointProof(string root, string pending, Approval approval, byte[] secret)
    {
        using var lease = new FileStream(Path.Combine(root, "activation.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var key = ServiceKey.OpenExisting(pending);
        byte[] proof;
        try { proof = CreateProofAsync(pending, approval, key, secret, CancellationToken.None).GetAwaiter().GetResult(); }
        finally { CryptographicOperations.ZeroMemory(key); }
        using var stream = new FileStream(Path.Combine(pending, "proof.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(proof, 0, proof.Length / 2);
        stream.Flush(true);
        Environment.Exit(79);
    }

    private static async Task RestoreDesktopAsync(string output, Approval approval, CancellationToken token)
    {
        var id = approval.Request;
        Require(output == Path.Combine(TestRoot(id), "cut") && await ArchiveHashAsync(id, token) == approval.DesktopArchive);
        await VaultProcessAsync(id, "restore-cut", token);
        var pending = Path.Combine(output, "pending");
        Require(!Path.Exists(Path.Combine(output, "active")) && !Path.Exists(Path.Combine(pending, "proof.bin")));
        Require(await ArchiveHashAsync(id, token) == approval.DesktopArchive);
        await VaultProcessAsync(id, "pending", token);
    }

    private static async Task<string> ArchiveHashAsync(Guid id, CancellationToken token) =>
        Convert.ToHexString(await HashFileAsync(Path.Combine(TestRoot(id), "vault.crsbak"), token));

    private static async Task<SortedDictionary<string, string>> DesktopInventoryAsync(string directory, CancellationToken token)
    {
        var root = Path.Combine(directory, "desktop");
        CheckEntry(root, true);
        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in Directory.EnumerateFileSystemEntries(root))
        {
            CheckEntry(item, false);
            hashes.Add(Path.GetFileName(item), Convert.ToHexString(await HashFileAsync(item, token)));
        }
        Require(hashes.ContainsKey("vault.json") && hashes.ContainsKey("crs.db"));
        return hashes;
    }

    private static async Task VaultProcessAsync(Guid id, string phase, CancellationToken token)
    {
        // 限定使用同一构建配置下的验收程序。命令行不传口令、密钥或任意文件路径。
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../CRS.Tests.Verification/bin",
            configuration, "net10.0-windows", "CRS.Tests.Verification.dll"));
        if (!File.Exists(dll)) throw new FileNotFoundException("请先生成同配置的 Verification 验收程序。");
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { dll, "--joint-vault-fixture", id.ToString("N"), phase }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException();
        try { await child.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(90), token); }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
        Require(child.ExitCode == (phase == "restore-cut" ? 78 : 0));
    }
}
