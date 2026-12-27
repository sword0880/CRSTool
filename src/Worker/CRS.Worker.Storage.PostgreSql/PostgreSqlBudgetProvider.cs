using CRS.Worker.Abstractions;
using CRS.Worker.Service;
using Npgsql;

namespace CRS.Worker.Storage.PostgreSql;

/// <summary>仅替换来源预算，调度仓储、密钥与文件策略仍归传入的提供方管理。</summary>
public sealed class PostgreSqlBudgetProvider(
    IWorkerStorageProvider tasks, string connectionString, string scope) : IWorkerStorageProvider
{
    public IWorkerRepository OpenRepository(string directory, byte[] key, Action<string>? stage = null) =>
        tasks.OpenRepository(directory, key, stage);

    public ISourceBudgetStore OpenBudgets(string directory, byte[] key) =>
        new PostgreSqlBudgetStore(connectionString, scope);
}

internal static class PostgreSqlSession
{
    internal static NpgsqlConnection Create(string connectionString)
    {
        // 会话锁必须绑定同一个物理连接。禁止连接池、事务征用和隐式重连。
        var config = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Multiplexing = false, Pooling = false, Enlist = false, Timeout = 5, CommandTimeout = 5,
            IncludeErrorDetail = false, LogParameters = false
        };
        return new(config.ConnectionString);
    }
}

internal sealed class PostgreSqlBudgetStore : ISourceBudgetStore
{
    private readonly NpgsqlConnection connection;
    private readonly string scope;
    private bool failed;

    internal PostgreSqlBudgetStore(string connectionString, string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        this.scope = scope;
        connection = PostgreSqlSession.Create(connectionString);
        try
        {
            Run(() =>
            {
                connection.Open();
                using var version = new NpgsqlCommand("SELECT version FROM crs_budget.schema_version WHERE singleton", connection);
                if (version.ExecuteScalar() is not 1)
                    throw new InvalidDataException("来源预算模式版本不兼容。");
                using var check = new NpgsqlCommand("""
                    SELECT scope, source, next_ticks, blocked_ticks, failures FROM crs_budget.source_budget LIMIT 0
                    """, connection);
                check.ExecuteNonQuery();
                using var lease = new NpgsqlCommand("SELECT pg_catalog.pg_try_advisory_lock(pg_catalog.hashtextextended($1, 771401))", connection);
                lease.Parameters.AddWithValue(scope);
                if (lease.ExecuteScalar() is not true) throw new IOException("该来源预算已有写入会话。");
                return true;
            });
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public SourceBudgetState Read(string source) => Run<SourceBudgetState>(() =>
    {
        using var cmd = Command("""
            SELECT next_ticks, blocked_ticks, failures FROM crs_budget.source_budget WHERE scope=$1 AND source=$2
            """, source);
        using var rows = cmd.ExecuteReader();
        if (!rows.Read()) return new(DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0);
        if (rows[0] is not long next || rows[1] is not long blocked || rows[2] is not int failures ||
            next < 0 || next > DateTime.MaxValue.Ticks || blocked < 0 || blocked > DateTime.MaxValue.Ticks ||
            failures is < 0 or > 16 || rows.Read())
            throw new InvalidDataException("来源预算状态损坏。");
        return new(new(next, TimeSpan.Zero), new(blocked, TimeSpan.Zero), failures);
    });

    public void Save(string source, SourceBudgetState state)
    {
        if (state.Failures is < 0 or > 16) throw new InvalidDataException("来源失败次数越界。");
        Run(() =>
        {
            using var tx = connection.BeginTransaction();
            using var sync = new NpgsqlCommand("SET LOCAL synchronous_commit = on", connection, tx);
            sync.ExecuteNonQuery();
            using var cmd = Command("""
                INSERT INTO crs_budget.source_budget(scope, source, next_ticks, blocked_ticks, failures)
                VALUES ($1,$2,$3,$4,$5)
                ON CONFLICT(scope, source) DO UPDATE SET next_ticks=excluded.next_ticks,
                    blocked_ticks=excluded.blocked_ticks, failures=excluded.failures
                """, source);
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue(state.NextUtc.UtcTicks);
            cmd.Parameters.AddWithValue(state.BlockedUtc.UtcTicks);
            cmd.Parameters.AddWithValue(state.Failures);
            if (cmd.ExecuteNonQuery() != 1) throw new IOException("来源预算提交失败。");
            tx.Commit();
            return true;
        });
    }

    private NpgsqlCommand Command(string sql, string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        var cmd = new NpgsqlCommand(sql, connection);
        cmd.Parameters.AddWithValue(scope);
        cmd.Parameters.AddWithValue(source);
        return cmd;
    }

    private T Run<T>(Func<T> action)
    {
        if (failed) throw new IOException("来源预算会话已失效。");
        try { return action(); }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or InvalidOperationException
                                      or IOException or InvalidDataException)
        {
            // 断线或提交结果不明后，不得绕过写入锁重连，也不得向调用方回传含提供方细节的错误。
            failed = true;
            if (error is PostgresException { SqlState: "42501" or "28P01" or "28000" })
                throw new UnauthorizedAccessException("来源预算数据库访问被拒绝。");
            if (error is InvalidDataException or PostgresException { SqlState: "42P01" or "42703" or "3F000" or "23514" })
                throw new InvalidDataException("来源预算模式或数据无效。");
            throw new IOException("来源预算数据库不可用。");
        }
    }

    public void Dispose()
    {
        failed = true;
        connection.Dispose();
    }
}
