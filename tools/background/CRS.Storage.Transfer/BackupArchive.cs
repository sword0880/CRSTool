using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace CRS.Storage.Transfer;

/// <summary>归档文件只保存加密的 PostgreSQL 二进制流。调用方另存可信回执及独立的备份密钥。</summary>
public sealed record BackupReceipt(Guid SourceBinding, string Scope, string Sha256);

internal sealed class BackupArchive : IDisposable
{
    private readonly SqliteConnection db;
    private readonly FileStream? lease;

    internal BackupArchive(string path, byte[] key, BackupReceipt? expected)
    {
        if (key is not { Length: 32 }) throw new ArgumentException("备份密钥长度错误。");
        SQLitePCL.Batteries_V2.Init();
        try
        {
            if (expected != null)
            {
                lease = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (Convert.ToHexString(SHA256.HashData(lease)) != expected.Sha256)
                    throw new InvalidDataException("备份文件与可信回执不符。");
            }
            db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = expected == null ? path : new Uri(path).AbsoluteUri + "?immutable=1",
                Mode = expected == null ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
                Password = Convert.ToHexString(key), Pooling = false
            }.ToString());
            db.Open();
            if (Query("PRAGMA cipher_version") is not string { Length: > 0 })
                throw new InvalidDataException("备份必须使用 SQLCipher。");
            if (expected == null)
            {
                Query("""
                    PRAGMA journal_mode=DELETE;
                    PRAGMA synchronous=FULL;
                    CREATE TABLE header(format INTEGER, major INTEGER, binding TEXT, scope TEXT);
                    CREATE TABLE blocks(name TEXT, part INTEGER, payload BLOB, PRIMARY KEY(name,part));
                    CREATE TABLE manifest(name TEXT PRIMARY KEY, digest BLOB, next_id INTEGER);
                    """);
            }
            else if (Query("PRAGMA quick_check") is not "ok" ||
                Query("SELECT count(*) FROM header WHERE format=1 AND binding=$p0 AND scope=$p1",
                    expected.SourceBinding.ToString("N"), expected.Scope) is not 1L)
                throw new InvalidDataException("归档格式、来源绑定或作用域不匹配。");
        }
        catch { Dispose(); throw; }
    }

    internal SqliteTransaction Begin() => db.BeginTransaction();

    private SqliteCommand Command(string sql, params object[] args)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < args.Length; ++i) command.Parameters.AddWithValue("$p" + i, args[i]);
        return command;
    }

    internal object? Query(string sql, params object[] args)
    {
        using var command = Command(sql, args);
        return command.ExecuteScalar();
    }

    internal void CopyTo(string name, Stream destination, CancellationToken token)
    {
        using var cmd = Command("SELECT part,payload FROM blocks WHERE name=$p0 ORDER BY part", name);
        using var rows = cmd.ExecuteReader();
        var expected = 0;
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if (rows.GetInt64(0) != expected++) throw new InvalidDataException("归档分块顺序错误。");
            destination.Write((byte[])rows[1]);
        }
        if (expected == 0) throw new InvalidDataException("归档缺少数据流。");
    }

    public void Dispose()
    {
        try { db?.Dispose(); }
        finally { lease?.Dispose(); }
    }
}
