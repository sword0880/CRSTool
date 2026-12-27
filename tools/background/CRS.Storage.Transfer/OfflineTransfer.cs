using Npgsql;

namespace CRS.Storage.Transfer;

public sealed record TransferResult(bool Committed, IReadOnlyDictionary<string, long> Rows);

/// <summary>只接受可信离线快照和专用目标库。调用方持有主密钥，默认完整演练后回滚。</summary>
public static class OfflineTransfer
{
    public static TransferResult Import(string directory, byte[] masterKey, string connectionString,
        string scope, bool commit = false, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        if (masterKey is not { Length: 32 }) throw new ArgumentException("快照主密钥长度错误。");
        token.ThrowIfCancellationRequested();
        SQLitePCL.Batteries_V2.Init();
        using var tasks = new Snapshot(directory, masterKey, false);
        using var budget = new Snapshot(directory, masterKey, true);
        var options = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false, Multiplexing = false, Enlist = false, IncludeErrorDetail = false, LogParameters = false
        };
        using var pg = new NpgsqlConnection(options.ConnectionString);
        pg.Open();
        using var tx = pg.BeginTransaction();
        object? Query(string sql, bool scoped = false)
        {
            using var command = new NpgsqlCommand(sql, pg, tx);
            if (scoped) command.Parameters.AddWithValue(scope);
            return command.ExecuteScalar();
        }

        Query("SET LOCAL search_path=pg_catalog; SET LOCAL synchronous_commit=on; SET LOCAL lock_timeout='5s'");
        if (Query("SELECT pg_try_advisory_xact_lock(771401,1)") is not true ||
            Query("SELECT pg_try_advisory_xact_lock(hashtextextended($1,771401))", true) is not true)
            throw new IOException("目标任务仓储或预算仍有活动会话。");
        if (Query("SELECT version FROM crs_tasks.schema_version WHERE singleton FOR SHARE") is not 1 ||
            Query("SELECT version FROM crs_budget.schema_version WHERE singleton FOR SHARE") is not 1)
            throw new InvalidDataException("不支持的目标库版本。");

        var tables = Table.Tasks.Append(Table.Budget).ToArray();
        // 即使其他写入者未使用适配器的会话锁，也不能在空库检查之后插入数据。
        Query("LOCK TABLE " + string.Join(",", tables.Select(t => t.Target)) + " IN SHARE ROW EXCLUSIVE MODE NOWAIT");
        foreach (var table in tables)
        {
            var scoped = table == Table.Budget;
            if (Query($"SELECT 1 FROM {table.Target}" + (scoped ? " WHERE scope=$1" : "") + " LIMIT 1", scoped) != null)
                throw new InvalidDataException($"拒绝覆盖非空目标表：{table.Name}");
        }

        var counts = new Dictionary<string, long>();
        foreach (var table in tables)
        {
            token.ThrowIfCancellationRequested();
            // execution 触发器生成的摘要不包含已被裁剪的历史，以快照独立摘要为准。
            if (table.Name == "task_latest") Query("DELETE FROM crs_tasks.task_latest");
            counts[table.Name] = table.Copy(table == Table.Budget ? budget.Db : tasks.Db, pg, scope, token);
            if (table.Identity is { } column)
            {
                var max = (long)Query($"SELECT COALESCE(MAX({column}),0) FROM {table.Target}")!;
                var next = checked(Math.Max(0, max) + 1);
                // RESTART 参与事务回滚。setval 会在演练和失败时遗留序列变更。
                Query($"ALTER TABLE {table.Target} ALTER COLUMN {column} RESTART WITH {next}");
            }
        }
        foreach (var table in tables)
            table.Verify(table == Table.Budget ? budget.Db : tasks.Db, pg, scope, token);

        token.ThrowIfCancellationRequested();
        if (commit) tx.Commit();
        else tx.Rollback();
        return new(commit, counts);
    }
}
