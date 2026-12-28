using System.Security.Cryptography;

namespace CRS.Storage.Transfer;

/// <summary>仅备份已绑定的任务库与所属作用域。恢复只能写入另一套空模式，默认演练后回滚。</summary>
public static class PostgreSqlBackup
{
    public static BackupReceipt Create(string connectionString, Guid binding, string scope, string path,
        byte[] backupKey, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        if (File.Exists(path)) throw new IOException("拒绝覆盖已有备份。");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".partial";
        using (File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            using (var session = new MaintenanceSession(connectionString, scope))
            {
                if (binding == Guid.Empty || session.Query("""
                    SELECT 1 FROM crs_tasks.storage_binding WHERE singleton AND binding=$1 AND scope=$2
                    """, binding, scope) is not 1)
                    throw new InvalidDataException("备份来源和预期绑定不一致。");
                using var archive = new BackupArchive(temp, backupKey, null);
                using var tx = archive.Begin();
                archive.Query("INSERT INTO header VALUES(1,$p0,$p1,$p2)",
                    session.Connection.PostgreSqlVersion.Major, binding.ToString("N"), scope);
                foreach (var table in MaintenanceSession.Tables)
                {
                    var digest = Export(session, table, archive, token);
                    archive.Query("INSERT INTO manifest VALUES($p0,$p1,$p2)", table.Name, digest, Next(session, table));
                }
                token.ThrowIfCancellationRequested();
                tx.Commit();
                session.Transaction.Rollback();
            }
            string hash;
            using (var input = File.OpenRead(temp)) hash = Convert.ToHexString(SHA256.HashData(input));
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: false);
            return new(binding, scope, hash);
        }
        finally { File.Delete(temp); }
    }

    public static void Restore(string connectionString, BackupReceipt receipt, string path, byte[] backupKey,
        bool commit = false, CancellationToken token = default) =>
        RestoreOrVerify(connectionString, receipt, path, backupKey, true, commit, null, token);

    /// <summary>从另一条连接复验已提交的恢复结果。只在明确提供新绑定时允许宿主启用。</summary>
    public static void VerifyRestored(string connectionString, BackupReceipt receipt, string path, byte[] backupKey,
        Guid? newBinding = null, CancellationToken token = default) =>
        RestoreOrVerify(connectionString, receipt, path, backupKey, false, newBinding.HasValue, newBinding, token);

    private static void RestoreOrVerify(string connectionString, BackupReceipt receipt, string path,
        byte[] key, bool restore, bool commit, Guid? newBinding, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (newBinding == Guid.Empty || newBinding == receipt.SourceBinding)
            throw new ArgumentException("恢复必须分配全新的绑定标识。");
        using var archive = new BackupArchive(Path.GetFullPath(path), key, receipt);
        using var session = new MaintenanceSession(connectionString, receipt.Scope);
        if (archive.Query("SELECT major FROM header") is not long major || major != session.Connection.PostgreSqlVersion.Major)
            throw new InvalidDataException("二进制恢复要求相同的 PostgreSQL 主版本。");
        if (session.Query("SELECT binding FROM crs_tasks.storage_binding") is Guid existing &&
            (restore || existing != newBinding || session.Query("SELECT scope FROM crs_tasks.storage_binding") as string != receipt.Scope))
            throw new InvalidDataException("禁止写入已有绑定的仓储。");

        if (restore)
        {
            // 全部检查完成前不能写入任何表，包括触发器维护的摘要。
            foreach (var table in MaintenanceSession.Tables)
                if (session.Query($"SELECT 1 FROM {table.Target} LIMIT 1") != null)
                    throw new InvalidDataException($"恢复目标不是空库：{table.Name}");
            foreach (var table in MaintenanceSession.Tables)
            {
                token.ThrowIfCancellationRequested();
                if (table.Name == "task_latest") session.Query("DELETE FROM crs_tasks.task_latest");
                using (var stream = session.Connection.BeginRawBinaryCopy(
                    $"COPY {table.Target} ({table.Columns}) FROM STDIN (FORMAT BINARY)"))
                    archive.CopyTo(table.Name, stream, token);
                if (table.Identity is { } column)
                {
                    var next = ArchivedNext(archive, table);
                    session.Query($"ALTER TABLE {table.Target} ALTER COLUMN {column} RESTART WITH {next}");
                }
            }
        }

        foreach (var table in MaintenanceSession.Tables)
        {
            var digest = Export(session, table, null, token);
            if (archive.Query("SELECT digest FROM manifest WHERE name=$p0", table.Name) is not byte[] expected ||
                !digest.AsSpan().SequenceEqual(expected) || Next(session, table) != ArchivedNext(archive, table))
                throw new InvalidDataException($"恢复内容或序列不一致：{table.Name}");
        }
        if (session.Query("SELECT 1 FROM crs_budget.source_budget WHERE scope<>$1 LIMIT 1", receipt.Scope) != null)
            throw new InvalidDataException("恢复目标包含其他作用域。");
        if (newBinding is Guid id)
        {
            session.Query("""
                INSERT INTO crs_tasks.storage_binding VALUES(true,$1,$2) ON CONFLICT(singleton) DO NOTHING
                """, id, receipt.Scope);
            if (session.Query("SELECT 1 FROM crs_tasks.storage_binding WHERE binding=$1 AND scope=$2", id, receipt.Scope) is not 1)
                throw new InvalidDataException("恢复绑定核验失败。");
        }
        token.ThrowIfCancellationRequested();
        if (commit) session.Transaction.Commit();
        else session.Transaction.Rollback();
    }

    private static long ArchivedNext(BackupArchive archive, Table table) =>
        (long)archive.Query("SELECT next_id FROM manifest WHERE name=$p0", table.Name)!;

    private static long Next(MaintenanceSession session, Table table)
    {
        if (table.Identity is not { } column) return 0;
        // 已裁剪历史或回滚会留下空号，不能按现存记录推算序列。
        var next = (long)session.Query($"SELECT last_value + is_called::int FROM {table.Target}_{column}_seq")!;
        var highest = (long)session.Query($"SELECT COALESCE(MAX({column}),0) FROM {table.Target}")!;
        return next > highest ? next : throw new InvalidDataException($"来源序列无效：{table.Name}");
    }

    private static byte[] Export(MaintenanceSession session, Table table, BackupArchive? archive, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var filter = table == Table.Budget ? "WHERE scope=current_setting('crs.backup_scope')" : "";
        var sql = $"COPY (SELECT {table.Columns} FROM {table.Target} {filter} ORDER BY {table.PgOrder}) TO STDOUT (FORMAT BINARY)";
        using var stream = session.Connection.BeginRawBinaryCopy(sql);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        try
        {
            for (var part = 0; ; ++part)
            {
                token.ThrowIfCancellationRequested();
                var size = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                if (size == 0) break;
                hash.AppendData(buffer, 0, size);
                if (archive != null)
                    archive.Query("INSERT INTO blocks VALUES($p0,$p1,$p2)", table.Name, part,
                        size == buffer.Length ? buffer : buffer[..size]);
            }
            return hash.GetHashAndReset();
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
}
