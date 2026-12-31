using System.Text.Json;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Jobs;
using CRS.Worker.Abstractions;

internal static class XueqiuStockDirectoryChecks
{
    private const string Account = "1760673340";
    private static readonly Security Huayu = new("沪市", "600741", "华域汽车", "");
    private static readonly Security MainlandPingAn = new("沪市", "601318", "中国平安", "");
    private static readonly Security HongKongPingAn = new("港股", "02318", "中國平安", "");
    private static readonly Security Shipping = new("沪市", "601919", "中远海控", "");

    internal static Security[] SyntheticDirectory() => Enumerable.Range(0,8000)
        .Select(i=>new Security("沪市",(600000+i).ToString(),"样本证券"+i,"")).ToArray();

    internal static async Task RunAsync()
    {
        var moutai = new Security("沪市", "600519", "贵州茅台", "白酒");
        Check(WatchInput.Candidates("$茅台(SH600519)$", [moutai]).Single() == moutai &&
            moutai.DisplayCode == "600519.SH", "按代码采用贵州茅台的目录简称和标准代码");
        CheckStockPagePayloads();
        var synthetic = SyntheticDirectory();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var matcher = new StockNameMatcher(synthetic,[synthetic[0] with { Name="历史样本" }]);
        var mapped = watch.Elapsed.TotalMilliseconds;
        Check(matcher.WithCurrentName(synthetic[0] with { Name="旧称" })==synthetic[0] && !matcher.IndexReady,
            "八千条目录映射不依赖名称索引");
        watch.Restart();
        Check(matcher.Find("历史样本").Single().Security==synthetic[0] && matcher.IndexReady,"首次识别命中曾用名");
        var firstMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        Check(matcher.Find(synthetic[1].Name).Single().Security==synthetic[1],"再次识别复用名称索引");
        Console.WriteLine(FormattableString.Invariant($"8000 条目录映射 {mapped:F2} ms，首次名称识别 {firstMs:F2} ms，再次 {watch.Elapsed.TotalMilliseconds:F2} ms"));
        var same = new StockNameMatcher([Huayu,Huayu with {Code="600001"},Huayu with {Code="600002"}]);
        Check(!same.Find(Huayu.Name).Any(),"三只同名证券不能恢复为唯一命中");
        var raw = "<p>持股：<a title='quote' href='/S/SH600741'><b>华域汽车</b></a>、" +
            "<a href='https://xueqiu.com/S/02318?from=post'>中国平安</a>、" +
            "<a title=\"unrelated href='/S/SZ000001'\" href='https://example.com/S/SZ000001'>外部链接</a>" +
            "<!-- <a href='/S/SZ000001'>注释</a> --><a href='/12345/67890'>普通链接</a></p>";
        var parsed = XueqiuStockLinks.ToPlainText(raw, preserveLineBreaks: true);
        Check(WatchInput.StockTags(parsed).Select(x => x.Security.Key).SequenceEqual([Huayu.Key, HongKongPingAn.Key]) &&
            parsed.Contains("外部链接", StringComparison.Ordinal) && parsed.Contains("普通链接", StringComparison.Ordinal),
            "雪球证券链接保存代码，外部链接及注释不参与识别");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        var root = Path.Combine(Path.GetTempPath(), "CRS.XueqiuStockDirectory", Guid.NewGuid().ToString("N"));
        var context = new Context(root);
        var now = WatchProtocol.BeijingNow;
        var recent = now.AddDays(-1);
        var sources = new[] { Huayu, MainlandPingAn, HongKongPingAn, Shipping };
        Check(!new StockNameMatcher(sources).Find("华域汽车业务增长。").Any(), "普通语句中的名称子串不作为完整名单项");
        var post = new TimelinePost("899001", "持仓记录", "", "目前持股：华域汽车、中远海控、中国平安。华域汽车业务增长。", recent);
        using (var stored = new WatchStore(root, context.OpenDataKey()))
        {
            stored.SaveTimeline(Account, new("Read", recent, [post], 1), token);
            Check(Mentions(stored, Huayu).Total == 0, "目录更新前纯文字帖子未被归类");
        }

        var reads = 0;
        await using (var session = new XueqiuBackgroundEntry().CreateSession(context, null, _ =>
        {
            reads++;
            return Task.FromResult(sources);
        }))
        {
            await session.StartAsync(token);
            var update = await session.ExecuteAsync(XueqiuBackgroundEntry.StockDirectoryJobId, token);
            Check(update.Status == "Succeeded" && update.Checkpoint!.Contains("重新识别 1 篇"), "自动任务首次同步目录并补识别旧帖");
            Check((await session.ExecuteAsync(XueqiuBackgroundEntry.StockDirectoryJobId, token)).Status == "Succeeded" && reads == 1,
                "当天重复执行沿用已更新的目录");
        }

        var phases = new StartupProbe();
        using (var stored = new WatchStore(root, context.OpenDataKey(), phases))
        {
            Check(phases.Values.SequenceEqual([BackgroundStartupPhase.StorageDriver, BackgroundStartupPhase.StorageOpen,
                BackgroundStartupPhase.StorageIdentity, BackgroundStartupPhase.StorageReady, BackgroundStartupPhase.DirectoryRead,
                BackgroundStartupPhase.DirectoryDecode, BackgroundStartupPhase.DirectoryMap]), "完整库直接读取目录并上报分段耗时");
            Check(!stored.NameIndexReady,"重开目录只构建代码映射");
            Check(Mentions(stored, Huayu).Total == 1 && Mentions(stored, Shipping).Total == 1 &&
                Mentions(stored, MainlandPingAn).Total == 0 && Mentions(stored, HongKongPingAn).Total == 0,
                "历史帖按完整名称归类，A/H 同名留在原文，长句中的子串不误入清单");
            Check(!stored.NameIndexReady,"查看历史不创建正文索引");
            var newPost = new TimelinePost("899002", "", "", "<p>华域汽车</p><p>中远海控</p><a href='/S/02318'>平安</a>。", now);
            stored.SaveTimeline(Account, new("Read", now, [newPost], 1), token);
            Check(stored.NameIndexReady,"首次识别正文建立名称索引");
            Check(Mentions(stored, Huayu).Total == 2 && Mentions(stored, Shipping).Total == 2 &&
                Mentions(stored, HongKongPingAn).Total == 1 && Mentions(stored, MainlandPingAn).Total == 0,
                "新帖复用持久目录，链接里的港股代码优先且每帖去重");
            var index = new ReviewFilter(30) { StockKeys = [Huayu.Key, MainlandPingAn.Key, HongKongPingAn.Key],
                AsOf = DateOnly.FromDateTime(now.DateTime) };
            var hits = stored.Access(new("mention-index", index), "", token).MentionIndex!;
            Check(hits.Length == 2 && hits.All(h => h.People == 1 && h.Names.Length == 1) &&
                hits.Any(h => h.Key == Huayu.Key) && hits.Any(h => h.Key == HongKongPingAn.Key) &&
                stored.Access(new("mention-index", index with { AsOf = index.AsOf.Value.AddDays(-2) }), "", token)
                    .MentionIndex!.Length == 0, "跨市场批量提及按作者去重、排除无记录和截止日后帖子");
            var overview = stored.Access(new("overview", new(Search: HongKongPingAn.Name)), "", token).Overview!;
            var visibility = stored.Access(new("stock-visibility", new(Market: "港股")), "", token).StockVisibility!;
            Check(overview.Stocks is [{ Security: var listed }] && listed == HongKongPingAn &&
                visibility.Rows is [{ Security: var managed }] && managed == HongKongPingAn &&
                Mentions(stored, HongKongPingAn).Rows[0].Excerpt.Contains("平安(02318)"),
                "按市场和代码显示目录简称，原帖摘录保留作者用词");
            try
            {
                stored.SaveStockDirectory([.. sources, new("深市", "300001", "华域汽车", "")], now,
                    new CancellationToken(canceled: true));
                throw new InvalidOperationException("取消的回补被提交。");
            }
            catch (OperationCanceledException) { }
            Check(Mentions(stored, Huayu).Total == 2, "回补取消时保留已提交目录及索引");
            stored.SaveStockDirectory([Huayu with { Name = "华域新简称" }, .. sources.Skip(1)], now.AddDays(-1), token);
            Check(Mentions(stored, Huayu).Total == 2, "证券改名后仍可用历史简称归类旧帖");

            var posts = Enumerable.Range(0, 201).Select(i => new TimelinePost((900000 + i).ToString(), "", "",
                $"$分页样本(SH{620000 + i})$", now)).ToArray();
            stored.SaveTimeline(Account, new("Read", now, posts, 1), token);
            var range = new ReviewFilter { PagedAuthors = true, PublishedFrom = WatchProtocol.BeijingToday.AddDays(-6),
                PublishedBefore = WatchProtocol.BeijingToday.AddDays(1) };
            var full = stored.Access(new("leads", range), "", token).Leads!;
            var badge = stored.Access(new("leads", range with { LeadCountOnly = true }), "", token).Leads!;
            Check(badge.Total == full.Total && badge.Total > 0 && badge.AppliedPublishedFrom == full.AppliedPublishedFrom &&
                badge.AppliedPublishedBefore == full.AppliedPublishedBefore && badge.Login == full.Login &&
                badge.Rows.Length == 0 && badge.Authors.Length == 0 && badge.Coverage.Length == 0, "首屏消息计数匹配同范围消息页且不附带作者清单");
            var firstPage = new ReviewFilter(Market: "沪市", Search: "分页样本");
            var secondPage = firstPage with { Offset = 200 };
            var first = stored.Access(new("overview", firstPage), "", token).Overview!;
            var second = stored.Access(new("overview", secondPage), "", token).Overview!;
            Check(first.Stocks.Length == 200 && first.StockCount == 201 && second.Stocks.Length == 1 &&
                first.Stocks.All(row => row.Security.Key != second.Stocks[0].Security.Key),
                "股票清单每页 200 只，翻页没有重复");
            var management = stored.Access(new("stock-visibility", firstPage), "", token).StockVisibility!;
            var remaining = stored.Access(new("stock-visibility", secondPage), "", token).StockVisibility!;
            Check(management.Rows.Length == 200 && remaining.Rows.Length == management.Total - 200 &&
                !management.Rows.Select(row => row.Security.Key).Intersect(remaining.Rows.Select(row => row.Security.Key)).Any(),
                "股票显示设置每页 200 只，翻页没有重复");
        }

        await using (var session = new XueqiuBackgroundEntry().CreateSession(context, null,
            _ => Task.FromException<Security[]>(new HttpRequestException("fixture"))))
        {
            await session.StartAsync(token);
            Check((await session.ExecuteAsync(XueqiuBackgroundEntry.StockDirectoryJobId, token)).Status == "RetryDeferred",
                "目录来源暂不可用时请求重试");
            var filter = new ReviewFilter(Days: 30) { Security = Huayu };
            var reply = WatchProtocol.Decode<WatchReply>(await ((IBackgroundPrivateDataSession)session).AccessPrivateDataAsync(
                WatchProtocol.Encode(new WatchRequest("mentions", filter)), token));
            Check(reply.Mentions?.Total == 2, "来源故障继续使用上一版目录和索引");
        }
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "opinions.db"), Password = Convert.ToHexString(context.OpenDataKey()),
            Pooling = false, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite
        }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "DROP INDEX portfolio_time; DROP TABLE collection_frequency;";
            command.ExecuteNonQuery();
        }
        phases.Values.Clear();
        using (var repaired = new WatchStore(root, context.OpenDataKey(), phases))
            Check(phases.Values.Contains(BackgroundStartupPhase.StorageMigration), "同版本缺表和索引触发修复");
        phases.Values.Clear();
        using (var reopened = new WatchStore(root, context.OpenDataKey(), phases))
            Check(phases.Values.Contains(BackgroundStartupPhase.StorageReady), "修复持久化后跳过建表");
    }

    private sealed class StartupProbe : IBackgroundStartupDiagnostics
    {
        public List<BackgroundStartupPhase> Values { get; } = [];
        public void ReportStartup(BackgroundStartupPhase phase, long elapsedMilliseconds)
        {
            if (elapsedMilliseconds < 0) throw new InvalidOperationException();
            Values.Add(phase);
        }
    }

    private static void CheckStockPagePayloads()
    {
        var rows = Enumerable.Range(0, 200).Select(i => new StockSummary(
            new("沪市", (620000 + i).ToString(), new string('名', 50), new string('行', 27) + $"{i:D3}"),
            10, 10, 1000, 1000, WatchProtocol.BeijingNow) { Mentions = 1000 }).ToArray();
        var overview = new WatchOverview(rows, rows.Take(80).Select(row => row.Security.Industry).ToArray(), 200, 0,
            null, null, null);
        var visibility = new StockVisibilityPage(rows.Select(row => new StockVisibilityChange(row.Security, false)).ToArray(), 200);
        var overviewPayload = XueqiuBackgroundEntry.EncodeStockPage(new(Overview: overview));
        var visibilityPayload = XueqiuBackgroundEntry.EncodeStockPage(new() { StockVisibility = visibility });
        var firstOverview = WatchProtocol.Decode<WatchReply>(overviewPayload).Overview!;
        var firstVisibility = WatchProtocol.Decode<WatchReply>(visibilityPayload).StockVisibility!;
        Check(firstOverview.StockCount == 200 && firstOverview.Stocks.Length is > 0 and < 200 &&
            firstOverview.Stocks.SequenceEqual(rows.Take(firstOverview.Stocks.Length)) &&
            JsonEncodedText.Encode(overviewPayload).EncodedUtf8Bytes.Length <= 120 * 1024,
            "股票清单的超长页按顺序分批，保留总数");
        Check(firstVisibility.Total == 200 && firstVisibility.Rows.Length is > 0 and < 200 &&
            firstVisibility.Rows.SequenceEqual(visibility.Rows.Take(firstVisibility.Rows.Length)) &&
            JsonEncodedText.Encode(visibilityPayload).EncodedUtf8Bytes.Length <= 120 * 1024,
            "股票显示设置的超长页按顺序分批，保留总数");
    }

    internal static void VerifySamples(string mainland, string hongKong)
    {
        var a = StockDirectorySource.ParseMainland(File.ReadAllBytes(mainland));
        var h = StockDirectorySource.ParseHongKong(File.ReadAllBytes(hongKong), CancellationToken.None);
        var matcher = new StockNameMatcher([.. a, .. h]);
        var matches = matcher.Find("目前持股：华域汽车、中远海控、柳药集团、威孚高科、中创智领、重百集团、芭田股份、中原传媒、中国平安、中国太保、新华保险、华阳股份、潞安环能、山煤国际。")
            .Select(result => result.Security.Name).ToArray();
        Check(a.Any(x => x.Key == MainlandPingAn.Key) && h.Any(x => x.Key == HongKongPingAn.Key) &&
            matches.Contains("华域汽车") && !matches.Contains("中国平安"), "真实目录支持文字识别和 A/H 同名判定");
        Console.WriteLine($"目录样本 沪深 {a.Length} 条，香港 {h.Length} 条，原帖名称可唯一匹配 {matches.Length} 项");
        Console.WriteLine(string.Join("、", matches));
    }

    private static StockMentionPage Mentions(WatchStore store, Security stock) =>
        store.Access(new("mentions", new ReviewFilter(Days: 30) { Security = stock }), "", default).Mentions!;

    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    private sealed class Context(string directory) : IBackgroundHostContext
    {
        public string PluginId => WatchProtocol.PluginId;
        public string DataDirectory => directory;
        public byte[] OpenDataKey() => new byte[32];
    }
}
