using System.Data.Common;
using CRS.Worker.Service;
using Npgsql;

namespace CRS.Worker.Storage.PostgreSql;

/// <summary>使用独立的数据库认证与任务模式，不接收插件传入的连接配置，不保存本地服务密钥。</summary>
public sealed class PostgreSqlTaskProvider(string connectionString) : ITaskRepositoryProvider
{
    public ITaskRepositorySession OpenTasks(string directory, byte[] key, Action<string>? stage = null) =>
        new PostgreSqlTaskRepository(connectionString, stage);
}

internal sealed class PostgreSqlTaskRepository : RelationalTaskRepository
{
    private readonly NpgsqlConnection connection;
    private bool failed;
    protected override string StartedInstantSql => "CAST(started AS timestamp with time zone)";
    protected override string CreatedInstantSql => "CAST(created AS timestamp with time zone)";
    protected override DbConnection TaskConnection =>
        !failed ? connection : throw new IOException("任务写入会话已失效。");

    internal PostgreSqlTaskRepository(string connectionString, Action<string>? stage, Action<NpgsqlConnection>? beforeRecovery = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        connection = PostgreSqlSession.Create(connectionString);
        try
        {
            connection.Open();
            stage?.Invoke("SchedulerConnected");
            // 会话级单写者锁必须先于 Running 恢复。禁止第二个进程将活跃执行改成中断。
            using var lease = new NpgsqlCommand("SELECT pg_catalog.pg_try_advisory_lock(771401, 1)", connection);
            if (lease.ExecuteScalar() is not true) throw new IOException("任务库已有写入会话。");
            using var version = new NpgsqlCommand("SELECT version FROM crs_tasks.schema_version WHERE singleton", connection);
            if (version.ExecuteScalar() is not 1) throw new InvalidDataException("任务库模式版本不兼容。");
            using var settings = new NpgsqlCommand("""
                SET search_path = pg_catalog, crs_tasks, pg_temp;
                SET synchronous_commit = on;
                SELECT t.plugin,v.node,e.started,p.sequence,a.utc,c.request,l.result,n.attempted
                FROM crs_tasks.task t,crs_tasks.task_vpn v,crs_tasks.execution e,crs_tasks.execution_progress p,
                    crs_tasks.audit a,crs_tasks.command_request c,crs_tasks.task_latest l,crs_tasks.task_failure_notice n
                LIMIT 0
                """, connection);
            settings.ExecuteNonQuery();
            beforeRecovery?.Invoke(connection);
            using var tx = connection.BeginTransaction();
            RecoverTasks(tx);
            tx.Commit();
            stage?.Invoke("SchedulerOpened");
        }
        catch (DbException error)
        {
            connection.Dispose();
            throw TranslateFailure(error);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    protected override Exception TranslateFailure(DbException error)
    {
        failed = true;
        return error switch
        {
            PostgresException { SqlState: "42501" or "28P01" or "28000" } =>
                new UnauthorizedAccessException("任务数据库访问被拒绝。"),
            PostgresException { SqlState: "42P01" or "42703" or "3F000" or "23514" } =>
                new InvalidDataException("任务模式或数据无效。"),
            _ => new IOException("任务数据库不可用。")
        };
    }

    public override void Dispose()
    {
        lock (gate)
        {
            failed = true;
            connection.Dispose();
        }
    }
}
