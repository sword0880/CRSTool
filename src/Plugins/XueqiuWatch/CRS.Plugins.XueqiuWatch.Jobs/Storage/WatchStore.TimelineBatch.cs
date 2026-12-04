using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed record TimelineBatch(string[] PendingAccounts, DateTimeOffset? ResumeAt);

internal sealed partial class WatchStore
{
    private void InitializeTimelineBatch()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            CREATE TABLE timeline_batch(id INTEGER PRIMARY KEY CHECK(id=1), accounts TEXT NOT NULL, resume INTEGER);
            PRAGMA user_version=22;
            """, transaction);
        transaction.Commit();
    }

    internal TimelineBatch? ReadTimelineBatch()
    {
        using var command = Command("SELECT accounts,resume FROM timeline_batch WHERE id=1", null);
        using var row = command.ExecuteReader();
        return row.Read() ? new(WatchProtocol.Decode<string[]>(row.GetString(0)), row.IsDBNull(1) ? null : BeijingTime(row.GetInt64(1))) : null;
    }

    internal void SaveTimelineBatch(Queue<string> pending, DateTimeOffset? resume = null)
    {
        if (pending.Count == 0)
        {
            Execute("DELETE FROM timeline_batch WHERE id=1", null);
            return;
        }
        Execute("""
            INSERT INTO timeline_batch(id,accounts,resume) VALUES(1,$accounts,$resume)
            ON CONFLICT(id) DO UPDATE SET accounts=excluded.accounts,resume=excluded.resume
            """, null, ("$accounts", WatchProtocol.Encode(pending.ToArray())),
            ("$resume", (object?)resume?.ToUnixTimeSeconds() ?? DBNull.Value));
    }
}
