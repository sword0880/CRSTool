using System.Text;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed partial class WatchStore
{
    private const string MentionSources = """
        SELECT p.account,p.url,p.title,p.summary,p.content,b.body
        FROM post_leads p
        LEFT JOIN post_bodies b ON b.account=p.account AND b.url=p.url AND b.revision=(
            SELECT MAX(revision) FROM post_bodies WHERE account=p.account AND url=p.url)
        """;

    private const string MentionQuery = """
        FROM lead_stocks m JOIN post_leads p ON p.account=m.account AND p.url=m.url
        LEFT JOIN original_page_checks o ON o.account=m.account AND o.url=m.url
        LEFT JOIN post_bodies b ON b.account=m.account AND b.url=m.url AND b.revision=(
            SELECT MAX(revision) FROM post_bodies WHERE account=m.account AND url=m.url)
        """;

    private const string MentionPublished = "COALESCE(b.published,o.published,p.timeline_published,p.published)";
    private const string MentionDate = "COALESCE(" + MentionPublished + ",p.first_seen)";

    private void InitializeStockMentions()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            CREATE TABLE lead_stocks(
                account TEXT NOT NULL,url TEXT NOT NULL,market TEXT NOT NULL,code TEXT NOT NULL,
                name TEXT NOT NULL,excerpt TEXT NOT NULL,PRIMARY KEY(account,url,market,code),
                FOREIGN KEY(account,url) REFERENCES post_leads(account,url) ON DELETE CASCADE);
            CREATE INDEX lead_stocks_by_security ON lead_stocks(market,code,account,url);
            """, transaction);
        using (var command = Command(MentionSources, transaction))
        using (var rows = command.ExecuteReader())
            while (rows.Read()) IndexStockMentions(rows, transaction);
        Execute("PRAGMA user_version=16;", transaction);
        transaction.Commit();
    }

    private void RefreshStockMentions(string account, string url, DbTransaction transaction)
    {
        using var command = Command(MentionSources + " WHERE p.account=$a AND p.url=$u", transaction,
            ("$a", account), ("$u", url));
        using var row = command.ExecuteReader();
        if (!row.Read()) return;
        Execute("DELETE FROM lead_stocks WHERE account=$a AND url=$u", transaction, ("$a", account), ("$u", url));
        IndexStockMentions(row, transaction, stockNames);
    }

    private void IndexStockMentions(DbDataReader row, DbTransaction transaction, StockNameMatcher? matcher = null)
    {
        var account = row.GetString(0);
        var url = row.GetString(1);
        var title = row.GetString(2);
        // 全文优先，以原文证据替换 RSS 或动态片段中的标签。
        var sources = row.IsDBNull(5)
            ? new[] { row.GetString(4), row.GetString(3), title }
            : new[] { Encoding.UTF8.GetString((byte[])row.GetValue(5)), title };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in sources) Add(text, WatchInput.StockTags(text));
        if (matcher is not null)
            foreach (var text in sources) Add(text, matcher.Find(text));

        void Add(string text, IEnumerable<(Security Security, int Start, int Length)> mentions)
        {
            foreach (var (security, start, length) in mentions)
            {
                if (!seen.Add(security.Key)) continue;
                var excerptStart = Math.Max(0, start - 70);
                if (char.IsLowSurrogate(text[excerptStart])) excerptStart--;
                var excerptEnd = Math.Min(text.Length, start + length + 160);
                if (char.IsHighSurrogate(text[excerptEnd - 1])) excerptEnd--;
                var excerpt = text[excerptStart..excerptEnd].Trim();
                Execute("INSERT INTO lead_stocks VALUES($a,$u,$m,$c,$name,$excerpt)", transaction,
                    ("$a", account), ("$u", url), ("$m", security.Market), ("$c", security.Code),
                    ("$name", (matcher?.WithCurrentName(security) ?? security).Name), ("$excerpt", excerpt));
            }
        }
    }

    private IEnumerable<StockSummary> MentionSummaries(ReviewFilter filter, CancellationToken token)
    {
        using var command = Command($"""
            SELECT ranked.market,ranked.code,ranked.name,ranked.posted,ranked.mentions,s.body
            FROM (
                SELECT m.market,m.code,m.name,{MentionDate} AS posted,
                    COUNT(*) OVER (stock ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) AS mentions,
                    ROW_NUMBER() OVER stock AS position
                {MentionQuery}
                WHERE {MentionDate}>=$since AND ($a='' OR m.account=$a)
                    AND {WatchlistCondition("m.account")} AND {MarketCondition("m.market")} AND ($c='' OR m.code=$c)
                WINDOW stock AS (PARTITION BY m.market,m.code ORDER BY {MentionDate} DESC,m.url)
            ) ranked LEFT JOIN securities s ON s.market=ranked.market AND s.code=ranked.code
            WHERE ranked.position=1
            """, null, ("$since", FilterSince(filter.Days)), ("$a", filter.Account!),
            ("$market", filter.Security?.Market ?? filter.Market!), ("$c", filter.Security?.Code ?? ""),
            ("$watchlistOnly", filter.WatchlistOnly));
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var security = rows.IsDBNull(5) ? new Security(rows.GetString(0), rows.GetString(1), rows.GetString(2), "")
                : WatchProtocol.Decode<Security>(rows.GetString(5));
            yield return new(security, 0, 0, 0, 0, BeijingTime(rows.GetInt64(3))) { Mentions = rows.GetInt32(4) };
        }
    }

    // 按真实发表日合并已标本人观点与提及。只传汇总，选中单股时再读原文。
    private MentionIndexRow[] ReadMentionIndex(ReviewFilter? filter, CancellationToken token)
    {
        if (filter is not { Days: 30 or 90 or 365, AsOf: { } day, StockKeys: { Length: > 0 and <= 50 } keys }
            || day.Year is < 1971 or > 9998 || keys.Distinct().Count() != keys.Length)
            throw new ArgumentException("提及汇总范围无效。");
        var until = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)).AddDays(1);
        var parameters = new List<(string Name, object Value)>
        {
            ("$fromDay", until.AddDays(-filter.Days).ToUnixTimeSeconds()), ("$untilDay", until.ToUnixTimeSeconds())
        };
        var values = new List<string>();
        for (int i = 0; i < keys.Length; i++)
        {
            if (keys[i]?.Split(':') is not [var market, var code] || market is not ("沪市" or "深市" or "港股")
                || code.Length != (market == "港股" ? 5 : 6) || !code.All(char.IsAsciiDigit))
                throw new ArgumentException("提及汇总证券无效。");
            parameters.Add(($"$m{i}", market));
            parameters.Add(($"$c{i}", code));
            values.Add($"($m{i},$c{i})");
        }

        var authors = Authors().Where(a => !a.Archived).ToDictionary(a => a.Account, a => a.Name);
        using var command = Command($"""
            WITH chosen(market,code) AS (VALUES {string.Join(",", values)}),
            hits AS (
                SELECT m.market,m.code,m.account,{MentionPublished} AS stamp
                {MentionQuery}
                JOIN chosen k ON k.market=m.market AND k.code=m.code
                UNION ALL
                SELECT o.market,o.code,o.account,o.posted AS stamp
                FROM opinions o JOIN chosen k ON k.market=o.market AND k.code=o.code
                WHERE json_extract(o.body,'$.attribution')=0 AND json_extract(o.body,'$.stance') IN (1,2,3)
            )
            SELECT market,code,account,MAX(stamp) AS latest FROM hits
            WHERE stamp >= $fromDay AND stamp < $untilDay
            GROUP BY market,code,account ORDER BY latest DESC,account
            """, null, parameters.ToArray());
        using var rows = command.ExecuteReader();
        var matches = new List<(string Key, string Name, DateTimeOffset Time)>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if (authors.TryGetValue(rows.GetString(2), out var name))
                matches.Add(($"{rows.GetString(0)}:{rows.GetString(1)}", name, BeijingTime(rows.GetInt64(3))));
        }
        return matches.GroupBy(x => x.Key).Select(g => new MentionIndexRow(g.Key, g.Count(),
            g.Take(3).Select(x => x.Name).ToArray(), g.First().Time)).ToArray();
    }

    private StockMentionPage StockMentions(ReviewFilter filter, bool countsOnly = false)
    {
        if (filter.Security is null) return new([], 0) { AuthorCounts = [] };
        var query = $"""
            {MentionQuery}
            WHERE m.market=$m AND m.code=$c AND ($a='' OR m.account=$a) AND {MentionDate}>=$since
                AND {WatchlistCondition("m.account")}
            """;
        (string Name, object Value)[] args = [("$m", filter.Security.Market), ("$c", filter.Security.Code),
            ("$a", filter.Account!), ("$since", FilterSince(filter.Days)), ("$watchlistOnly", filter.WatchlistOnly)];
        using var transaction = db.BeginTransaction(deferred: true);
        var authors = new List<AuthorMentionCount>();
        using (var counts = Command($"""
            SELECT m.account,COUNT(*) AS posts
            {query}
            GROUP BY m.account
            ORDER BY posts DESC,m.account
            """, transaction, args))
        using (var countsReader = counts.ExecuteReader())
            while (countsReader.Read())
                authors.Add(new(countsReader.GetString(0), countsReader.GetInt32(1)));

        if (countsOnly) return new([], authors.Sum(a => a.Count)) { AuthorCounts = authors.OrderBy(a => a.Account, StringComparer.Ordinal).Skip(filter.Offset).Take(WatchProtocol.MentionAuthorPageSize).ToArray(), AuthorCountTotal = authors.Count };

        using var command = Command($"""
            SELECT m.account,m.url,p.first_seen,{MentionPublished},m.excerpt,
                (SELECT json_extract(v.body,'$.stance') FROM opinions v
                 WHERE v.account=m.account AND v.source=m.url AND v.market=m.market AND v.code=m.code
                    AND json_extract(v.body,'$.attribution')=$authorAttribution)
            {query}
            ORDER BY {MentionPublished} DESC,p.first_seen DESC,m.account,m.url LIMIT $limit OFFSET $offset
            """, transaction, [.. args,
                ("$limit", filter.MentionPageSize == 0 ? WatchProtocol.OpinionsPerPage : filter.MentionPageSize),
                ("$offset", filter.Offset), ("$authorAttribution", (int)Attribution.Author)]);
        using var rows = command.ExecuteReader();
        var results = new List<StockMention>();
        while (rows.Read())
            results.Add(new(rows.GetString(0), rows.GetString(1), BeijingTime(rows.GetInt64(2)),
                rows.IsDBNull(3) ? null : BeijingTime(rows.GetInt64(3)), rows.GetString(4))
            {
                RecordedStance = rows.IsDBNull(5) ? null : (Stance)rows.GetInt32(5)
            });
        return new(results.ToArray(), authors.Sum(author => author.Count)) { AuthorCounts = filter.PagedAuthors ? authors.Take(5).ToArray() : authors.ToArray(), AuthorCountTotal = filter.PagedAuthors ? authors.Count : 0 };
    }
}
