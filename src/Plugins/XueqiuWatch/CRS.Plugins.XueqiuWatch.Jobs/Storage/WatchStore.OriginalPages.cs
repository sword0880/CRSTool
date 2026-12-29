using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed record OriginalPageLead(string Account, string Url, long FirstSeen, long LastChecked, bool Backfill = false);
internal sealed record OriginalPageRead(string State, string? Text = null, DateTimeOffset? Published = null,
    TimeSpan? RetryAfter = null, int? HttpStatus = null, XueqiuApiFailure? Failure = null);

internal sealed partial class WatchStore
{
    private void InitializeOriginalPages()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            CREATE TABLE original_page_checks(account TEXT NOT NULL, url TEXT NOT NULL, state TEXT NOT NULL,
                checked INTEGER NOT NULL, retry INTEGER NOT NULL, PRIMARY KEY(account,url),
                FOREIGN KEY(account,url) REFERENCES post_leads(account,url) ON DELETE CASCADE);
            PRAGMA user_version=12;
            """, transaction);
        transaction.Commit();
    }

    private void InitializeOriginalPageDetails()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            ALTER TABLE original_page_checks ADD COLUMN published INTEGER;
            ALTER TABLE original_page_checks ADD COLUMN http_status INTEGER;
            UPDATE original_page_checks SET retry=0 WHERE state='Unavailable';
            PRAGMA user_version=13;
            """, transaction);
        transaction.Commit();
    }

    internal OriginalPageLead[] OriginalPageQueue(DateTimeOffset now, int limit, bool? historyOnly = null)
    {
        // 与动态回补使用同一配置窗口，避免回补正文范围仍残留固定天数。
        var historySeconds = checked(ReadCollectionFrequency().NewAuthorHistoryDays * 24 * 60 * 60);
        (string Name, object Value)[] args =
        [
            ("$now", now.ToUnixTimeSeconds()), ("$limit", limit), ("$historySeconds", historySeconds),
            ("$recent", now.AddDays(-1).ToUnixTimeSeconds()), ("$history", historyOnly is null ? -1 : historyOnly.Value ? 1 : 0)
        ];
        using var command = Command("""
            WITH queue AS (
            SELECT p.account,p.url,COALESCE(p.timeline_published,p.first_seen) AS published,COALESCE(s.checked,0) AS checked_at,
                CASE json_extract(a.body,'$.priority') WHEN 1 THEN 0 WHEN 0 THEN 1 WHEN 2 THEN 3 ELSE 2 END AS preference,
                CASE WHEN f.window_end IS NOT NULL
                    AND p.timeline_published >= f.window_end - $historySeconds
                    AND p.timeline_published <= f.window_end AND p.timeline_published < $recent
                    THEN 1 ELSE 0 END AS historical
            FROM post_leads p JOIN authors a ON a.account=p.account
            LEFT JOIN author_backfill f ON f.account=p.account
            LEFT JOIN original_page_checks s ON s.account=p.account AND s.url=p.url
            WHERE json_extract(a.body,'$.active')=1 AND COALESCE(json_extract(a.body,'$.archived'),0)=0
                AND COALESCE(s.retry,0)<=$now
                AND NOT EXISTS(SELECT 1 FROM post_bodies b WHERE b.account=p.account AND b.url=p.url)
            )
            SELECT account,url,published,checked_at,historical FROM queue WHERE $history=-1 OR historical=$history
            ORDER BY historical,preference,checked_at,published DESC,url,account LIMIT $limit
            """, null, args);
        using var rows = command.ExecuteReader();
        var posts = new List<OriginalPageLead>();
        while (rows.Read()) posts.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt64(2), rows.GetInt64(3), Convert.ToBoolean(rows.GetValue(4))));
        return posts.ToArray();
    }

    internal (int Status, DateTimeOffset Until)? ApiPause(DateTimeOffset now)
    {
        using var command = Command("""
            SELECT http_status,retry FROM original_page_checks
            WHERE retry>$now AND http_status IN (429,567)
            UNION ALL
            SELECT http_status,retry FROM author_timeline
            WHERE retry>$now AND http_status IN (429,567)
            UNION ALL
            SELECT http_status,global_until FROM backfill_attempt WHERE global_until>$now
            UNION ALL
            SELECT p.http_status,p.retry FROM original_page_checks p
            JOIN api_login_status s ON s.endpoint=2 AND s.observed=p.checked AND s.from_session=1
            WHERE p.retry>$now AND p.http_status=405
            UNION ALL
            SELECT p.http_status,p.retry FROM author_timeline p
            JOIN api_login_status s ON s.endpoint=1 AND s.observed=p.observed AND s.from_session=1
            WHERE p.retry>$now AND p.http_status=405
            ORDER BY retry DESC LIMIT 1
            """, null, ("$now", now.ToUnixTimeSeconds()));
        using var row = command.ExecuteReader();
        return row.Read() ? (row.GetInt32(0), BeijingTime(row.GetInt64(1))) : null;
    }

    internal bool SaveOriginalPage(OriginalPageLead post, OriginalPageRead result, DateTimeOffset now, CancellationToken token)
    {
        // 网络读取期间作者可能被暂停或取消订阅，写入前重新检查其状态。
        token.ThrowIfCancellationRequested();
        if (!IsActiveAuthor(post.Account)) return false;
        using var transaction = db.BeginTransaction();
        var state = result.State;
        var originalTime = WatchInput.PostTime(result.Published, now);
        var saved = state == "FullText" && result.Text is { } text &&
            originalTime is { } published &&
            TrySaveAutomaticBody(post.Account, post.Url, published, text, PostBodySource.OriginalApi, transaction);
        if (!saved && state == "FullText") state = "BodyUnavailable";
        // 临时访问受限或限流时，按任务退避时间恢复。
        var delay = result.RetryAfter ?? TimeSpan.FromHours(result.HttpStatus == 567 ? 6 :
            result.HttpStatus == 405 ? 0.5 : state is "BodyUnavailable" or "AccessRestricted" ? 24 : 2);
        Execute("""
            INSERT INTO original_page_checks(account,url,state,checked,retry,published,http_status)
            VALUES($a,$u,$s,$c,$retry,$published,$http)
            ON CONFLICT(account,url) DO UPDATE SET state=excluded.state,checked=excluded.checked,retry=excluded.retry,
                published=COALESCE(excluded.published,original_page_checks.published),http_status=excluded.http_status
            """, transaction, ("$a", post.Account), ("$u", post.Url), ("$s", state), ("$c", now.ToUnixTimeSeconds()),
            ("$retry", now.Add(delay).ToUnixTimeSeconds()),
            ("$published", (object?)originalTime?.ToUnixTimeSeconds() ?? DBNull.Value),
            ("$http", (object?)result.HttpStatus ?? DBNull.Value));
        RecordLoginHttpStatus(XueqiuEndpoint.Original, now,
            result.HttpStatus ?? (result.State is "FullText" or "BodyUnavailable" && result.Failure is null ? 200 : null),
            transaction, result.Failure?.FromSession == true);
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return saved;
    }
}
