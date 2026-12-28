using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace CRS.Storage;

/// <summary>仅用于 Worker 的 SQLCipher 4 默认格式。每次连接独立派生，不缓存口令和页密钥。</summary>
internal static class WorkerCipherConnection
{
    internal static SqliteConnection Open(string path, byte[] key, bool existingOnly)
    {
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false,
            Mode = existingOnly ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate
        };
        // 只有独占创建成功的全新路径才允许指定随机盐，已有空文件仍走原生恢复路径。
        var windows = OperatingSystem.IsWindows() && key.Length == 32;
        var create = windows && !existingOnly && !File.Exists(path);
        using var file = !windows ? null : create
            ? new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite, 1)
            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
        var derive = create || file is { Length: >= 16 };
        if (!derive) options.Password = Convert.ToHexString(key);
        else options.Mode = SqliteOpenMode.ReadWrite;
        var db = new SqliteConnection(options.ToString());
        try
        {
            db.Open();
            if (derive)
            {
                ApplyKey(db, file!, key, create);
                // sqlite3_key 成功只代表设置成功，实际解密失败时不能交付连接。
                using var read = db.CreateCommand();
                read.CommandText = "SELECT count(*) FROM sqlite_master";
                read.ExecuteScalar();
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static void ApplyKey(SqliteConnection db, Stream file, ReadOnlySpan<byte> key, bool create)
    {
        Span<byte> salt = stackalloc byte[16];
        if (create) RandomNumberGenerator.Fill(salt);
        else file.ReadExactly(salt);
        Span<byte> password = stackalloc byte[64];
        Span<byte> derived = stackalloc byte[32];
        Span<byte> literal = stackalloc byte[create ? 99 : 67];
        try
        {
            // 与历史 Password=Convert.ToHexString(key) 的 UTF-8 字节、盐、轮数及输出长度完全一致。
            if (!Convert.TryToHexString(key, password, out _)) throw new InvalidOperationException();
            Rfc2898DeriveBytes.Pbkdf2(password, salt, derived, 256_000, HashAlgorithmName.SHA512);
            literal[0] = (byte)'x';
            literal[1] = literal[^1] = 0x27;
            if (!Convert.TryToHexString(derived, literal[2..66], out _)) throw new InvalidOperationException();
            // 新库使用 SQLCipher 的密钥和显式盐格式。后续连接仍可用旧版口令直接打开。
            if (create && !Convert.TryToHexString(salt, literal[66..^1], out _)) throw new InvalidOperationException();
            SqliteException.ThrowExceptionForRC(SQLitePCL.raw.sqlite3_key(db.Handle!, literal), db.Handle);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(password);
            CryptographicOperations.ZeroMemory(derived);
            CryptographicOperations.ZeroMemory(literal);
        }
    }
}
