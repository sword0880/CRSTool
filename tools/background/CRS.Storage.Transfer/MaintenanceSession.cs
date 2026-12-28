using Npgsql;

namespace CRS.Storage.Transfer;

// 迁移、备份、还原使用同一对租约，整个维护事务独占九表和绑定表。
internal sealed class MaintenanceSession : IDisposable
{
    internal static readonly Table[] Tables = Table.Tasks.Append(Table.Budget).ToArray();
    internal NpgsqlConnection Connection { get; }
    internal NpgsqlTransaction Transaction { get; }

    internal MaintenanceSession(string connectionString, string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var options = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false, Multiplexing = false, Enlist = false, IncludeErrorDetail = false, LogParameters = false
        };
        Connection = new NpgsqlConnection(options.ConnectionString);
        try
        {
            Connection.Open();
            Transaction = Connection.BeginTransaction();
            Query("SET LOCAL search_path=pg_catalog; SET LOCAL synchronous_commit=on; SET LOCAL lock_timeout='5s'");
            if (Query("SELECT pg_try_advisory_xact_lock(771401,1)") is not true ||
                Query("SELECT pg_try_advisory_xact_lock(hashtextextended($1,771401))", scope) is not true)
                throw new IOException("目标任务仓储或预算仍有活动会话。");
            if (Query("SELECT version FROM crs_tasks.schema_version WHERE singleton FOR SHARE") is not 1 ||
                Query("SELECT version FROM crs_budget.schema_version WHERE singleton FOR SHARE") is not 1)
                throw new InvalidDataException("不支持的目标库版本。");
            Query("LOCK TABLE crs_tasks.storage_binding," + string.Join(",", Tables.Select(t => t.Target)) +
                " IN SHARE ROW EXCLUSIVE MODE NOWAIT");
            Query("SELECT set_config('crs.backup_scope',$1,true)", scope);
        }
        catch { Connection.Dispose(); throw; }
    }

    internal object? Query(string sql, params object[] parameters)
    {
        using var command = new NpgsqlCommand(sql, Connection, Transaction);
        foreach (var value in parameters) command.Parameters.AddWithValue(value);
        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        try { Transaction.Dispose(); }
        finally { Connection.Dispose(); }
    }
}
