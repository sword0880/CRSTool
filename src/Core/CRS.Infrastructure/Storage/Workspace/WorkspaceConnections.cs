using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using CRS.Application.Abstractions;
using Dapper;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace CRS.Infrastructure;

/// <summary>桌面隔离试用只允许本机回环。按目标绑定凭据，不接受连接串或环境密码。</summary>
internal static class WorkspaceConnections
{
    internal static void Validate(WorkspaceDatabase db)
    {
        if (db is { Provider: "SQLite" }) return;
        static bool Name(string? text) => text is { Length: > 0 and <= 63 }
            && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
        if (db is not { Provider: "PostgreSQL", Host: "127.0.0.1" or "::1", Port: >= 1 and <= 65535 }
            || !Name(db.Database) || !Name(db.Username))
            throw new CrsException("请选择 SQLite 或本机 PostgreSQL，检查端口、库名和用户名。仅支持 127.0.0.1 或 ::1。");
    }

    private static byte[] Entropy(WorkspaceDatabase db) =>
        Encoding.UTF8.GetBytes($"CRS.Workspace.v1|{db.Host}|{db.Port}|{db.Database}|{db.Username}");

    internal static WorkspaceDatabase Bind(WorkspaceDatabase db, string password)
    {
        Validate(db);
        if (db.Provider == "SQLite") return new();
        if (password.Length == 0) return db;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            var wrapped = ProtectedData.Protect(bytes, Entropy(db), DataProtectionScope.CurrentUser);
            return db with { ProtectedCredential = Convert.ToBase64String(wrapped) };
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static DbConnection Open(WorkspaceDatabase db, VaultSession? session)
    {
        Validate(db);
        if (db.Provider == "SQLite")
        {
            if (session is not null) return session.Open();
            var memory = new SqliteConnection("Data Source=:memory:");
            memory.Open();
            return memory;
        }
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(db.ProtectedCredential),
                Entropy(db), DataProtectionScope.CurrentUser);
            try
            {
                if (bytes.Length == 0) throw new CryptographicException();
                var cfg = new NpgsqlConnectionStringBuilder
                {
                    Host = db.Host, Port = db.Port, Database = db.Database, Username = db.Username,
                    Password = Encoding.UTF8.GetString(bytes), Pooling = false, Timeout = 5,
                    CommandTimeout = 15, SslMode = SslMode.Disable, SearchPath = "public",
                    Options = "-c statement_timeout=15000 -c lock_timeout=3000",
                    RequireAuth = "ScramSHA256"
                };
                var connection = new NpgsqlConnection(cfg.ConnectionString);
                try { connection.Open(); return connection; }
                catch { connection.Dispose(); throw; }
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException)
        { throw new CrsException("请为此连接重新填写数据库密码。"); }
        catch (Exception e) when (e is DbException or TimeoutException or IOException)
        { throw new CrsException("数据库连接失败，请检查本机服务、SCRAM 认证和访问权限。"); }
    }

    internal static void Probe(WorkspaceDatabase db, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var connection = Open(db, null);
            using var tx = connection.BeginTransaction();
            EnsureSchema(connection, tx);
            const string sql = "INSERT INTO crs_workspace(scope, item, revision, body) VALUES(@scope,'test',1,@body)";
            var scope = Guid.NewGuid().ToString("N");
            connection.Execute(sql, new { scope, body = new byte[] { 1 } }, tx);
            if (connection.ExecuteScalar<int>("SELECT COUNT(*) FROM crs_workspace WHERE scope=@scope", new { scope }, tx) != 1
                || connection.Execute("UPDATE crs_workspace SET revision=2 WHERE scope=@scope", new { scope }, tx) != 1
                || connection.Execute("DELETE FROM crs_workspace WHERE scope=@scope", new { scope }, tx) != 1)
                throw new CrsException("测试记录读写失败。");
            token.ThrowIfCancellationRequested();
            tx.Rollback();
        }
        catch (DbException) { throw new CrsException("数据库测试失败，请检查表结构及建表、读写权限。"); }
    }

    internal static bool HasSchema(DbConnection c, DbTransaction tx) => c is NpgsqlConnection
        ? c.ExecuteScalar<bool>("SELECT to_regclass('public.crs_workspace_version') IS NOT NULL", transaction: tx)
        : c.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='crs_workspace_version'", transaction: tx) == 1;

    internal static void EnsureSchema(DbConnection c, DbTransaction tx)
    {
        // 方言只影响二进制列和建表锁。版本不兼容时拒绝使用，禁止重建或清空。
        var postgres = c is NpgsqlConnection;
        if (!HasSchema(c, tx))
        {
            if (postgres)
            {
                c.Execute("SELECT pg_advisory_xact_lock(1760152093)", transaction: tx);
                if (HasSchema(c, tx)) { CheckVersion(c, tx); return; }
            }
            var binary = postgres ? "BYTEA" : "BLOB";
            c.Execute($"""
                CREATE TABLE crs_workspace_version(singleton INTEGER PRIMARY KEY CHECK(singleton=1),version INTEGER NOT NULL);
                INSERT INTO crs_workspace_version(singleton,version) VALUES(1,1);
                CREATE TABLE crs_workspace(scope TEXT NOT NULL,item TEXT NOT NULL,
                    revision BIGINT NOT NULL CHECK(revision>0),body {binary} NOT NULL,PRIMARY KEY(scope,item));
                """, transaction: tx);
        }
        CheckVersion(c, tx);
    }

    private static void CheckVersion(DbConnection c, DbTransaction tx)
    {
        if (c.ExecuteScalar<int>("SELECT version FROM crs_workspace_version WHERE singleton=1", transaction: tx) != 1)
            throw new CrsException("工作区数据库版本不兼容，原数据未修改。");
    }
}
