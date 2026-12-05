using System.Text.Json;
using CRS.IO;
using CRS.Timing;
using CRS.Worker.Ipc;
using Microsoft.Data.Sqlite;

namespace CRS.Worker.Service.Linux;

internal sealed record WindowsRestoreReceipt(WindowsSnapshotStageReceipt Staging, WindowsSnapshotFacts RestoredFacts);

internal static class WindowsRestoreMaterializer
{
    internal const string CredentialName = "worker-sqlcipher.cred";
    internal const string ReceiptName = "restore-audit.json";

    internal static async Task<WindowsRestoreReceipt> PrepareAsync(string stage, Guid bundleId, string sourceRelease,
        string outputPath, string targetProgram, string targetRelease, byte[] secret,
        Func<byte[], string, CancellationToken, Task> protectCredential, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(outputPath)) throw new ArgumentException("需要安装工作目录的绝对路径。");
        var output = PhysicalPathGuard.RejectLinks(outputPath);
        if (OperatingSystem.IsLinux()) LinuxSocketIdentity.RequirePrivateDirectory(output);
        if (Directory.EnumerateFileSystemEntries(output).Any()) throw new InvalidDataException("安装工作目录必须为空。");

        WindowsRestoreReceipt? prepared = null;
        await WindowsSnapshotStaging.WithVerifiedAsync(stage, bundleId, sourceRelease, targetProgram, targetRelease, secret,
            async (scheduled, files, receipt, key) =>
            {
                var state = WindowsSnapshotStaging.CreatePrivateDirectory(Path.Combine(output, "state"));
                var target = WindowsSnapshotStaging.CreatePrivateDirectory(Path.Combine(state, LinuxWorkerHost.ScheduledBusinessDirectory));
                foreach (var directory in new[] { state, target })
                    await WindowsSnapshotStaging.WritePrivateAsync(Path.Combine(directory, WindowsSnapshotStaging.PendingMarker), bundleId.ToByteArray(), token);
                await WindowsSnapshotStaging.CopyDataAsync(scheduled, target, files, fromStaging: true, token);
                SuspendImportedWork(target, key, token);
                var facts = WindowsSnapshotDatabaseChecks.Read(target, files, key, token, LinuxWorkerHost.Database);
                if (facts != (receipt.SourceAudit.Facts with { EnabledPlans = 0, PendingCommands = 0 }))
                    throw new InvalidDataException("激活副本的历史数据核对失败。");
                await protectCredential(key, Path.Combine(output, CredentialName), token);
                prepared = new(receipt, facts);
                await WindowsSnapshotStaging.WritePrivateAsync(Path.Combine(output, ReceiptName), JsonSerializer.SerializeToUtf8Bytes(prepared), token);
            }, token);
        return prepared ?? throw new InvalidDataException("安装准备未生成回执。");
    }

    private static void SuspendImportedWork(string data, byte[] key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = PhysicalPathGuard.Child(data, LinuxWorkerHost.Database), Password = Convert.ToHexString(key),
            Mode = SqliteOpenMode.ReadWrite, Pooling = false
        };
        using var db = new SqliteConnection(options.ToString());
        db.Open();
        using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE task SET enabled=0,revision=revision+1,reconcile=1 WHERE enabled<>0;
            UPDATE execution SET ended=$ended,result='Interrupted' WHERE result='Running';
            UPDATE task_latest SET result='Interrupted' WHERE result='Running';
            UPDATE command_request SET state='Completed',code='Interrupted' WHERE state IN ('Pending','Queued','Running');
            """;
        command.Parameters.AddWithValue("$ended", BeijingClock.Serialize(BeijingClock.Now));
        command.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        using var closeJournal = db.CreateCommand();
        closeJournal.CommandText = "PRAGMA journal_mode=DELETE";
        if (closeJournal.ExecuteScalar() as string != "delete") throw new InvalidDataException("激活副本仍有活动的 SQLite 日志。");
    }
}
