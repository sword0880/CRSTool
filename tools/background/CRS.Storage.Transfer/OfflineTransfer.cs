using Npgsql;

namespace CRS.Storage.Transfer;

public sealed record TransferResult(bool Committed, IReadOnlyDictionary<string, long> Rows);

/// <summary>只接受可信离线快照和专用目标库。调用方持有主密钥，默认完整演练后回滚。</summary>
public static class OfflineTransfer
{
    public static TransferResult Import(string directory, byte[] masterKey, string connectionString,
        string scope, bool commit = false, CancellationToken token = default)
        => Run(directory, masterKey, connectionString, scope, false, commit, null, token);

    /// <summary>重新打开源快照和目标库逐列对账。默认不写入，显式指定绑定后才允许外部调度启动。</summary>
    public static TransferResult Reconcile(string directory, byte[] masterKey, string connectionString,
        string scope, Guid? binding = null, CancellationToken token = default)
        => Run(directory, masterKey, connectionString, scope, true, binding.HasValue, binding, token);

    private static TransferResult Run(string directory, byte[] masterKey, string connectionString,
        string scope, bool compareOnly, bool commit, Guid? binding, CancellationToken token)
    {
        if (binding == Guid.Empty) throw new ArgumentException("绑定标识不能为空。");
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
        var counts = new Dictionary<string, long>();
        if (!compareOnly)
        {
            if (Query("SELECT 1 FROM crs_tasks.storage_binding LIMIT 1") != null)
                throw new InvalidDataException("已绑定的目标库禁止导入。");
            foreach (var table in tables)
            {
                var scoped = table == Table.Budget;
                if (Query($"SELECT 1 FROM {table.Target}" + (scoped ? " WHERE scope=$1" : "") + " LIMIT 1", scoped) != null)
                    throw new InvalidDataException($"拒绝覆盖非空目标表：{table.Name}");
            }

            foreach (var table in tables)
            {
                token.ThrowIfCancellationRequested();
                // execution 触发器只覆盖未裁剪的历史，最新摘要仍须按源表还原。
                if (table.Name == "task_latest") Query("DELETE FROM crs_tasks.task_latest");
                table.Copy(table == Table.Budget ? budget.Db : tasks.Db, pg, scope, token);
                if (table.Identity is { } column)
                {
                    // 事务性重置，演练或失败时不遗留序列变更。
                    Query($"ALTER TABLE {table.Target} ALTER COLUMN {column} RESTART WITH {Next(table, column)}");
                }
            }
        }

        long Next(Table table, string column)
        {
            var max = (long)Query($"SELECT COALESCE(MAX({column}),0) FROM {table.Target}")!;
            return checked(Math.Max(0, max) + 1);
        }

        foreach (var table in tables)
        {
            token.ThrowIfCancellationRequested();
            counts[table.Name] = table.Verify(table == Table.Budget ? budget.Db : tasks.Db, pg, scope, token);
            if (table.Identity is { } column)
            {
                // 不调用 nextval。要求 v1 默认标识列的下一次写入恰好接续源序号。
                var sequence = $"{table.Target}_{column}_seq";
                if (Query($"SELECT last_value + is_called::int FROM {sequence}") is not long next ||
                    next != Next(table, column))
                    throw new InvalidDataException($"迁移序列不一致：{table.Name}");
            }
        }
        if (binding is Guid id)
        {
            // 只有独立重连对账成功才生成启用凭据。重复确认同一绑定幂等，拒绝改绑。
            using var bind = new NpgsqlCommand("""
                INSERT INTO crs_tasks.storage_binding(singleton,binding,scope) VALUES(true,$1,$2)
                ON CONFLICT(singleton) DO NOTHING
                """, pg, tx);
            bind.Parameters.AddWithValue(id);
            bind.Parameters.AddWithValue(scope);
            bind.ExecuteNonQuery();
            if (Query("SELECT binding FROM crs_tasks.storage_binding WHERE singleton AND scope=$1", true) is not Guid actual ||
                actual != id) throw new InvalidDataException("目标已有不同的迁移绑定。");
        }
        token.ThrowIfCancellationRequested();
        if (commit) tx.Commit();
        else tx.Rollback();
        return new(commit, counts);
    }
}
