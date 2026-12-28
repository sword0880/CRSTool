using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRS.Application.Abstractions;
using Dapper;

namespace CRS.Infrastructure;

/// <summary>工作区绑定解锁代次和数据源。插件只能取得自己的偏好接口，禁止跨域和传入 SQL。</summary>
public sealed class WorkspaceStore
{
    private readonly VaultSession session;
    private readonly WorkspaceDatabase database;
    internal WorkspaceStore(VaultSession session, WorkspaceDatabase database)
    {
        WorkspaceConnections.Validate(database);
        this.session = session;
        this.database = database;
    }

    public IAiChatHistory ChatHistory => database.Provider == "SQLite"
        ? new AiChatHistoryStore(session) : new WorkspaceChatHistory(this);

    public IWorkspacePreferences Plugin(string pluginId)
    {
        if (!Valid(pluginId)) throw new ArgumentException("插件标识无效。");
        return new Preferences(this, "plugin." + pluginId);
    }

    private static bool Valid(string input) => input is { Length: > 0 and <= 128 }
        && input.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private sealed class Preferences(WorkspaceStore store, string scope) : IWorkspacePreferences
    {
        public Task<string?> ReadAsync(string key, CancellationToken token) =>
            store.Run(scope, tx => tx.Get<string>(key).Value, token, whenUninitialized: () => null);

        public Task WriteAsync(string key, string value, CancellationToken token) =>
            store.Run(scope, tx =>
            {
                if (value.Length > 8192) throw new CrsException("插件设置超出长度限制。");
                return tx.Put(key, tx.Get<string>(key).Revision, value);
            }, token);
    }

    internal Task<T> Run<T>(string area, Func<Records,T> action, CancellationToken token, Func<T>? whenUninitialized = null) => Task.Run(() =>
    {
        using var lease = session.Enter();
        token.ThrowIfCancellationRequested();
        var raw = session.CopyKey();
        var key = new byte[32];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, raw, key, default,
                Encoding.UTF8.GetBytes("CRS.Workspace.v1/" + area));
            var scope = Convert.ToHexString(HMACSHA256.HashData(key, "scope"u8));
            using var c = WorkspaceConnections.Open(database, session);
            using var tx = c.BeginTransaction(database.Provider == "SQLite"
                ? System.Data.IsolationLevel.Serializable : System.Data.IsolationLevel.RepeatableRead);
            // 旧保险库只打开设置时不新增表。首次明确保存偏好时才在写事务里建表。
            if (whenUninitialized != null && !WorkspaceConnections.HasSchema(c, tx))
                return whenUninitialized();
            WorkspaceConnections.EnsureSchema(c, tx);
            using var cipher = new AesGcm(key, 16);
            var result = action(new Records(c, tx, scope, cipher, token));
            if (database.Provider == "SQLite" && c.ExecuteScalar<long>("PRAGMA page_count",transaction:tx) *
                c.ExecuteScalar<long>("PRAGMA page_size",transaction:tx) > ChunkedVaultBackup.MaxDatabaseBytes)
                throw new CrsException("保险库超过备份容量上限。");
            token.ThrowIfCancellationRequested();
            session.Lifetime.ThrowIfCancellationRequested();
            tx.Commit();
            return result;
        }
        catch (Exception e) when (e is DbException or TimeoutException or IOException or CryptographicException or JsonException)
        { throw new CrsException("工作区读写失败，请检查数据库连接、权限和记录完整性。"); }
        finally { CryptographicOperations.ZeroMemory(raw); CryptographicOperations.ZeroMemory(key); }
    }, token);

    internal sealed class Records(DbConnection c, DbTransaction tx, string scope, AesGcm cipher, CancellationToken token)
    {
        private const int MaxBytes = 4 * 1024 * 1024;
        private static byte[] Context(string item, long revision) =>
            Encoding.UTF8.GetBytes(FormattableString.Invariant($"CRS.Workspace.v1|{item}|{revision}"));

        internal IEnumerable<string> Keys() => c.Query<string>(
            "SELECT item FROM crs_workspace WHERE scope=@scope ORDER BY item", new { scope }, tx);

        internal (long Revision, T? Value) Get<T>(string item) where T : class
        {
            token.ThrowIfCancellationRequested();
            if (!Valid(item)) throw new CrsException("记录标识无效。");
            var row = c.QuerySingleOrDefault<(long Revision, byte[] Body)>("""
                SELECT revision, CASE WHEN length(body) BETWEEN 28 AND @limit THEN body ELSE NULL END
                FROM crs_workspace WHERE scope=@scope AND item=@item
                """, new { scope, item, limit = MaxBytes + 28 }, tx);
            if (row == default) return (0, null);
            if (row.Body is null || row.Revision < 1) throw new CrsException("工作区记录损坏。");
            var plain = new byte[row.Body.Length - 28];
            try
            {
                cipher.Decrypt(row.Body.AsSpan(0,12), row.Body.AsSpan(28), row.Body.AsSpan(12,16),
                    plain, Context(item, row.Revision));
                return (row.Revision, JsonSerializer.Deserialize<T>(plain) ?? throw new JsonException());
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }

        internal long Put<T>(string item, long revision, T value)
        {
            token.ThrowIfCancellationRequested();
            if (!Valid(item)) throw new CrsException("记录标识无效。");
            var next = checked(revision + 1);
            var plain = JsonSerializer.SerializeToUtf8Bytes(value);
            byte[] body;
            try
            {
                if (plain.Length > MaxBytes) throw new CrsException("工作区单条记录过大。");
                body = new byte[plain.Length + 28];
                RandomNumberGenerator.Fill(body.AsSpan(0,12));
                cipher.Encrypt(body.AsSpan(0,12), plain, body.AsSpan(28), body.AsSpan(12,16), Context(item, next));
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
            var sql = revision == 0
                ? "INSERT INTO crs_workspace(scope,item,revision,body) VALUES(@scope,@item,@next,@body) ON CONFLICT(scope,item) DO NOTHING"
                : "UPDATE crs_workspace SET revision=@next,body=@body WHERE scope=@scope AND item=@item AND revision=@revision";
            if (c.Execute(sql, new { scope, item, revision, next, body }, tx) != 1)
                throw new CrsException("记录已被修改，请重新打开。");
            return next;
        }

        internal void Delete(string item, long revision)
        {
            if (c.Execute("DELETE FROM crs_workspace WHERE scope=@scope AND item=@item AND revision=@revision",
                new { scope, item, revision }, tx) != 1) throw new CrsException("记录已被修改，请重新打开。");
        }
    }
}

public sealed partial class LocalStore
{
    public WorkspaceStore OpenWorkspace(WorkspaceDatabase database) => new(session, database);
}
