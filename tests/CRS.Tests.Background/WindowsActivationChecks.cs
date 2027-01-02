using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.IO;
using CRS.Timing;
using CRS.Worker.Service;
using Microsoft.Data.Sqlite;
using static CRS.Worker.Service.WindowsSnapshotFormat;

// 仅在验收宿主中装配合成恢复副本。没有生产安装、调度或自动启用计划的入口。
internal static partial class WindowsActivationChecks
{
    internal sealed record Approval(Guid Request, Guid Bundle, string Source, string Target, string ManifestHash,
        WindowsSnapshotFacts Before)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? DesktopArchive { get; init; }
    }

    internal static async Task RunAsync(string extracted, Guid bundle, string source, byte[] key, byte[] secret,
        WindowsSnapshotFacts before, CancellationToken token)
    {
        var id = Guid.NewGuid();
        var root = TestRoot(id);
        StorageSecurity.Prepare(root, true);
        try
        {
            var approval = new Approval(Guid.NewGuid(), bundle, source, new string('A', 64),
                Convert.ToHexString(await HashFileAsync(Path.Combine(extracted, Manifest), token)), before);
            Require(before.EnabledPlans == 1 && before.PendingCommands == 2 && before.InterruptedOrRunningExecutions == 1);
            var output = Path.Combine(root, "copy");
            StorageSecurity.Prepare(output, true);
            Task Prepare(Approval? consent, bool full = false) =>
                PrepareAsync(extracted, output, approval, consent, key, secret, true, token, full, !full && output == Path.Combine(root, "cut") ? id : null);
            await Reject<UnauthorizedAccessException>(() => Prepare(null));
            await Reject<UnauthorizedAccessException>(() => Prepare(approval with { Request = Guid.NewGuid() }));
            Require(!Directory.EnumerateFileSystemEntries(output).Any());
            await File.WriteAllTextAsync(Path.Combine(output, "keep"), "old", token);
            await Reject<IOException>(() => Prepare(approval));
            Require(await File.ReadAllTextAsync(Path.Combine(output, "keep"), token) == "old");

            output = Path.Combine(root, "full");
            StorageSecurity.Prepare(output, true);
            try { await Prepare(approval, full: true); throw new Exception("未触发计划库空间不足。"); }
            catch (SqliteException error) when (error.SqliteErrorCode == 13) { }
            Require(!Directory.Exists(Path.Combine(output, "active")) && !File.Exists(Path.Combine(output, "pending", "proof.bin")));
            CheckOriginalSchedule(output, key);
            await Reject<IOException>(() => Prepare(approval));

            output = Path.Combine(root, "cut");
            StorageSecurity.Prepare(output, true);
            await Prepare(approval);
            await Reject<InvalidDataException>(() => VerifyAsync(output, approval, secret, true, token));
            // 真正退出子进程，既测试 SQLite 未提交事务，也测试目录提交后应答丢失。
            var pending = Path.Combine(output, "pending");
            var proof = Path.Combine(pending, "proof.bin");
            var original = await File.ReadAllBytesAsync(proof, token);
            var broken = original.ToArray();
            broken[^1] ^= 1;
            await File.WriteAllBytesAsync(proof, broken, token);
            await Reject<CryptographicException>(() => PromoteAsync(output, approval, secret, true, token));
            await File.WriteAllBytesAsync(proof, original, token);
            var keyFile = Path.Combine(pending, "service-key.dpapi");
            File.Move(keyFile, keyFile + ".held");
            await Reject<FileNotFoundException>(() => PromoteAsync(output, approval, secret, true, token));
            File.Move(keyFile + ".held", keyFile);
            var unexpected = Path.Combine(pending, "data", "unknown");
            await File.WriteAllTextAsync(unexpected, "fixture", token);
            await Reject<InvalidDataException>(() => PromoteAsync(output, approval, secret, true, token));
            File.Delete(unexpected);
            Require(!Path.Exists(Path.Combine(output, "active")));
            await CrashAsync(id, "promoted", 77, token, approval, secret);
            await VerifyAsync(output, approval, secret, true, token);
            await Reject<IOException>(() => Prepare(approval));
            await Reject<CryptographicException>(() => VerifyAsync(output, approval with { Target = new string('B', 64) }, secret, true, token));
            await Reject<CryptographicException>(() => VerifyAsync(output, approval with { Request = Guid.NewGuid() }, secret, true, token));
            var raw = Directory.EnumerateFiles(Path.Combine(output, "active", "data", RawDirectory), "*.raw").First();
            await File.AppendAllTextAsync(raw, "changed", token);
            await Reject<InvalidDataException>(() => VerifyAsync(output, approval, secret, true, token));
            Console.WriteLine("PASS 合成激活副本：授权与目标绑定、非空拒绝、SQLITE_FULL、事务中断、提交后中断、复验与原件漂移。");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string TestRoot(Guid id) => PhysicalPathGuard.RejectLinks(
        Path.Combine(Path.GetTempPath(), "CRS.Activation-" + id.ToString("N")));

    internal static async Task PrepareAsync(string verified, string root, Approval expected, Approval? consent,
        byte[] key, byte[] secret, bool console, CancellationToken token, bool full = false, Guid? cutId = null,
        bool deferJointProof = false)
    {
        if (consent != expected || expected.Request == Guid.Empty) throw new UnauthorizedAccessException();
        StorageSecurity.Validate(root, console, token);
        if (Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("激活目标非空。");
        using var lease = new FileStream(Path.Combine(root, "activation.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var pending = Directory.CreateDirectory(Path.Combine(root, "pending")).FullName;
        var manifest = await File.ReadAllBytesAsync(PhysicalPathGuard.Child(verified, Manifest), token);
        Require(Convert.ToHexString(SHA256.HashData(manifest)) == expected.ManifestHash);
        var files = ReadManifest(manifest, expected.Bundle, expected.Source);
        var data = Directory.CreateDirectory(Path.Combine(pending, "data")).FullName;
        foreach (var name in files.Keys)
        {
            token.ThrowIfCancellationRequested();
            var destination = PhysicalPathGuard.Child(data, name);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input = File.OpenRead(PhysicalPathGuard.Child(Path.Combine(verified, "data"), name));
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output, token);
            output.Flush(true);
        }
        await CheckDataFilesAsync(data, files, CheckEntry, token);
        Require(WindowsSnapshotDatabaseChecks.Read(data, files, key, token) == expected.Before);
        Write(Path.Combine(pending, Manifest), manifest);
        ServiceKey.WriteNew(pending, key);
        if (cutId.HasValue)
        {
            await CrashAsync(cutId.Value, "transaction", 76, token);
            Require(File.Exists(Path.Combine(data, Scheduler + "-journal")));
            CheckOriginalSchedule(root, key);
        }
        Suspend(data, key, token, full);
        if (expected.DesktopArchive is not null)
        {
            await RestoreDesktopAsync(root, expected, token);
            if (deferJointProof) return; // 另一个验收进程单独持锁写回执，模拟写入中断。
        }
        Write(Path.Combine(pending, "proof.bin"), await CreateProofAsync(pending, expected, key, secret, token));
        StorageSecurity.Validate(root, console, token);
    }

    private static async Task<byte[]> CreateProofAsync(string pending, Approval expected, byte[] key, byte[] secret,
        CancellationToken token)
    {
        var digest = await BindingAsync(pending, expected, key, token);
        return ServiceKeyRecoveryEnvelope.Seal(key, secret, expected.Bundle, digest);
    }

    internal static async Task PromoteAsync(string root, Approval expected, byte[] secret, bool console, CancellationToken token)
    {
        StorageSecurity.Validate(root, console, token);
        using var lease = new FileStream(Path.Combine(root, "activation.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var pending = Path.Combine(root, "pending");
        var active = Path.Combine(root, "active");
        Require(Directory.Exists(pending) && !Path.Exists(active));
        await VerifyCopyAsync(pending, expected, secret, token);
        token.ThrowIfCancellationRequested();
        Directory.Move(pending, active);
    }

    internal static async Task VerifyAsync(string root, Approval expected, byte[] secret, bool console, CancellationToken token)
    {
        StorageSecurity.Validate(root, console, token);
        using var lease = new FileStream(Path.Combine(root, "activation.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var active = Path.Combine(root, "active");
        Require(!Path.Exists(Path.Combine(root, "pending")) && Directory.Exists(active));
        await VerifyCopyAsync(active, expected, secret, token);
    }

    private static async Task VerifyCopyAsync(string active, Approval expected, byte[] secret, CancellationToken token)
    {
        var local = ServiceKey.OpenExisting(active);
        try
        {
            var digest = await BindingAsync(active, expected, local, token);
            using var proof = ServiceKeyRecoveryEnvelope.Open(await File.ReadAllBytesAsync(Path.Combine(active, "proof.bin"), token),
                secret, expected.Bundle, digest);
            var signed = proof.Copy();
            try { Require(CryptographicOperations.FixedTimeEquals(signed, local)); }
            finally { CryptographicOperations.ZeroMemory(signed); }
        }
        finally { CryptographicOperations.ZeroMemory(local); }
    }

    private static async Task<byte[]> BindingAsync(string directory, Approval expected, byte[] key, CancellationToken token)
    {
        var manifest = await File.ReadAllBytesAsync(Path.Combine(directory, Manifest), token);
        Require(Convert.ToHexString(SHA256.HashData(manifest)) == expected.ManifestHash);
        var files = ReadManifest(manifest, expected.Bundle, expected.Source);
        var data = Path.Combine(directory, "data");
        // 唯一允许变动的文件是隔离副本的计划库，将其新摘要连同源清单、授权、目标发行绑定到回执。
        files[Scheduler] = Convert.ToHexString(await HashFileAsync(Path.Combine(data, Scheduler), token));
        await CheckDataFilesAsync(data, files, CheckEntry, token);
        var after = WindowsSnapshotDatabaseChecks.Read(data, files, key, token);
        Require(after == (expected.Before with { EnabledPlans = 0, PendingCommands = 0 }));
        using var db = Open(data, key, readOnly: true);
        using var check = db.CreateCommand();
        check.CommandText = """
            SELECT (SELECT COUNT(*) FROM execution WHERE result='Running' OR (result='Interrupted' AND ended IS NULL))
                 + (SELECT COUNT(*) FROM task_latest WHERE result='Running')
                 + (SELECT COUNT(*) FROM task WHERE enabled<>0)
            """;
        Require(Convert.ToInt64(check.ExecuteScalar()) == 0);
        check.CommandText = "SELECT COUNT(*) FROM command_request WHERE state='Completed' AND code='Interrupted'";
        Require(Convert.ToInt64(check.ExecuteScalar()) >= expected.Before.PendingCommands);
        if (expected.DesktopArchive is not null)
        {
            var desktop = await DesktopInventoryAsync(directory, token);
            return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Format = 2, expected, after, Schedule = files[Scheduler], desktop }));
        }
        Require(!Path.Exists(Path.Combine(directory, "desktop")));
        return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Format = 1, expected, after, Schedule = files[Scheduler] }));
    }

    private static SqliteConnection Open(string data, byte[] key, bool readOnly = false)
    {
        var file = PhysicalPathGuard.Child(data, Scheduler);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = readOnly ? new Uri(file).AbsoluteUri + "?immutable=1" : file,
            Password = Convert.ToHexString(key), Pooling = false,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private static void Suspend(string data, byte[] key, CancellationToken token, bool full, bool cut = false)
    {
        using var db = Open(data, key);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=DELETE";
        Require(cmd.ExecuteScalar() as string == "delete");
        if (full)
        {
            cmd.CommandText = "PRAGMA main.page_count";
            var pages = Convert.ToInt32(cmd.ExecuteScalar());
            cmd.CommandText = $"PRAGMA main.max_page_count={pages}";
            Require(pages > 0 && Convert.ToInt32(cmd.ExecuteScalar()) == pages);
            cmd.CommandText = """
                CREATE TEMP TRIGGER exhaust_on_command AFTER UPDATE ON main.command_request
                BEGIN UPDATE command_request SET payload=zeroblob(4194304) WHERE request=NEW.request; END;
                """;
            cmd.ExecuteNonQuery();
        }
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE task SET enabled=0,revision=revision+1,reconcile=1 WHERE enabled<>0;
            UPDATE execution SET ended=$ended,result='Interrupted' WHERE result='Running';
            UPDATE task_latest SET result='Interrupted' WHERE result='Running';
            UPDATE command_request SET state='Completed',code='Interrupted' WHERE state IN ('Pending','Queued','Running');
            """;
        cmd.Parameters.AddWithValue("$ended", BeijingClock.Serialize(BeijingClock.Now));
        cmd.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        if (cut) Environment.Exit(76);
        tx.Commit();
    }

    private static void CheckOriginalSchedule(string root, byte[] key)
    {
        using var db = Open(Path.Combine(root, "pending", "data"), key);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT COUNT(*) FROM task WHERE enabled=1)=1
               AND (SELECT COUNT(*) FROM execution WHERE result='Running' AND ended IS NULL)=1
               AND (SELECT COUNT(*) FROM command_request WHERE state IN ('Pending','Queued','Running'))=2
            """;
        Require(Convert.ToInt32(cmd.ExecuteScalar()) == 1);
    }

    private static async Task CrashAsync(Guid id, string point, int exit, CancellationToken token,
        Approval? approval = null, byte[]? secret = null)
    {
        var host = Environment.ProcessPath ?? throw new InvalidOperationException();
        var start = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(WindowsActivationChecks).Assembly.Location);
        start.ArgumentList.Add("--activation-fixture-child");
        start.ArgumentList.Add(id.ToString("N"));
        start.ArgumentList.Add(point);
        using var child = Process.Start(start) ?? throw new InvalidOperationException();
        try
        {
            // 只向本次合成子进程传递验收凭据，避免出现在参数和日志。
            using (var input = child.StandardInput.BaseStream)
            {
                if (secret is not null)
                {
                    await input.WriteAsync(secret, token);
                    await JsonSerializer.SerializeAsync(input, approval, cancellationToken: token);
                }
            }
            await child.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(90), token);
        }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
        Require(child.ExitCode == exit);
    }

    internal static void CrashChild(Guid id, string point)
    {
        var root = Path.Combine(TestRoot(id), "cut");
        StorageSecurity.Validate(root, true);
        var pending = Path.Combine(root, "pending");
        if (point is "promoted" or "joint-proof" or "joint-committed")
        {
            using var input = Console.OpenStandardInput();
            var secret = new byte[32];
            try
            {
                input.ReadExactly(secret);
                var expected = JsonSerializer.Deserialize<Approval>(input) ?? throw new InvalidDataException();
                if (point == "joint-committed")
                {
                    Require(expected.Request == id && expected.DesktopArchive is not null);
                    VerifyAsync(root, expected, secret, true, CancellationToken.None).GetAwaiter().GetResult();
                    CommitAndExit(root, id);
                    throw new InvalidOperationException("提交后未中断。");
                }
                if (point == "joint-proof")
                {
                    Require(expected.Request == id && expected.DesktopArchive is not null);
                    InterruptJointProof(root, pending, expected, secret);
                    throw new InvalidOperationException("联合回执写入未中断。");
                }
                PromoteAsync(root, expected, secret, true, CancellationToken.None).GetAwaiter().GetResult();
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
            Environment.Exit(77);
        }
        Require(point == "transaction" && !Path.Exists(Path.Combine(pending, "proof.bin")));
        var key = ServiceKey.OpenExisting(pending);
        try { Suspend(Path.Combine(pending, "data"), key, CancellationToken.None, false, cut: true); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void Write(string path, byte[] bytes)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes);
        output.Flush(true);
    }

    private static void CheckEntry(string path, bool directory)
    {
        StorageSecurity.RejectLinks(path);
        Require(directory ? Directory.Exists(path) : File.Exists(path));
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("未拒绝异常激活副本。");
    }

    private static void Require(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidDataException($"合成恢复副本验收失败，行号 {line}。");
    }
}
