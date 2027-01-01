using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed partial class WatchStore
{
    private void InitializeLeads()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            CREATE TABLE lead_feed(id INTEGER PRIMARY KEY CHECK(id=1), url TEXT NOT NULL);
            CREATE TABLE lead_coverage(account TEXT PRIMARY KEY REFERENCES authors(account),
                state TEXT NOT NULL, observed INTEGER NOT NULL, matches INTEGER NOT NULL);
            CREATE TABLE post_leads(account TEXT NOT NULL REFERENCES authors(account), url TEXT NOT NULL,
                first_seen INTEGER NOT NULL, PRIMARY KEY(account,url));
            CREATE INDEX post_leads_recent ON post_leads(first_seen DESC,account,url);
            PRAGMA user_version=2;
            """, transaction);
        transaction.Commit();
    }

    private void InitializeLeadScope()
    {
        using var transaction = db.BeginTransaction();
        Execute("ALTER TABLE lead_feed ADD COLUMN scope TEXT; PRAGMA user_version=3;", transaction);
        transaction.Commit();
    }

    private void InitializeAuthorFeeds()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            ALTER TABLE lead_coverage ADD COLUMN etag TEXT;
            ALTER TABLE lead_coverage ADD COLUMN last_modified TEXT;
            DROP TABLE IF EXISTS lead_feed;
            UPDATE lead_coverage
            SET state='NeverChecked', observed=0, matches=-1, etag=NULL, last_modified=NULL;
            PRAGMA user_version=4;
            """, transaction);
        transaction.Commit();
    }

    private void InitializeLeadArticleMetadata()
    {
        using var transaction = db.BeginTransaction();
        Execute("""
            ALTER TABLE post_leads ADD COLUMN title TEXT NOT NULL DEFAULT '';
            ALTER TABLE post_leads ADD COLUMN summary TEXT NOT NULL DEFAULT '';
            ALTER TABLE post_leads ADD COLUMN content TEXT NOT NULL DEFAULT '';
            ALTER TABLE post_leads ADD COLUMN published INTEGER;
            ALTER TABLE post_leads ADD COLUMN feed_author TEXT;
            ALTER TABLE post_leads ADD COLUMN feed_item_id TEXT NOT NULL DEFAULT '';
            PRAGMA user_version=5;
            """, transaction);
        transaction.Commit();
    }

    private void InitializeTrackedAuthors()
    {
        using var transaction = db.BeginTransaction();
        // 仅修正旧版本预置昵称的已知错字，不覆盖用户自定义名称。
        if (Scalar("SELECT body FROM authors WHERE account=$account", transaction,
            ("$account", "8632046745")) is string oldBody)
        {
            var old = WatchProtocol.Decode<Author>(oldBody);
            if (old.Name == "逹人知命")
                Execute("UPDATE authors SET body=$body WHERE account=$account", transaction,
                    ("$account", old.Account),
                    ("$body", WatchProtocol.Encode(old with { Name = "达人知命", Revision = old.Revision + 1 })));
        }

        Execute("PRAGMA user_version=6;", transaction);
        transaction.Commit();
    }

    private void InitializeDefaultAuthors()
    {
        using var transaction = db.BeginTransaction();
        // 旧版本曾预置多位作者。仅归档仍保持原始默认资料的条目，
        // 用户已改名、备注、分组或多次编辑的作者视为用户资料，绝不自动移出。
        Author[] legacyDefaults =
        [
            new("1556808774", "宁静的冬日M"),
            new("8790885129", "超级鹿鼎公"),
            new("9650668145", "管我财"),
            new("2681290304", "学知利行"),
            new("6451611049", "润哥"),
            new("3045778209", "大黄蚬子hgx"),
            new("8632046745", "达人知命", "雪球昵称为達人知命"),
            new("8799248060", "股市小民a")
        ];

        foreach (var seed in legacyDefaults)
        {
            if (Scalar("SELECT body FROM authors WHERE account=$account", transaction,
                ("$account", seed.Account)) is not string body) continue;

            var current = WatchProtocol.Decode<Author>(body);
            var originalSeed = current.Name == seed.Name && current.Note == seed.Note &&
                current.Group is null && current.Revision <= 2 && !current.Archived;
            if (!originalSeed) continue;

            var archived = current with
            {
                Active = false,
                Archived = true,
                Revision = current.Revision + 1
            };
            Execute("UPDATE authors SET body=$body WHERE account=$account", transaction,
                ("$account", seed.Account), ("$body", WatchProtocol.Encode(archived)));
        }

        Execute("PRAGMA user_version=23;", transaction);
        transaction.Commit();
    }

    internal Author[] LeadAuthors() => Authors().Where(author => author.Active && !author.Archived).ToArray();
    internal bool IsActiveAuthor(string account) => IsActiveAuthor(account, out _);

    // 与发起请求前的资格核对共用一次读取，已有昵称的作者不额外开启写事务。
    internal bool IsActiveAuthor(string account, out bool awaitingNickname)
    {
        var pending = Scalar("""
            SELECT COALESCE(json_extract(body,'$.awaitingNickname'),0) FROM authors
            WHERE account=$a AND json_extract(body,'$.active')=1 AND COALESCE(json_extract(body,'$.archived'),0)=0
            """, null, ("$a", account));
        awaitingNickname = pending is 1L;
        return pending != null;
    }

    private AuthorDirectoryPage ReadAuthorDirectory(ReviewFilter filter)
    {
        var size = WatchProtocol.AuthorDirectoryPageSize;
        // 全部作者按行号分页，单账号直接命中主键，避免带 OR 的通用条件使索引失效。
        using var command = string.IsNullOrEmpty(filter.Account)
            ? Command("SELECT body FROM authors ORDER BY rowid LIMIT $limit OFFSET $offset", null,
                ("$limit", size + 1), ("$offset", filter.Offset))
            : Command("SELECT body FROM authors WHERE account=$a LIMIT 1 OFFSET $offset", null,
                ("$a", filter.Account), ("$offset", filter.Offset));
        using var reader = command.ExecuteReader();
        var list = new List<Author>();
        while (reader.Read()) list.Add(WatchProtocol.Decode<Author>(reader.GetString(0)));
        reader.Close();
        var authors = list.Take(size).ToArray();
        return new(authors, filter.IncludeCoverage ? ReadAuthorCoverage(authors) : [], list.Count > size ? filter.Offset + size : null);
    }

    private AuthorCoverage[] ReadAuthorCoverage(Author[] authors)
    {
        if (authors.Length == 0) return [];
        var accounts = authors.Select(a => a.Account).ToArray();
        var timelineCoverage = ReadTimelineCoverage(accounts);
        var backfill = PendingBackfillAccounts(accounts);
        var now = WatchProtocol.BeijingNow;
        var todayStart = new DateTimeOffset(now.Date, now.Offset).ToUnixTimeSeconds();
        // Restrict daily counts to the requested author page; the account primary keys bound the joins.
        var names = authors.Select((_, i) => "$a" + i).ToArray();
        var args = authors.Select((author, i) => (names[i], (object)author.Account)).ToArray();
        using var counts = Command($"""
            SELECT p.account,count(*) FROM post_leads p
            LEFT JOIN original_page_checks s ON s.account=p.account AND s.url=p.url
            LEFT JOIN post_bodies b ON b.account=p.account AND b.url=p.url AND b.revision=(
                SELECT MAX(latest.revision) FROM post_bodies latest WHERE latest.account=p.account AND latest.url=p.url)
            WHERE p.account IN ({string.Join(',', names)}) AND COALESCE(b.published,s.published,p.timeline_published,p.published)>=$start
                AND COALESCE(b.published,s.published,p.timeline_published,p.published)<$end GROUP BY p.account
            """, null, [.. args, ("$start", todayStart), ("$end", todayStart + 86_400)]);
        using var rows = counts.ExecuteReader();
        var todayCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        while (rows.Read()) todayCounts.Add(rows.GetString(0), rows.GetInt32(1));
        return authors.Select(author =>
        {
            var coverage = timelineCoverage.GetValueOrDefault(author.Account);
            return new AuthorCoverage(author.Account, coverage.Timeline, backfill.Contains(author.Account))
            { TodayCount = todayCounts.GetValueOrDefault(author.Account), LastSucceededAt = coverage.LastSucceededAt };
        }).ToArray();
    }

    private bool SaveLead(PostLead lead, DbTransaction transaction)
    {
        var account = lead.Account;
        var url = lead.Url;
        var title = PlainText(lead.Title, 240);
        var summary = PlainText(lead.Summary, 1200, preserveLineBreaks: true);
        var content = PlainText(lead.Content, 3000, preserveLineBreaks: true);
        var published = WatchInput.PostTime(lead.PublishedAt, lead.FirstSeen)?.ToUnixTimeSeconds();
        var existed = Scalar("SELECT 1 FROM post_leads WHERE account=$account AND url=$url",
            transaction, ("$account", account), ("$url", url)) is not null;
        Execute("""
            INSERT INTO post_leads(account,url,first_seen,title,summary,content,published,timeline_published)
            VALUES($account,$url,$observed,$title,$summary,$content,$published,$timeline)
            ON CONFLICT(account,url) DO UPDATE SET
                title=CASE WHEN excluded.title<>'' THEN excluded.title ELSE post_leads.title END,
                summary=CASE WHEN length(excluded.summary)>length(post_leads.summary)
                    THEN excluded.summary ELSE post_leads.summary END,
                content=CASE WHEN length(excluded.content)>length(post_leads.content)
                    THEN excluded.content ELSE post_leads.content END,
                published=COALESCE(excluded.published,post_leads.published),
                timeline_published=COALESCE(excluded.timeline_published,post_leads.timeline_published)
            """, transaction, ("$account", account), ("$url", url), ("$observed", lead.FirstSeen.ToUnixTimeSeconds()),
            ("$title", title), ("$summary", summary), ("$content", content),
            ("$published", (object?)published ?? DBNull.Value),
            ("$timeline", (object?)published ?? DBNull.Value));
        RefreshStockMentions(account, url, transaction);
        return !existed;
    }

    private static string PlainText(string? value, int maximum, bool preserveLineBreaks = false)
    {
        var text = XueqiuStockLinks.ToPlainText(value, preserveLineBreaks);
        return LimitText(text, maximum);
    }

    private static string LimitText(string text, int maximum)
    {
        if (text.Length <= maximum) return text;
        if (maximum > 0 && char.IsHighSurrogate(text[maximum - 1])) maximum--;
        return text[..maximum];
    }

    private LeadPage ReadLeads(ReviewFilter filter)
    {
        var now = WatchProtocol.BeijingNow;
        var authors = filter.PagedAuthors ? [] : Authors();
        const string publishedExpression = "COALESCE(b.published,s.published,p.timeline_published,p.published)";
        const string joins = """
            FROM post_leads p
            LEFT JOIN original_page_checks s ON s.account=p.account AND s.url=p.url
            LEFT JOIN post_bodies b ON b.account=p.account AND b.url=p.url AND b.revision=(
                SELECT MAX(latest.revision) FROM post_bodies latest WHERE latest.account=p.account AND latest.url=p.url
            )
            """;
        var condition = """
            WHERE ($a='' OR p.account=$a) AND ($group IS NULL OR p.account IN (
                SELECT account FROM authors WHERE COALESCE(json_extract(body,'$.group'),'')=$group
            ))
            """;
        (string Name, object Value)[] scope = [("$a", filter.Account!), ("$group", (object?)filter.AuthorGroup ?? DBNull.Value)];
        if (filter.PublishedOn is { } date)
        {
            var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)).ToUnixTimeSeconds();
            condition += $" AND {publishedExpression}>=$start AND {publishedExpression}<$end";
            scope = [.. scope, ("$start", start), ("$end", start + 86_400)];
        }
        else if (filter.PublishedFrom is not null || filter.PublishedBefore is not null)
        {
            if (filter.PublishedFrom is { } startDate)
            {
                var start = new DateTimeOffset(startDate.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)).ToUnixTimeSeconds();
                condition += $" AND {publishedExpression}>=$start";
                scope = [.. scope, ("$start", start)];
            }
            if (filter.PublishedBefore is { } beforeDate)
            {
                var end = new DateTimeOffset(beforeDate.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)).ToUnixTimeSeconds();
                condition += $" AND {publishedExpression}<$end";
                scope = [.. scope, ("$end", end)];
            }
        }
        var hasDateFilter = filter.PublishedOn is not null || filter.PublishedFrom is not null || filter.PublishedBefore is not null;
        var countSource = hasDateFilter ? joins : "FROM post_leads p";
        var total = Convert.ToInt32(Scalar($"SELECT count(*) {countSource} {condition}", null, scope));
        // 股票页只需要消息角标和登录提示，不读取正文、不排序、不构造整页预览。
        if (filter.LeadCountOnly)
            return new([], [], [], total)
            {
                Login = ReadLoginStatus(now), AppliedPublishedOn = filter.PublishedOn,
                AppliedPublishedFrom = filter.PublishedFrom, AppliedPublishedBefore = filter.PublishedBefore
            };
        var query = $"""
            SELECT p.account,p.url,p.first_seen,p.title,p.summary,p.content,{publishedExpression},
                COALESCE(b.revision,0),COALESCE(b.origin,0),s.state,
                COALESCE(s.published,p.timeline_published),s.http_status
            {joins} {condition}
            ORDER BY {publishedExpression} DESC,p.first_seen DESC,p.account,p.url LIMIT $limit OFFSET $offset
            """;
        using var leads = Command(query, null,
            [.. scope, ("$limit", WatchProtocol.LeadsPerPage), ("$offset", filter.Offset)]);
        using var rows = leads.ExecuteReader();
        var items = new List<PostLead>();
        while (rows.Read())
        {
            var published = rows.IsDBNull(6) ? null : WatchInput.PostTime(BeijingTime(rows.GetInt64(6)), now);
            items.Add(new(rows.GetString(0), rows.GetString(1), BeijingTime(rows.GetInt64(2)),
                rows.GetString(3), rows.GetString(4), rows.GetString(5), published,
                rows.GetInt64(7), (PostBodySource)rows.GetInt32(8))
            {
                OriginalPageState = rows.IsDBNull(9) ? null : rows.GetString(9),
                OriginalPageTimeVerified = !rows.IsDBNull(10),
                OriginalPageHttpStatus = rows.IsDBNull(11) ? null : rows.GetInt32(11)
            });
        }
        rows.Close();

        var coverageRows = ReadAuthorCoverage(authors);
        var login = ReadLoginStatus(now);
        return FitLeadPreview(new(authors, coverageRows, items.ToArray(), total)
            {
                TimelineSupported = true, BackfillSupported = true,
                AccessRestrictedUntil = login is { HttpStatus: 405 } ? login.RestrictedUntil : null, Login = login,
                AppliedPublishedOn = filter.PublishedOn,
                AppliedPublishedFrom = filter.PublishedFrom,
                AppliedPublishedBefore = filter.PublishedBefore
            });
    }

    private static LeadPage FitLeadPreview(LeadPage page)
    {
        // 线索 JSON 在 Runner 和桌面管道中又作为字符串转义，预留各自响应信封的空间。
        if (Fits(page)) return page;
        var compact = Preview(page, 420);
        if (Fits(compact)) return compact;
        compact = Preview(page, 160);
        if (Fits(compact)) return compact;
        compact = compact with
        {
            Authors = compact.Authors.Select(author => author with { Note = "" }).ToArray()
        };
        return Fits(compact) ? compact : Preview(compact, 0);

        static bool Fits(LeadPage result) =>
            XueqiuBackgroundEntry.FitsPrivateFrame(WatchProtocol.Encode(new WatchReply { Leads = result }));

        static LeadPage Preview(LeadPage result, int limit) => result with
        {
            Rows = result.Rows.Select(post => post with
            {
                Summary = LimitText(post.Summary, limit),
                Content = LimitText(post.Content, limit)
            }).ToArray()
        };
    }

    private static DateTimeOffset BeijingTime(long seconds) =>
        DateTimeOffset.FromUnixTimeSeconds(seconds).ToOffset(TimeSpan.FromHours(8));
}
