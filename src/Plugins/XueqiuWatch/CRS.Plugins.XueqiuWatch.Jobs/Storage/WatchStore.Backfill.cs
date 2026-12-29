using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed record AuthorBackfill(DateTimeOffset? WindowEnd, int Page, string[] Anchors, bool Discovered = false);

internal sealed partial class WatchStore
{
    private void InitializeBackfill()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            CREATE TABLE author_backfill(account TEXT PRIMARY KEY REFERENCES authors(account),
                window_end INTEGER, page INTEGER NOT NULL DEFAULT 0, anchors TEXT NOT NULL DEFAULT '',
                discovered INTEGER NOT NULL DEFAULT 0);
            PRAGMA user_version=15;
            """, transaction);
        transaction.Commit();
    }

    private void EnqueueBackfill(Author author, DbTransaction transaction) =>
        Execute("INSERT INTO author_backfill(account,window_end) VALUES($a,$end)", transaction,
            ("$a", author.Account), ("$end", author.Active ? (object)WatchProtocol.BeijingNow.ToUnixTimeSeconds() : DBNull.Value));

    internal AuthorBackfill? PendingBackfill(string account)
    {
        using var command = Command("""
            SELECT window_end,page,anchors FROM author_backfill WHERE account=$a AND discovered=0
            """, null, ("$a", account));
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.IsDBNull(0) ? null : BeijingTime(row.GetInt64(0)), row.GetInt32(1),
            row.GetString(2).Split(',', StringSplitOptions.RemoveEmptyEntries)) : null;
    }

    private void SaveBackfill(string account, AuthorBackfill progress, DbTransaction transaction) =>
        Execute("""
            UPDATE author_backfill SET window_end=$end,page=$page,anchors=$anchors,discovered=$finished WHERE account=$a
            """, transaction, ("$a", account), ("$end", progress.WindowEnd!.Value.ToUnixTimeSeconds()),
            ("$page", progress.Page), ("$anchors", string.Join(',', progress.Anchors)), ("$finished", progress.Discovered ? 1 : 0));

    private static readonly string UncheckedBackfillBody = """
         f.window_end IS NOT NULL AND p.timeline_published >= f.window_end - $historySeconds
         AND p.timeline_published <= f.window_end
         AND (s.checked IS NULL OR s.state='RateLimited')
         AND NOT EXISTS(SELECT 1 FROM post_bodies b WHERE b.account=p.account AND b.url=p.url)
        """;

    // 历史分页按自己的上次尝试时间轮转。最新动态的成功时间、增量锚点和频率独立维护。
    internal string[] DueHistory(DateTimeOffset before, int limit)
    {
        using var command = Command("""
            SELECT f.account FROM author_backfill f
            JOIN authors a ON a.account=f.account
            JOIN author_timeline t ON t.account=f.account
            LEFT JOIN backfill_attempt h ON h.account=f.account
            WHERE f.discovered=0 AND t.completed IS NOT NULL AND t.state='Read'
                AND json_extract(a.body,'$.active')=1 AND COALESCE(json_extract(a.body,'$.archived'),0)=0
                AND COALESCE(h.observed,0)<=$before
            ORDER BY CASE json_extract(a.body,'$.priority') WHEN 1 THEN 0 WHEN 0 THEN 1 WHEN 2 THEN 3 ELSE 2 END,
                COALESCE(h.observed,0),f.window_end,f.account LIMIT $limit
            """, null, ("$before", before.ToUnixTimeSeconds()), ("$limit", limit));
        using var rows = command.ExecuteReader();
        var accounts = new List<string>();
        while (rows.Read()) accounts.Add(rows.GetString(0));
        return accounts.ToArray();
    }

    internal HashSet<string> PendingBackfillAccounts(string[]? accounts = null)
    {
        var args = accounts?.Select((account, i) => ("$a" + i, (object)account)).ToArray() ?? [];
        var historySeconds = checked(ReadCollectionFrequency().NewAuthorHistoryDays * 24 * 60 * 60);
        var parameters = args.Append(("$historySeconds", (object)historySeconds)).ToArray();
        var scope = accounts is null ? "1=1" : $"f.account IN ({string.Join(',', args.Select(a => a.Item1))})";
        using var command = Command($"""
            SELECT f.account FROM author_backfill f WHERE {scope} AND (f.discovered=0 OR EXISTS(
                SELECT 1 FROM post_leads p LEFT JOIN original_page_checks s ON p.account=s.account AND p.url=s.url
                WHERE p.account=f.account AND
            """ + " " + UncheckedBackfillBody + "))", null, parameters);
        using var rows = command.ExecuteReader();
        var result = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read()) result.Add(rows.GetString(0));
        return result;
    }

    internal int PendingBackfillCount()
    {
        var accounts = PendingBackfillAccounts();
        return LeadAuthors().Count(author => accounts.Contains(author.Account));
    }
}
