using Dapper;
using System.Text.Json;

namespace CRS.Infrastructure;

internal sealed partial class SqlCipherVaultBackend
{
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
            var payload = snapshot == null ? null : JsonSerializer.Serialize(snapshot);
            if (payload?.Length > 32*1024*1024 || snapshot != null && snapshot.Key != key)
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
                    c.Execute("DELETE FROM investment_snapshot_v1 WHERE account_key=@key",new { key },tx);
                else if (c.Execute("""
                    INSERT INTO investment_snapshot_v1 VALUES(@key,@day,@payload)
                    ON CONFLICT(account_key) DO UPDATE SET as_of=excluded.as_of,payload=excluded.payload
                    WHERE excluded.as_of >= investment_snapshot_v1.as_of
                    """,new { key, day=snapshot.To.DayNumber, payload },tx) != 1)
                    throw new CrsException("该报表早于已保存的快照，已保留较新数据。");
                VaultAuthenticationStore.Event(c,tx,envelope!,snapshot == null ? "AccountRemoved" : "AccountUpdated","Success",Now());
                token.ThrowIfCancellationRequested();
                tx.Commit();
            }
        },token);
    }
}
