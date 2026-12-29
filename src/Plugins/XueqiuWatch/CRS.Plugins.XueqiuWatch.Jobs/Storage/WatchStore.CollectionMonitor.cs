using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed partial class WatchStore
{
    private CollectionMonitorPage ReadCollectionMonitor(CollectionMonitorFilter? filter, string? runningAccount)
    {
        filter ??= new();
        if (filter is { Offset: < 0 } || filter.PageSize is not (0 or 50 or 100 or 200) ||
            filter.Search is null || filter.Search.Length > 100 ||
            (filter.State is { } state && !Enum.IsDefined(state)) ||
            (filter.Priority is { } priority && !Enum.IsDefined(priority)))
            throw new ArgumentException("采集状态查询参数无效。");
        var now = WatchProtocol.BeijingNow;
        var frequency = ReadCollectionFrequency();
        var activeCount = Convert.ToInt32(Scalar("SELECT count(*) FROM authors WHERE json_extract(body,'$.active')=1 AND COALESCE(json_extract(body,'$.archived'),0)=0"));
        var scheduling = LargeAuthorSchedule.Applies(activeCount, frequency);
        var pause = ReadEndpointPause(XueqiuEndpoint.Timeline, now);
        var batchResume = Scalar("SELECT resume FROM timeline_batch") as long?;
        var resume = Math.Max(pause?.Until.ToUnixTimeSeconds() ?? 0, batchResume ?? 0);
        // Only the visible page reads article counts. The summary and filters use indexed author/timeline records.
        var cte = $"""
            WITH queued AS (SELECT DISTINCT value AS account FROM json_each((SELECT accounts FROM timeline_batch))),
            base AS (
                SELECT a.account, json_extract(a.body,'$.name') AS name, a.body,
                    COALESCE(json_extract(a.body,'$.priority'),0) AS priority,
                    CASE WHEN json_extract(a.body,'$.priority') IS NULL THEN {AutomaticIntervalSql} END AS automatic,
                    json_extract(a.body,'$.active') AS active, t.state AS timeline, t.observed, t.succeeded,
                    t.retry,t.http_status,COALESCE(t.pages,0) AS pages,
                    CASE WHEN f.account IS NOT NULL AND (f.discovered=0 OR EXISTS(
                        SELECT 1 FROM post_leads p LEFT JOIN original_page_checks s ON p.account=s.account AND p.url=s.url
                        WHERE p.account=f.account AND
            """ + " " + UncheckedBackfillBody + """
                    )) THEN 1 ELSE 0 END AS backfill,
                    CASE WHEN (f.discovered=0 AND t.completed IS NULL) OR q.account IS NOT NULL THEN 1 ELSE 0 END AS continuation
                FROM authors a LEFT JOIN author_timeline t ON t.account=a.account
                LEFT JOIN author_backfill f ON f.account=a.account LEFT JOIN queued q ON q.account=a.account
                WHERE COALESCE(json_extract(a.body,'$.archived'),0)=0
            ), intervals AS (
                SELECT *, CASE WHEN continuation=1 THEN $continue WHEN priority=1 THEN $high
                     WHEN priority=2 THEN $low ELSE COALESCE(automatic,$normal) END AS interval FROM base
            ), due AS (
                SELECT *, CASE WHEN active=0 OR $scheduled=0 THEN NULL
                     WHEN observed IS NULL THEN $now ELSE observed+interval END AS target FROM intervals
            ), classified AS (
                SELECT *, CASE WHEN active=0 THEN 6 WHEN account=$running THEN 2
                    WHEN timeline IS NOT NULL AND timeline NOT IN ('Read','Backfilling') AND NOT (timeline='Partial' AND continuation=1) THEN 0
                    WHEN backfill=1 OR (timeline='Partial' AND continuation=1) OR timeline='Backfilling' THEN 3
                    WHEN observed IS NULL THEN 4
                    WHEN target IS NOT NULL AND target+$continue<$now THEN 1
                    WHEN target IS NOT NULL AND target<=$now THEN 4 ELSE 5 END AS status,
                    CASE WHEN target IS NOT NULL THEN MAX(target,$resume) END AS eligible
                FROM due
            )
            """;
        (string Name, object Value)[] args = [.. ActivityParameters(now, frequency), ("$now", now.ToUnixTimeSeconds()), ("$scheduled", scheduling ? 1 : 0),
            ("$continue", 60 * frequency.ContinueMinutes), ("$high", 60 * frequency.HighMinutes), ("$normal", 60 * frequency.NormalMinutes),
            ("$low", 60 * frequency.LowMinutes), ("$resume", resume), ("$running", runningAccount ?? ""),
            ("$historySeconds", checked(frequency.NewAuthorHistoryDays * 24 * 60 * 60)),
            ("$search", filter.Search.Trim()), ("$state", filter.State is { } st ? (int)st : -1),
            ("$priority", filter.Priority is { } pr ? (int)pr : -1), ("$limit", filter.PageSize), ("$offset", filter.Offset)];
        var counts = new List<CollectionStateCount>();
        DateTimeOffset? latest = null;
        using (var command = Command(cte + " SELECT status,count(*),MAX(CASE WHEN active=1 THEN succeeded END) FROM classified GROUP BY status", null, args))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                counts.Add(new((CollectionState)reader.GetInt32(0), reader.GetInt32(1)));
                if (!reader.IsDBNull(2) && BeijingTime(reader.GetInt64(2)) is var date && (latest is null || date > latest)) latest = date;
            }
        }
        // 需求与额度用同一套目标间隔：需求大于额度时，调度只能决定谁先迟到。
        // 用稳态间隔估算，不计续查和新作者首轮，否则批量导入后会显示短时峰值。自动间隔按当前时段计算。
        double? demand = scheduling
            ? Convert.ToDouble(Scalar(cte + """
                 SELECT COALESCE(SUM(3600.0/CASE WHEN priority=1 THEN $high WHEN priority=2 THEN $low
                     ELSE COALESCE(automatic,$normal) END),0) FROM classified WHERE active=1
                """, null, args))
            : null;
        const string where = " WHERE ($state=-1 OR status=$state) AND ($priority=-1 OR priority=$priority) AND ($search='' OR instr(lower(name),lower($search))>0 OR instr(account,$search)>0)";
        var total = filter.PageSize == 0 ? counts.Sum(c => c.Count) : Convert.ToInt32(Scalar(cte + " SELECT count(*) FROM classified" + where, null, args));
        var result = new List<CollectionMonitorRow>();
        var authors = new List<Author>();
        if (filter.PageSize > 0)
        {
            using (var command = Command(cte + " SELECT account,name,priority,status,observed,succeeded,eligible,timeline,http_status,retry,backfill,pages,body FROM classified" + where + " ORDER BY status,COALESCE(succeeded,0),account LIMIT $limit OFFSET $offset", null, args))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    DateTimeOffset? Time(int index) => reader.IsDBNull(index) ? null : BeijingTime(reader.GetInt64(index));
                    result.Add(new(reader.GetString(0), reader.GetString(1), (AuthorPriority)reader.GetInt32(2), (CollectionState)reader.GetInt32(3),
                        Time(4), Time(5), Time(6), 0, reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetInt32(8),
                        Time(9), reader.GetInt32(10) != 0, reader.GetInt32(11)));
                    authors.Add(WatchProtocol.Decode<Author>(reader.GetString(12)));
                }
            }
            var coverage = ReadAuthorCoverage(authors.ToArray()).ToDictionary(row => row.Account);
            for (var i = 0; i < result.Count; i++) result[i] = result[i] with { TodayCount = coverage[result[i].Account].TodayCount ?? 0 };
        }
        var page = new CollectionMonitorPage(result.ToArray(), total, counts.ToArray(), now, latest, scheduling, pause?.Until, pause?.Reason)
        {
            DemandPagesPerHour = demand,
            SupplyPagesPerHour = scheduling ? frequency.PagesPerHour : null
        };
        // Keep a large selected page within the existing IPC envelope; callers advance by actual row count.
        while (page.Rows.Length > 1 && !XueqiuBackgroundEntry.FitsPrivateFrame(WatchProtocol.Encode(new WatchReply { Monitor = page })))
            page = page with { Rows = page.Rows[..(page.Rows.Length / 2)] };
        return page;
    }
}
