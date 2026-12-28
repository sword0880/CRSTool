using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Jobs;

internal static class XueqiuLargeAuthorChecks
{
    internal static void RunMonitorStates()
    {
        var path = Path.Combine(Path.GetTempPath(), "CRS.XueqiuMonitor", Guid.NewGuid().ToString("N"));
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        using var store = new WatchStore(path, key);
        var now = WatchProtocol.BeijingNow;
        WatchReply Ask(WatchRequest request) => store.Access(request, WatchProtocol.Encode(request), CancellationToken.None);
        Ask(new("collection-frequency-save", ChangeId: Guid.NewGuid()) { Frequency = CollectionFrequency.Default with { NewAuthorHistoryDays = 45 } });
        for (var i = 1; i <= 6; i++)
            Ask(new("author-save", Author: new Author((9000000000L + i).ToString(), $"监控作者{i}", Active: i != 5) { Priority = AuthorPriority.High }, ChangeId: Guid.NewGuid()));
        for (var i = 1; i <= 4; i++)
            store.SaveTimeline((9000000000L + i).ToString(), new("Read", now, [], 1, Backfill: new(now, 1, [], true)), CancellationToken.None);
        store.SaveTimeline("9000000004", new("AccessRestricted", now, [], 0, TimeSpan.FromMinutes(30), 405), CancellationToken.None);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        { DataSource = Path.Combine(path, "opinions.db"), Password = Convert.ToHexString(key), Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE author_timeline SET observed=$wait WHERE account='9000000002'; UPDATE author_timeline SET observed=$late WHERE account='9000000003';";
            command.Parameters.AddWithValue("$wait", now.AddMinutes(-16).ToUnixTimeSeconds());
            command.Parameters.AddWithValue("$late", now.AddMinutes(-21).ToUnixTimeSeconds());
            command.ExecuteNonQuery();
        }
        var page = Ask(new("collection-monitor") { MonitorFilter = new(Search: "监控作者") }).Monitor!;
        var states = page.Rows.ToDictionary(r => r.Account, r => r.State);
        CollectionState[] expected = [CollectionState.Normal, CollectionState.Waiting, CollectionState.Delayed, CollectionState.Abnormal, CollectionState.Paused, CollectionState.Backfill];
        if (page.Total != 6 || !expected.SequenceEqual(Enumerable.Range(1, 6).Select(i => states[(9000000000L + i).ToString()])) || page.Rows[0].State != CollectionState.Abnormal)
            throw new Exception("采集监控状态分类或异常优先排序不正确：" + string.Join(',', states));
        var request = new WatchRequest("collection-monitor") { MonitorFilter = new(Search: "9000000001", State: CollectionState.Running) };
        if (store.Access(request, WatchProtocol.Encode(request), CancellationToken.None, "9000000001").Monitor!.Rows.Single().State != CollectionState.Running)
            throw new Exception("运行中状态不正确。");
        store.SaveTimelineBatch(new Queue<string>(["9000000001","9000000001"]), now.AddMinutes(30));
        var queued = Ask(new("collection-monitor") { MonitorFilter = new(Search: "9000000001") }).Monitor!;
        if (queued.Total != 1 || queued.Rows.Single().EligibleAt < now.AddMinutes(29)) throw new Exception("监控未考虑批次等待或重复队列。");
        Console.WriteLine("PASS collection monitor states, search, order and resume time");
    }

