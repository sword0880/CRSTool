using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed partial class WatchStore
{
    // 调度和监控共用同一表达式。按索引最多查两条近期动态，访问失败、回补未完均不能推断沉默。
    private const string AutomaticIntervalSql = """
        CASE
            WHEN EXISTS(SELECT 1 FROM post_leads p WHERE p.account=a.account
                AND p.timeline_published BETWEEN $day AND $now LIMIT 1 OFFSET 1) THEN $busy
            WHEN t.state='Read' AND COALESCE(f.discovered,1)=1 AND f.window_end<=$month
                AND NOT EXISTS(SELECT 1 FROM post_leads p WHERE p.account=a.account AND p.timeline_published>$month)
                THEN $silent
            WHEN t.state='Read' AND COALESCE(f.discovered,1)=1 AND f.window_end<=$week
                AND NOT EXISTS(SELECT 1 FROM post_leads p WHERE p.account=a.account AND p.timeline_published>$week)
                THEN $quiet
            ELSE $regular END
        """;

    private static (string Name, object Value)[] ActivityParameters(DateTimeOffset now, CollectionFrequency frequency)
    {
        int Seconds(int minutes) => 60 * LargeAuthorSchedule.AutomaticMinutes(minutes, now, frequency);
        return [("$day", now.AddDays(-1).ToUnixTimeSeconds()), ("$week", now.AddDays(-7).ToUnixTimeSeconds()),
            ("$month", now.AddDays(-30).ToUnixTimeSeconds()), ("$busy", Seconds(frequency.HighMinutes)),
            ("$regular", Seconds(frequency.NormalMinutes)), ("$quiet", Seconds(frequency.LowMinutes)),
            ("$silent", Seconds(Math.Max(360, frequency.LowMinutes * 2)))];
    }

    internal Dictionary<string, TimeSpan> AutomaticIntervals(DateTimeOffset now, CollectionFrequency frequency)
    {
        using var command = Command($"""
            SELECT a.account,{AutomaticIntervalSql} FROM authors a
            LEFT JOIN author_timeline t ON t.account=a.account
            LEFT JOIN author_backfill f ON f.account=a.account
            WHERE json_extract(a.body,'$.priority') IS NULL AND json_extract(a.body,'$.active')=1
                AND COALESCE(json_extract(a.body,'$.archived'),0)=0
            """, null, [("$now", now.ToUnixTimeSeconds()), .. ActivityParameters(now, frequency)]);
        using var rows = command.ExecuteReader();
        var result = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        while (rows.Read()) result.Add(rows.GetString(0), TimeSpan.FromSeconds(rows.GetInt32(1)));
        return result;
    }
}
