using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed record TimelineScan(string State, DateTimeOffset Started, TimelinePost[] Posts, int Pages,
    TimeSpan? RetryAfter = null, int? HttpStatus = null, AuthorBackfill? Backfill = null,
    XueqiuApiFailure? Failure = null, int? FailedPage = null, TimelineContinuation? Continuation = null,
    bool RestartFromFirstPage = false);

internal sealed record TimelineContinuation(DateTimeOffset Started, int Page, string[] Anchors);

internal sealed partial class WatchStore
{
    private void InitializeTimelines()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            ALTER TABLE post_leads ADD COLUMN timeline_published INTEGER;
            CREATE TABLE author_timeline(account TEXT PRIMARY KEY REFERENCES authors(account), state TEXT NOT NULL,
                observed INTEGER NOT NULL, matches INTEGER NOT NULL, pages INTEGER NOT NULL,
                completed INTEGER, retry INTEGER, http_status INTEGER);
            PRAGMA user_version=14;
            """, transaction);
        transaction.Commit();
    }

    internal Dictionary<string, DateTimeOffset> TimelineAttempts()
    {
        using var command = Command("SELECT account,observed FROM author_timeline", null);
        using var rows = command.ExecuteReader();
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        while (rows.Read()) result.Add(rows.GetString(0), BeijingTime(rows.GetInt64(1)));
        return result;
    }

    internal (Author Author, DateTimeOffset? LastComplete, AuthorBackfill? Backfill)[] TimelineSources()
    {
        using var command = Command("""
            SELECT a.body,t.completed,f.account,f.window_end,f.page,f.anchors FROM authors a
            LEFT JOIN author_timeline t ON t.account=a.account
            LEFT JOIN author_backfill f ON f.account=a.account AND f.discovered=0
            WHERE json_extract(a.body,'$.active')=1 AND COALESCE(json_extract(a.body,'$.archived'),0)=0 ORDER BY a.rowid
            """, null);
        using var rows = command.ExecuteReader();
        var result = new List<(Author, DateTimeOffset?, AuthorBackfill?)>();
        while (rows.Read()) result.Add((WatchProtocol.Decode<Author>(rows.GetString(0)),
            rows.IsDBNull(1) ? null : BeijingTime(rows.GetInt64(1)), rows.IsDBNull(2) ? null :
                new AuthorBackfill(rows.IsDBNull(3) ? null : BeijingTime(rows.GetInt64(3)), rows.GetInt32(4), rows.GetString(5).Split(',', StringSplitOptions.RemoveEmptyEntries))));
        return result.ToArray();
    }

    internal DateTimeOffset? TimelineCompleted(string account) =>
        Scalar("SELECT completed FROM author_timeline WHERE account=$account", null, ("$account", account)) is long value
            ? BeijingTime(value) : null;

    private void InitializeTimelineContinuation()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            ALTER TABLE author_timeline ADD COLUMN continuation TEXT;
            PRAGMA user_version=24;
            """, transaction);
        transaction.Commit();
    }

    internal TimelineContinuation? ReadTimelineContinuation(string account) =>
        Scalar("SELECT continuation FROM author_timeline WHERE account=$account", null, ("$account", account)) is string value
            ? WatchProtocol.Decode<TimelineContinuation>(value) : null;

    private void InitializeTimelineSuccessTime()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            ALTER TABLE author_timeline ADD COLUMN succeeded INTEGER;
            UPDATE author_timeline SET succeeded=CASE WHEN state='Read' THEN observed ELSE completed END;
            CREATE TABLE api_login_status(endpoint INTEGER PRIMARY KEY, observed INTEGER NOT NULL, http_status INTEGER NOT NULL);
            INSERT INTO api_login_status
                SELECT 1,observed,COALESCE(http_status,200) FROM author_timeline
                WHERE state='Read' OR http_status IS NOT NULL ORDER BY observed DESC,rowid DESC LIMIT 1;
            INSERT INTO api_login_status
                SELECT 2,checked,COALESCE(http_status,200) FROM original_page_checks
                WHERE state='FullText' OR http_status IS NOT NULL ORDER BY checked DESC,rowid DESC LIMIT 1;
            PRAGMA user_version=25;
            """, transaction);
        transaction.Commit();
    }

    internal int SaveTimeline(string account, TimelineScan scan, CancellationToken token, bool historyOnly = false)
    {
        token.ThrowIfCancellationRequested();
        if (!IsActiveAuthor(account)) return 0;
        var observed = WatchProtocol.BeijingNow;
        using var transaction = db.BeginTransaction();
        var added = 0;
        foreach (var post in scan.Posts)
        {
            token.ThrowIfCancellationRequested();
            var url = WatchInput.SourceLink($"https://xueqiu.com/{account}/{post.Id}");
            if (SaveLead(new(account, url, observed, post.Title, post.Summary, post.Content, post.Published), transaction))
                added++;
        }
        var delay = scan.RetryAfter ?? (scan.HttpStatus == 567 ? TimeSpan.FromHours(6) : (TimeSpan?)null);
        if (scan.Backfill is { } backfill) SaveBackfill(account, backfill, transaction);
        if (historyOnly)
        {
            var global = XueqiuApiFailure.IsGlobalPause(scan.HttpStatus, scan.Failure);
            Execute("""
                INSERT INTO backfill_attempt(account,observed,global_until,http_status)
                VALUES($a,$now,$until,$http) ON CONFLICT(account) DO UPDATE SET
                    observed=excluded.observed,global_until=excluded.global_until,http_status=excluded.http_status
                """, transaction, ("$a", account), ("$now", observed.ToUnixTimeSeconds()),
                ("$until", global ? observed.Add(delay ?? XueqiuApiFailure.EndpointDelay).ToUnixTimeSeconds() : DBNull.Value),
                ("$http", (object?)scan.HttpStatus ?? DBNull.Value));
            RecordLoginHttpStatus(XueqiuEndpoint.Timeline, observed, scan.HttpStatus ?? (scan.Pages > 0 ? 200 : null),
                transaction, scan.Failure?.FromSession == true);
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            return added;
        }
        Execute("""
            INSERT INTO author_timeline(account,state,observed,matches,pages,completed,retry,http_status,continuation,succeeded)
            VALUES($account,$state,$observed,$matches,$pages,$completed,$retry,$http,$continuation,
                CASE WHEN $state='Read' THEN $observed END)
            ON CONFLICT(account) DO UPDATE SET state=excluded.state,observed=excluded.observed,
                matches=excluded.matches,pages=excluded.pages,completed=COALESCE(excluded.completed,author_timeline.completed),
                retry=excluded.retry,http_status=excluded.http_status,
                succeeded=COALESCE(excluded.succeeded,author_timeline.succeeded),
                continuation=CASE WHEN $clear=1 THEN NULL
                    ELSE COALESCE(excluded.continuation,author_timeline.continuation) END
            """, transaction, ("$account", account), ("$state", scan.State), ("$observed", observed.ToUnixTimeSeconds()),
            ("$matches", scan.Posts.Length), ("$pages", scan.Pages),
            ("$completed", scan.State == "Read" ? (object)scan.Started.ToUnixTimeSeconds() : DBNull.Value),
            ("$retry", delay is { } wait ? (object)observed.Add(wait).ToUnixTimeSeconds() : DBNull.Value),
            ("$http", (object?)scan.HttpStatus ?? DBNull.Value),
            ("$continuation", scan.Continuation is { } continuation ? WatchProtocol.Encode(continuation) : DBNull.Value),
            ("$clear", scan.State == "Read" || scan.RestartFromFirstPage ? 1 : 0));
        RecordLoginHttpStatus(XueqiuEndpoint.Timeline, observed, scan.HttpStatus ?? (scan.State == "Read" ? 200 : null),
            transaction, scan.Failure?.FromSession == true);
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return added;
    }

    private Dictionary<string, (TimelineCoverage Timeline, DateTimeOffset? LastSucceededAt)> ReadTimelineCoverage(string[] accounts)
    {
        var result = new Dictionary<string, (TimelineCoverage, DateTimeOffset?)>(StringComparer.Ordinal);
        var args = accounts.Select((account, i) => ("$a" + i, (object)account)).ToArray();
        using var command = Command($"SELECT account,state,observed,matches,pages,succeeded FROM author_timeline WHERE account IN ({string.Join(',', args.Select(a => a.Item1))})", null, args);
        using var rows = command.ExecuteReader();
        while (rows.Read())
            result.Add(rows.GetString(0), (new(rows.GetString(1), BeijingTime(rows.GetInt64(2)), rows.GetInt32(3), rows.GetInt32(4)),
                rows.IsDBNull(5) ? null : BeijingTime(rows.GetInt64(5))));
        return result;
    }
}
