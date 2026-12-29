using Dapper;
using System.Text.Json;

namespace CRS.Infrastructure;

internal sealed partial class SqlCipherVaultBackend
{
    private static AccountPreferences ReadPreferences(System.Data.IDbConnection c,System.Data.IDbTransaction? tx=null)
    {
        if (c.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='investment_options'",transaction:tx)==0)
            return new();
        var json=c.ExecuteScalar<string?>("SELECT payload FROM investment_options WHERE id=1",transaction:tx);
        return json==null ? new() : JsonSerializer.Deserialize<AccountPreferences>(json) ?? throw new InvalidDataException();
    }

    private static void WritePreferences(System.Data.IDbConnection c,System.Data.IDbTransaction tx,AccountPreferences options)
    {
        c.Execute("CREATE TABLE IF NOT EXISTS investment_options(id INTEGER PRIMARY KEY CHECK(id=1),payload TEXT NOT NULL)",transaction:tx);
        c.Execute("INSERT INTO investment_options VALUES(1,@json) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload",
            new { json=JsonSerializer.Serialize(options) },tx);
    }

    public Task<AccountPreferences> ReadAccountPreferencesAsync(CancellationToken token) => PreferencesAsync(null,token);
    public Task SaveAccountPreferencesAsync(AccountPreferences settings,CancellationToken token) => PreferencesAsync(settings,token);

    private Task<AccountPreferences> PreferencesAsync(AccountPreferences? settings,CancellationToken token)
    {
        VaultSession expected;
        lock (gate) expected=Required();
        return Task.Run(() =>
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(session,expected)) throw new OperationCanceledException();
                using var c=expected.Open();
                if (settings==null) return ReadPreferences(c);
                using var tx=c.BeginTransaction();
                WritePreferences(c,tx,settings);
                token.ThrowIfCancellationRequested();
                tx.Commit();
                return settings;
            }
        },token);
    }

    public Task<AccountSnapshot[]> ReadAccountsAsync(CancellationToken token)
    {
        VaultSession expected;
        lock (gate) expected = Required();
        return Task.Run(() =>
        {
            string[] rows;
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(session,expected)) throw new OperationCanceledException();
                using var c = expected.Open();
                if (c.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='investment_snapshot_v1'")==0)
                    return System.Array.Empty<AccountSnapshot>();
                rows = c.Query<string>("SELECT payload FROM investment_snapshot_v1 ORDER BY account_key").ToArray();
            }
            return rows.Select(row => {
                token.ThrowIfCancellationRequested();
                return JsonSerializer.Deserialize<AccountSnapshot>(row) ?? throw new InvalidDataException();
            }).ToArray();
        },token);
    }

    public Task StoreAccountAsync(string key, AccountSnapshot? snapshot, CancellationToken token)
    {
        VaultSession expected;
        lock (gate) expected = Required();
        return Task.Run(() =>
        {
            if (snapshot != null && snapshot.Key != key)
                throw new CrsException("账户快照过大或账户不匹配。");
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(session,expected)) throw new OperationCanceledException();
                using var c = expected.Open();
                using var tx = c.BeginTransaction();
                c.Execute("""
                    CREATE TABLE IF NOT EXISTS investment_snapshot_v1(
                        account_key TEXT PRIMARY KEY,as_of INTEGER NOT NULL,payload TEXT NOT NULL)
                    """,transaction:tx);
                if (snapshot == null)
                {
                    c.Execute("DELETE FROM investment_snapshot_v1 WHERE account_key=@key",new { key },tx);
                    var settings = ReadPreferences(c,tx);
                    WritePreferences(c,tx,settings.WithoutAccount(key));
                }
                else
                {
                    var stored=c.ExecuteScalar<string?>("SELECT payload FROM investment_snapshot_v1 WHERE account_key=@key",new{key},tx);
                    var previous=stored==null ? null : JsonSerializer.Deserialize<AccountSnapshot>(stored) ?? throw new InvalidDataException();
                    var merged=AccountHistory.Merge(previous,snapshot,token);
                    var payload=JsonSerializer.Serialize(merged);
                    if (payload.Length>32*1024*1024) throw new CrsException("合并后的账户历史超过容量限制，原有数据已保留。");
                    c.Execute("""
                        INSERT INTO investment_snapshot_v1 VALUES(@key,@day,@payload)
                        ON CONFLICT(account_key) DO UPDATE SET as_of=excluded.as_of,payload=excluded.payload
                        """,new { key, day=merged.To.DayNumber, payload },tx);
                }
                VaultAuthenticationStore.Event(c,tx,envelope!,snapshot == null ? "AccountRemoved" : "AccountUpdated","Success",Now());
                token.ThrowIfCancellationRequested();
                tx.Commit();
            }
        },token);
    }
}
