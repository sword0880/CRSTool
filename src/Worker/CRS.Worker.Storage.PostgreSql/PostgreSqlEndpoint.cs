using CRS.Worker.Service;
using Npgsql;

namespace CRS.Worker.Storage.PostgreSql;

/// <summary>运行时仅接受结构化地址及身份。凭据由运行账户提供，禁止在配置中拼接连接选项。</summary>
public sealed record PostgreSqlEndpoint(string Host, int Port, string Database, string Username, string Scope, Guid Binding)
{
    public (ITaskRepositorySession Tasks, ISourceBudgetStore Budgets) Open(
        Action beforeRecovery, Action<string>? stage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(Host) || Uri.CheckHostName(Host) == UriHostNameType.Unknown ||
            Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(Database) || string.IsNullOrWhiteSpace(Username) ||
            string.IsNullOrWhiteSpace(Scope) || Binding == Guid.Empty)
            throw new InvalidDataException("外部仓储地址或迁移绑定不完整。");
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = Host, Port = Port, Database = Database, Username = Username,
            SslMode = Host is "127.0.0.1" or "::1" ? SslMode.Disable : SslMode.VerifyFull
        }.ConnectionString;
        // 先占用预算，任务锁和迁移身份均确认后才允许恢复任务。
        var budgets = new PostgreSqlBudgetStore(connection, Scope);
        ITaskRepositorySession? tasks = null;
        try
        {
            token.ThrowIfCancellationRequested();
            tasks = new PostgreSqlTaskRepository(connection, stage, pg =>
            {
                using var command = new NpgsqlCommand("""
                    SELECT 1 FROM crs_tasks.storage_binding WHERE singleton AND binding=$1 AND scope=$2
                    """, pg);
                command.Parameters.AddWithValue(Binding);
                command.Parameters.AddWithValue(Scope);
                if (command.ExecuteScalar() is not 1) throw new InvalidDataException("任务库未完成对账或作用域不匹配。");
                token.ThrowIfCancellationRequested();
                beforeRecovery();
            });
            stage?.Invoke("ExternalStorageReady");
            token.ThrowIfCancellationRequested();
            return (tasks, budgets);
        }
        catch
        {
            try { tasks?.Dispose(); }
            finally { budgets.Dispose(); }
            throw;
        }
    }
}
