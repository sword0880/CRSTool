using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Jobs;

internal static class XueqiuLargeAuthorChecks
{
    internal static void Run()
    {
        var path = Path.Combine(Path.GetTempPath(), "CRS.XueqiuLargeAuthors", Guid.NewGuid().ToString("N"));
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        using var store = new WatchStore(path, key);
        var now = WatchProtocol.BeijingNow;
        WatchReply Ask(WatchRequest request) => store.Access(request, WatchProtocol.Encode(request), CancellationToken.None);
        void Save(Author a) => Ask(new("author-save", Author: a, ChangeId: Guid.NewGuid()));
        for (var i = 1; i < WatchProtocol.MaximumAuthors; i++)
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
            all.AddRange(page.Authors); results.AddRange(page.Coverage);
            if (page.NextOffset is null) break;
            if (page.NextOffset <= offset) throw new Exception("分页未前进。");
            offset = page.NextOffset.Value;
        }
        if (all.Count != 2000 || all.Select(a => a.Account).Distinct().Count() != 2000 || results.Count != 2000 || !results.Select(r => r.Account).SequenceEqual(all.Select(a => a.Account)))
            throw new Exception("2000 位作者及采集状态分页存在丢失或重复。");
        var rejected = false;
        try { Save(new("9999999999", "超限")); } catch (ArgumentException) { rejected = true; }
        if (!rejected) throw new Exception("超过 2000 位作者仍可新增。");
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
        if (!LargeAuthorSchedule.Due(fixture, attempted, [], now.AddHours(2)).SequenceEqual(["100"]) ||
            !LargeAuthorSchedule.Due(fixture, attempted, [], now.AddHours(13)).SequenceEqual(["100", "200", "300"]) ||
            !LargeAuthorSchedule.Due(fixture, attempted, ["300"], now.AddMinutes(6)).SequenceEqual(["300"]))
            throw new Exception("优先级到期或续采规则不正确。");
        // Populate 800 distinct authors with a real tagged post rather than synthetic response rows.
        var stock = new Security("深市", "002192", "融捷股份", "");
        foreach (var source in sources.Take(800))
            store.SaveTimeline(source.Author.Account, new("Read", WatchProtocol.BeijingNow,
                [new("12345", "", "", "$融捷股份(SZ002192)$", WatchProtocol.BeijingNow)], 1), CancellationToken.None);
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
        Console.WriteLine("雪球大名单验证通过：2000 位账户保存、IPC 分页、采集状态、容量门禁、优先级和旧客户端兼容。");
    }
}
