using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Jobs;
using CRS.Worker.Abstractions;

internal static class XueqiuStockDirectoryChecks
{
    private const string Account = "1556808774";
    private static readonly Security Huayu = new("沪市", "600741", "华域汽车", "");
    private static readonly Security MainlandPingAn = new("沪市", "601318", "中国平安", "");
    private static readonly Security HongKongPingAn = new("港股", "02318", "中國平安", "");
    private static readonly Security Shipping = new("沪市", "601919", "中远海控", "");

    internal static async Task RunAsync()
    {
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

        using (var stored = new WatchStore(root, context.OpenDataKey()))
        {
            Check(Mentions(stored, Huayu).Total == 1 && Mentions(stored, Shipping).Total == 1 &&
                Mentions(stored, MainlandPingAn).Total == 0 && Mentions(stored, HongKongPingAn).Total == 0,
                "历史帖按完整名称归类，A/H 同名留在原文，长句中的子串不误入清单");
            var newPost = new TimelinePost("899002", "", "", "<p>华域汽车</p><p>中远海控</p><a href='/S/02318'>中国平安</a>。", now);
            stored.SaveTimeline(Account, new("Read", now, [newPost], 1), token);
            Check(Mentions(stored, Huayu).Total == 2 && Mentions(stored, Shipping).Total == 2 &&
                Mentions(stored, HongKongPingAn).Total == 1 && Mentions(stored, MainlandPingAn).Total == 0,
                "新帖复用持久目录，链接里的港股代码优先且每帖去重");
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
