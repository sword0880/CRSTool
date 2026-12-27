using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace CRS.Storage.Transfer;

// 只读离线副本。禁止走会建表、恢复 Running 状态或切换日志模式的运行时入口。
internal sealed class Snapshot : IDisposable
{
    private readonly FileStream lease;
    internal SqliteConnection Db { get; }

    internal Snapshot(string directory, byte[] masterKey, bool budget)
    {
        var path = Path.Combine(Path.GetFullPath(directory), budget ? "source-budgets.db" : "scheduler-config.db");
        for (var parent = Directory.GetParent(path); parent != null; parent = parent.Parent)
            if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("离线目录不能经过链接。");
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("拒绝快照链接。");

        lease = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (lease.Length == 0 || new[] { "-wal", "-shm", "-journal" }.Any(s => Path.Exists(path + s)))
                throw new InvalidDataException("需要关闭连接并完成日志合并的离线快照。");

            var key = budget ? HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32,
                info: "CRS.Worker.SourceBudget/v1"u8.ToArray()) : masterKey;
            try
            {
                Db = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = new Uri(path).AbsoluteUri + "?immutable=1", Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false, Password = Convert.ToHexString(key)
                }.ToString());
            }
            finally { if (budget) CryptographicOperations.ZeroMemory(key); }
            Db.Open();
            if (Scalar("PRAGMA cipher_version") is not string { Length: > 0 } ||
                Scalar("PRAGMA user_version") is not long version || version != (budget ? 1 : 3) ||
                (!budget && Scalar("PRAGMA application_id") is not 1129468738L) ||
                Scalar("PRAGMA quick_check") is not "ok" || Scalar("PRAGMA foreign_key_check") != null)
                throw new InvalidDataException("快照格式或完整性验证失败。");
            if (!budget && (Scalar("SELECT 1 FROM execution WHERE result='Running' LIMIT 1") != null ||
                Scalar("SELECT 1 FROM command_request WHERE state='Running' LIMIT 1") != null))
                throw new InvalidDataException("存在未完成的执行，请在原系统完成恢复后重新制作快照。");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private object? Scalar(string sql)
    {
        using var command = Db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        Db?.Dispose();
        lease.Dispose();
    }
}