    internal static void Run()
    {
        RunMonitorStates();
        var path = Path.Combine(Path.GetTempPath(), "CRS.XueqiuLargeAuthors", Guid.NewGuid().ToString("N"));
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        using var store = new WatchStore(path, key);
        var now = WatchProtocol.BeijingNow;
        WatchReply Ask(WatchRequest request) => store.Access(request, WatchProtocol.Encode(request), CancellationToken.None);
        void Save(Author a) => Ask(new("author-save", Author: a, ChangeId: Guid.NewGuid()));
        const int authorCount = 2101;
        for (var i = 1; i < authorCount; i++)
            Save(new Author((9000000000L + i).ToString(), new string('测', 35) + i.ToString("D4"), new string('注', 80), Active: i % 10 != 0)
            { Group = new string('组', 30), Priority = (AuthorPriority)(i % 3) });
        var all = new List<Author>();
        var results = new List<AuthorCoverage>();
        var offset = 0;
        while (true)
        {
            var reply = Ask(new("author-directory", new(Offset: offset) { IncludeCoverage = true }));
            if (!XueqiuBackgroundEntry.FitsPrivateFrame(WatchProtocol.Encode(reply))) throw new Exception("作者分页超出 IPC 帧。");
            var page = reply.AuthorDirectory!;
            var narrow = WatchProtocol.EncodeDirectory(page);
            var legacy = WatchProtocol.Decode<WatchReply>(narrow).AuthorDirectory;
            var upgraded = WatchProtocol.DecodeDirectory(WatchProtocol.Encode(reply)).AuthorDirectory;
            foreach (var read in new[] { legacy, upgraded })
                if (read == null || !read.Authors.SequenceEqual(page.Authors) ||
                    !read.Coverage.SequenceEqual(page.Coverage) || read.NextOffset != page.NextOffset)
                    throw new Exception("新旧目录协议交叉读取失败");
            all.AddRange(page.Authors); results.AddRange(page.Coverage);
            if (page.NextOffset is null) break;
            if (page.NextOffset <= offset) throw new Exception("分页未前进。");
            offset = page.NextOffset.Value;
        }
        if (all.Count != authorCount || all.Select(a => a.Account).Distinct().Count() != authorCount || results.Count != authorCount || !results.Select(r => r.Account).SequenceEqual(all.Select(a => a.Account)))
            throw new Exception("2101 位作者及采集状态分页存在丢失或重复。");
        if (WatchProtocol.DecodeDirectory(WatchProtocol.Encode(new WatchReply(Error: "busy"))).Error != "busy")
            throw new Exception("目录错误不能解释成空作者列表");
        Console.WriteLine("PASS 新旧目录协议、采集状态、游标和错误兼容");
        var compact = Ask(new("leads", new() { PagedAuthors = true }));
        if (compact.Leads is not { Authors.Length: 0, Coverage.Length: 0 } || !XueqiuBackgroundEntry.FitsPrivateFrame(WatchProtocol.Encode(compact)))
            throw new Exception("消息正文与作者目录未分离。");
        var sources = store.TimelineSources();
        if (sources.Length != all.Count(a => a.Active && !a.Archived)) throw new Exception("调度来源未过滤暂停作者。");
        var due = LargeAuthorSchedule.Due(sources, new Dictionary<string, DateTimeOffset>(), [], WatchProtocol.BeijingNow.AddMinutes(1));
        if (due.Length != sources.Length || due.Distinct().Count() != sources.Length) throw new Exception("初始调度存在漏项。");
        var fixture = new[] { (new Author("100", "重点") { Priority = AuthorPriority.High }, (DateTimeOffset?)now, (AuthorBackfill?)null),
            (new Author("200", "普通"), (DateTimeOffset?)now, (AuthorBackfill?)null), (new Author("300", "低活跃") { Priority = AuthorPriority.Low }, (DateTimeOffset?)now, (AuthorBackfill?)null) };
        var attempted = fixture.ToDictionary(a => a.Item1.Account, _ => now);
        if (LargeAuthorSchedule.Due(fixture, attempted, [], now.AddMinutes(14)).Length != 0 ||
            !LargeAuthorSchedule.Due(fixture, attempted, [], now.AddMinutes(15)).SequenceEqual(["100"]) ||
            !LargeAuthorSchedule.Due(fixture, attempted, [], now.AddMinutes(60)).SequenceEqual(["100", "200"]) ||
            !LargeAuthorSchedule.Due(fixture, attempted, [], now.AddMinutes(90)).SequenceEqual(["100", "200", "300"]) ||
            !LargeAuthorSchedule.Due(fixture, attempted, ["300"], now.AddMinutes(6)).SequenceEqual(["300"]))
            throw new Exception("优先级到期或续采规则不正确。");
        // Populate 800 distinct authors with a real tagged post rather than synthetic response rows.
        var stock = new Security("深市", "002192", "融捷股份", "");
        foreach (var source in sources.Take(800))
            store.SaveTimeline(source.Author.Account, new("Read", WatchProtocol.BeijingNow,
                [new("12345", "", "", "$融捷股份(SZ002192)$", WatchProtocol.BeijingNow)], 1), CancellationToken.None);
        // Monitor summaries cover the entire list; only the requested page crosses IPC.
        var monitor = Ask(new("collection-monitor") { MonitorFilter = new(PageSize: 0) }).Monitor!;
        if (monitor.Rows.Length != 0 || monitor.Total != authorCount || monitor.Counts.Sum(c => c.Count) != authorCount ||
            monitor.Counts.Single(c => c.State == CollectionState.Paused).Count != all.Count(a => !a.Active) || !monitor.PriorityScheduling)
            throw new Exception("采集监控汇总与观察名单不一致。");
        var monitorAccounts = new HashSet<string>();
        for (var monitorOffset = 0; monitorOffset < authorCount;)
        {
            var reply = Ask(new("collection-monitor") { MonitorFilter = new(Offset: monitorOffset, PageSize: 200) });
            var part = reply.Monitor!;
            if (part.Total != authorCount || part.Rows.Length is < 1 or > 200 || !XueqiuBackgroundEntry.FitsPrivateFrame(WatchProtocol.Encode(reply)) ||
                part.Rows.Any(row => !monitorAccounts.Add(row.Account)))
                throw new Exception("采集监控大名单分页重复、遗漏或 IPC 超限。");
            monitorOffset += part.Rows.Length;
        }
        if (monitorAccounts.Count != authorCount) throw new Exception("采集监控分页未覆盖全部作者。");
        var known = sources.First().Author;
        var knownPage = Ask(new("collection-monitor") { MonitorFilter = new(Search: known.Account) }).Monitor!;
        var knownRow = knownPage.Rows.Single();
        if (knownPage.Total != 1 || knownRow.Account != known.Account || knownRow.TodayCount != 1 || knownRow.LastSucceeded is null || knownRow.LastAttempt is null)
            throw new Exception("采集监控搜索、今日条数或时间不正确。");
        store.SaveTimeline(known.Account, new("RateLimited", now, [], 0, TimeSpan.FromMinutes(10), 429), CancellationToken.None);
        var abnormal = Ask(new("collection-monitor") { MonitorFilter = new(Search: known.Account, State: CollectionState.Abnormal) }).Monitor!.Rows.Single();
        if (abnormal.LastSucceeded != knownRow.LastSucceeded || abnormal.HttpStatus != 429 || abnormal.RetryAt is null)
            throw new Exception("采集失败覆盖了最近成功时间或丢失诊断信息。");
        var runtime = new WatchRequest("collection-monitor") { MonitorFilter = new(Search: known.Account, State: CollectionState.Running) };
        if (store.Access(runtime, WatchProtocol.Encode(runtime), CancellationToken.None, known.Account).Monitor!.Rows.Single().State != CollectionState.Running)
            throw new Exception("采集中状态未反映实际运行作者。");
        var byPriority = Ask(new("collection-monitor") { MonitorFilter = new(Priority: AuthorPriority.High) }).Monitor!;
        if (byPriority.Total != all.Count(a => a.Priority == AuthorPriority.High) || byPriority.Rows.Any(r => r.Priority != AuthorPriority.High))
            throw new Exception("采集监控优先级筛选不正确。");
        Console.WriteLine("采集监控验证通过：汇总、2101 作者分页、搜索、状态筛选、优先级和最近成功时间。");
        var mentionFilter = new ReviewFilter(Security: stock) { PagedAuthors = true, MentionPageSize = 20 };
        var preview = Ask(new("mentions", mentionFilter));
        if (preview.Mentions is not { AuthorCountTotal: 800, AuthorCounts.Length: 5 } || !XueqiuBackgroundEntry.FitsPrivateFrame(WatchProtocol.Encode(preview)))
            throw new Exception("大名单股票作者统计未正确折叠。");
        var mentions = new List<AuthorMentionCount>();
        for (var pageOffset = 0; pageOffset < 800; pageOffset += WatchProtocol.MentionAuthorPageSize)
        {
            var part = Ask(new("mention-authors", mentionFilter with { Offset = pageOffset }));
            if (!XueqiuBackgroundEntry.FitsPrivateFrame(WatchProtocol.Encode(part))) throw new Exception("作者统计分页超限。");
            mentions.AddRange(part.Mentions!.AuthorCounts!);
        }
        if (mentions.Count != 800 || mentions.Select(a => a.Account).Distinct().Count() != 800 || mentions.Any(a => a.Count != 1))
            throw new Exception("股票作者统计分页重复或遗漏。");
        var high = all.First(a => a.Priority == AuthorPriority.High);
        Save(high with { Priority = null, Note = "旧客户端编辑" });
        var edited = Ask(new("author-directory", new(Account: high.Account))).AuthorDirectory!.Authors.Single();
        if (edited.Priority != AuthorPriority.High) throw new Exception("旧客户端编辑丢失作者优先级。");
        Console.WriteLine("雪球大名单验证通过：2101 位账户保存、IPC 分页、采集状态、优先级和旧客户端兼容。");
    }
}
