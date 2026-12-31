using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Jobs;

internal static class XueqiuLargeAuthorChecks
{
    internal static void RunMonitorStates()
    {
        CheckAdaptiveSchedule();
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
        // 5 位手动重点作者不随时段调频，暂停作者不计。默认作者 HIS1963 按监控快照时刻的自动间隔计入。
        var frequency = CollectionFrequency.Default;
        var automaticMinutes = LargeAuthorSchedule.AutomaticMinutes(frequency.NormalMinutes, queued.SnapshotAt, frequency);
        var expectedDemand = 5 * 60.0 / frequency.HighMinutes + 60.0 / automaticMinutes;
        if (queued.SupplyPagesPerHour != CollectionFrequency.DefaultPagesPerHour || queued.DemandPagesPerHour is not { } demand ||
            Math.Abs(demand - expectedDemand) > 0.01)
            throw new Exception($"需求与额度估算不正确：snapshot={queued.SnapshotAt:O}, expected={expectedDemand}, demand={queued.DemandPagesPerHour}, supply={queued.SupplyPagesPerHour}");
        CheckPagesPerHour(Ask);
        Console.WriteLine("PASS collection monitor states, search, order, resume time and demand versus supply");
    }

    /// <summary>额度可配置、有上下限；旧桌面不带此字段保存时不重置已设置的额度。</summary>
    private static void CheckPagesPerHour(Func<WatchRequest, WatchReply> ask)
    {
        var current = ask(new("collection-frequency")).Frequency!;
        foreach (var bad in new[] { 59, 1201 })
        {
            // 存储层直接抛出校验异常，经 Worker 通道时再转换为错误回复。
            try { ask(new("collection-frequency-save", ChangeId: Guid.NewGuid()) { Frequency = current with { TimelinePagesPerHour = bad } }); }
            catch (ArgumentException) { continue; }
            throw new Exception($"每小时页数 {bad} 应被拒绝。");
        }
        ask(new("collection-frequency-save", ChangeId: Guid.NewGuid()) { Frequency = current with { TimelinePagesPerHour = 300 } });
        var saved = ask(new("collection-frequency")).Frequency!;
        if (saved.PagesPerHour != 300) throw new Exception("每小时页数未保存。");
        // 旧版桌面保存的 JSON 不含该字段，反序列化为 null。
        ask(new("collection-frequency-save", ChangeId: Guid.NewGuid()) { Frequency = saved with { TimelinePagesPerHour = null, HighMinutes = 20 } });
        var legacy = ask(new("collection-frequency")).Frequency!;
        if (legacy.PagesPerHour != 300 || legacy.HighMinutes != 20) throw new Exception("旧版保存覆盖了每小时页数。");
        var monitor = ask(new("collection-monitor") { MonitorFilter = new() }).Monitor!;
        if (monitor.SupplyPagesPerHour != 300) throw new Exception("监控未使用已保存的额度。");

        static void Wait(int pages, int rate, double elapsed, double expected)
        {
            var actual = typeof(XueqiuBackgroundEntry).Assembly.GetType("CRS.Plugins.XueqiuWatch.Jobs.XueqiuBackgroundEntry+Session")!
                .GetMethod("RateWait", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [pages, rate, TimeSpan.FromSeconds(elapsed)]) as TimeSpan?;
            if (actual?.TotalSeconds != expected) throw new Exception($"RateWait({pages},{rate},{elapsed}) 应为 {expected} 秒，实际 {actual}");
        }
        Wait(30, 900, 60, 60);    // 30 页 = 120 秒，已用 60 秒
        Wait(30, 300, 60, 300);   // 旧版等效速率：30 页 = 360 秒
        Wait(30, 1200, 70, 30);   // 已超出目标时长，取 Worker 最短 30 秒
        Wait(30, 600, 59.2, 121); // 向上取整
    }

    private static void CheckAdaptiveSchedule()
    {
        var path = Path.Combine(Path.GetTempPath(), "CRS.XueqiuAdaptive", Guid.NewGuid().ToString("N"));
        using var store = new WatchStore(path, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var now = new DateTimeOffset(2024, 12, 24, 16, 0, 0, TimeSpan.FromHours(8));
        var frequency = CollectionFrequency.Default;
        AuthorPriority?[] levels = [null, null, null, null, AuthorPriority.High, AuthorPriority.Normal, AuthorPriority.Low];
        var accounts = Enumerable.Range(0, levels.Length).Select(i => $"901000000{i}").ToArray();
        for (int i = 0; i < accounts.Length; i++)
        {
            var request = new WatchRequest("author-save", Author: new Author(accounts[i], $"调度{i}") { Priority = levels[i] },
                ChangeId: Guid.NewGuid());
            if (store.Access(request, WatchProtocol.Encode(request), CancellationToken.None).Error is not null)
                throw new Exception("调度夹具保存失败");
            TimelinePost[] posts = i switch
            {
                1 => [new("101", "", "", "", now.AddDays(-8))],
                2 => [],
                _ => [new("102", "", "", "", now.AddHours(-3)), new("103", "", "", "", now.AddHours(-1))]
            };
            store.SaveTimeline(accounts[i], new("Read", now, posts, 1,
                Backfill: new(now.AddDays(-40), 1, [], i != 3)), CancellationToken.None);
        }
        var intervals = store.AutomaticIntervals(now, frequency);
        if (intervals[accounts[0]].TotalMinutes != 15 || intervals[accounts[1]].TotalMinutes != 90 ||
            intervals[accounts[2]].TotalMinutes != 360 || accounts.Skip(4).Any(intervals.ContainsKey))
            throw new Exception("活跃、沉默或手动档位保护失败");
        var sources = store.TimelineSources().Where(a => accounts.Contains(a.Author.Account)).Reverse().ToArray();
        var attempted = accounts.ToDictionary(a => a, a => a == accounts[4] ? now.AddMinutes(-15) : now.AddHours(-10));
        var due = LargeAuthorSchedule.Due(sources, attempted, accounts[..4], now, frequency, intervals);
        if (due.Length != accounts.Length || due[0] != accounts[4] || due[1] != accounts[5] || due[^1] != accounts[6] ||
            store.OriginalPageQueue(now, 1, false).Single().Account != accounts[4])
            throw new Exception("手动重点必须先于超期、自动提频及待续作者，正文同序");
        if (LargeAuthorSchedule.AutomaticMinutes(60, now.AddHours(-6), frequency) != 30 ||
            LargeAuthorSchedule.AutomaticMinutes(60, now.AddHours(-4), frequency) != 60 ||
            LargeAuthorSchedule.AutomaticMinutes(60, now.AddHours(-14), frequency) != 120 ||
            LargeAuthorSchedule.AutomaticMinutes(60, now.AddDays(-2).AddHours(-6), frequency) != 60 ||
            !XueqiuBackgroundEntry.HistoryWindow(now.AddHours(-14)) || XueqiuBackgroundEntry.HistoryWindow(now.AddHours(-10)))
            throw new Exception("交易时段、午休、周末或凌晨调频错误");
        var pending = sources.Single(a => a.Author.Account == accounts[3]);
        if (LargeAuthorSchedule.Due([pending], new Dictionary<string, DateTimeOffset> { [accounts[3]] = now.AddMinutes(-6) },
                [], now, frequency, intervals).Length != 0) throw new Exception("历史回补错误地提前了实时复查");
        store.SaveTimeline(accounts[3], new("RateLimited", now, [], 0, TimeSpan.FromMinutes(10), 429,
            Backfill: pending.Backfill), CancellationToken.None, historyOnly: true);
        if (store.TimelineCompleted(accounts[3]) != now || store.ApiPause(WatchProtocol.BeijingNow)?.Status != 429)
            throw new Exception("历史受限必须保留实时基准并共享全局限流");
        Console.WriteLine("PASS 手动优先、动态调频、夜间窗口和历史限流");
        var mixed = Enumerable.Range(0, 1200).Select(i =>
            (new Author($"902000{i:D4}", $"模拟{i}") { Priority = i >= 1192 ? AuthorPriority.High : null },
             (DateTimeOffset?)now.AddHours(-3), (AuthorBackfill?)null)).ToArray();
        var high = mixed.TakeLast(8).Select(x => x.Item1.Account).ToArray();
        var backlog = mixed.Take(1192).Select(x => x.Item1.Account).ToArray();
        var last = mixed.ToDictionary(x => x.Item1.Account, x => x.Item1.Priority is null ? now.AddHours(-3) : now);
        var boosted = backlog.ToDictionary(a => a, _ => TimeSpan.FromMinutes(15));
        var early = LargeAuthorSchedule.Due(mixed, last, backlog, now.AddMinutes(14), frequency, boosted);
        var next = LargeAuthorSchedule.Due(mixed, last, backlog, now.AddMinutes(15), frequency, boosted);
        if (early.Length != 1192 || early.Intersect(high).Any() || next.Distinct().Count() != 1200 ||
            !next.Take(8).SequenceEqual(high)) throw new Exception("大名单积压时重点顺序或到期时间不正确");
        Console.WriteLine("PASS 1200 位作者调度，8 位手动重点到期后全部排在 1192 位积压的自动提频作者前");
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
