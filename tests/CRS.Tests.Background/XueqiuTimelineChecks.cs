using System.Text.Json;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Jobs;
using CRS.Worker.Abstractions;
using Microsoft.Data.Sqlite;

internal static class XueqiuTimelineChecks
{
    private const string Primary = "1760673340";
    private const string ApiOnly = "9000000001";

    internal static async Task RunNicknamesAsync()
    {
        static string? Verify(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return XueqiuPostApi.VerifiedNickname(doc.RootElement, ApiOnly);
        }
        const string valid = """{"user_id":9000000001,"user":{"id":"9000000001","screen_name":"合成昵称"}}""";
        Check(Verify($"[{valid}]") == "合成昵称" &&
            Verify($"[{valid},{valid.Replace("合成昵称","不同名称")}]") == null &&
            Verify("[" + valid.Replace(":9000000001",":1234567") + "]") == null &&
            Verify("[" + valid.Replace("合成昵称",new string('x',41)) + "]") == null,
            "昵称来源核对账号、长度与冲突");

        var directory = Path.Combine(Path.GetTempPath(), "CRS.Nicknames", Guid.NewGuid().ToString("N"));
        var context = new FixtureContext(directory);
        var api = new TimelineFixture { Nickname = "合成昵称" };
        var route = new System.Net.WebProxy("http://127.0.0.1:1234");
        await using var session = new XueqiuBackgroundEntry().CreateSession(context, (proxy,cookie) =>
        {
            Check(proxy == route && cookie?.Contains("fixture-access") == true, "使用计划线路及内部登录态");
            return api;
        });
        await session.StartAsync(default);
        async Task<WatchReply> Ask(WatchRequest request) => WatchProtocol.Decode<WatchReply>(
            await ((IBackgroundPrivateDataSession)session).AccessPrivateDataAsync(WatchProtocol.Encode(request), default));
        async Task<WatchReply> Lookup() => WatchProtocol.Decode<WatchReply>(
            await ((IRoutedPrivateReadSession)session).ReadViaJobRouteAsync(WatchProtocol.LeadJobId,
                WatchProtocol.Encode(new WatchRequest("author-nickname",new(Account:ApiOnly))), route, default));
        Check((await Lookup()).Error != null && api.Calls == 0, "未登录不请求");
        await Ask(new("login-save"){Login=new(){Cookie="Cookie: xq_a_token=fixture-access; xq_is_login=1; u=25; xq_r_token=fixture-refresh"}});
        Check((await Lookup()).Authors is [{ Name:"合成昵称",Active:false }] &&
            (await Lookup()).Error != null && api.Calls == 1 &&
            (await Ask(new("authors"))).Authors!.All(a=>a.Account!=ApiOnly), "限速且预览不新增作者");
        Check((await Ask(new("author-save",Author:new(ApiOnly,ApiOnly){AwaitingNickname=true,Group="原组"},
            ChangeId:Guid.NewGuid()))).Error == null, "仅 ID 导入");
        using var store = new WatchStore(directory,context.OpenDataKey());
        Check(store.IsActiveAuthor(ApiOnly,out var pending) && pending && store.IsActiveAuthor(Primary,out var known)
            && !known && !store.IsActiveAuthor("9999999999"), "只向仍在等待昵称的活动作者回填");
        Check(store.CompleteNickname(ApiOnly,"合成昵称") && !store.CompleteNickname(ApiOnly,"覆盖") &&
            !store.CompleteNickname(Primary,"覆盖"), "只补一次，不覆盖自定义名称");
        Check((await Ask(new("authors"))).Authors!.Single(a=>a.Account==ApiOnly)
            is { Name:"合成昵称",Group:"原组",AwaitingNickname:false }, "回填保留分组");
        Console.WriteLine("PASS 作者昵称来源、线路、限速和回填");
    }

    internal static async Task RunAsync()
    {
        Check(!XueqiuApiFailure.IsGlobalPause(405, new(XueqiuFailureKind.Restricted, 405)) &&
            XueqiuApiFailure.IsGlobalPause(405, new(XueqiuFailureKind.Restricted, 405, FromSession: true)) &&
            XueqiuApiFailure.IsGlobalPause(429) && XueqiuApiFailure.IsGlobalPause(567),
            "接口 405 只局部暂停，共享匿名会话入口 405 与 429/567 仍全局暂停");
        CheckPublishedDateFilter();
        RunAuthorArchiveTransactionChecks();
        await RunAuthorRemovalStopsCollectionAsync();
        await RunRemovalDuringActiveScanStopsNextPageAsync();
        await RunEndpointPauseAsync();
        await RunTimelineBatchAsync();
        await RunConfiguredFrequencyAsync();
        await RunIncrementalContinuationAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = deadline.Token;
        var directory = Path.Combine(Path.GetTempPath(), "CRS.XueqiuTimeline", Guid.NewGuid().ToString("N"));
        var context = new FixtureContext(directory);
        var api = new TimelineFixture();
        string? appliedCookie = null;
        await using var session = new XueqiuBackgroundEntry().CreateSession(context, (_, cookie) =>
        {
            appliedCookie = cookie;
            return api;
        });
        await session.StartAsync(token);
        async Task<WatchReply> Ask(WatchRequest request) => WatchProtocol.Decode<WatchReply>(
            await ((IBackgroundPrivateDataSession)session).AccessPrivateDataAsync(WatchProtocol.Encode(request), token));
        async Task Save(Author author) =>
            Check((await Ask(new("author-save", Author: author, ChangeId: Guid.NewGuid()))).Error is null, "作者配置已保存");
        Task<BackgroundJobResult> Run() => session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        async Task<LeadPage> Leads(string account) => (await Ask(new("leads", new(Account: account)))).Leads!;
        DateTimeOffset? Completed()
        {
            using var store = new WatchStore(directory, context.OpenDataKey());
            return store.TimelineCompleted(Primary);
        }

        var seededAuthors = (await Ask(new("authors"))).Authors!;
        Check(seededAuthors is [{ Account: Primary, Name: "HIS1963", Active: true, Archived: false }],
            "新安装默认观察名单只初始化 HIS1963");
        await Save(new(ApiOnly, "API辅助作者"));

        const string fixtureCookie = "Cookie: xq_a_token=fixture-access; xq_is_login=1; u=25; xq_r_token=fixture-refresh";
        var savedLogin = await Ask(new("login-save") { Login = new() { Cookie = fixtureCookie } });
        Check(savedLogin.Login?.UpdatedAt is not null && !WatchProtocol.Encode(savedLogin).Contains("fixture-access", StringComparison.Ordinal),
            "保存结果只返回登录状态，不回显 Cookie");
        Check((await Ask(new("browser-cookie"))).BrowserSession?.Cookie == "xq_a_token=fixture-access; xq_is_login=1; u=25" &&
            !(await ((IBackgroundPrivateDataSession)session).AccessPrivateDataAsync("""{"operation":"login-status"}""", token))
                .Contains("fixture-access", StringComparison.Ordinal),
            "只有原帖浏览器专用请求才读取最少登录字段");
        var rejectedLogin = await Ask(new("login-save") { Login = new() { Cookie = fixtureCookie + "\r\nX-Test: injected" } });
        Check(rejectedLogin.Error is not null, "拒绝多行 Cookie 输入");
        Check((await Run()).Status == "Succeeded", "直接通过雪球 API 读取观察名单作者");
        Check(appliedCookie == "xq_a_token=fixture-access; xq_is_login=1; u=25", "任务使用加密保存的最少登录字段");
        var first = await Leads(Primary);
        Check(first.Total == 2 && first.Rows.All(post => post.OriginalPageTimeVerified) && first.TimelineSupported &&
            first.Coverage.Single(c => c.Account == Primary).Timeline is { State: "Read", Pages: 2, Matches: 2 },
            "短页后继续翻页，置顶重复项去重，记录 API 的已核实时点");
        Check((await Leads(ApiOnly)).Total == 1, "启用作者均可通过 API 发现新帖");
        var completed = Completed();
        Check(completed is not null, "已完成轮次持久化增量基准");

        api.Round = 2;
        Check((await Run()).Status == "Succeeded", "API 分页失败时保留已读取的动态");
        var partial = await Leads(Primary);
        var newest = partial.Rows.Single(post => post.Url.EndsWith("/123", StringComparison.Ordinal));
        Check(partial.Total == 3 && newest.OriginalPageTimeVerified &&
            newest.Title == "雪球标题" && newest.PublishedAt == api.NewPostTime.ToOffset(TimeSpan.FromHours(8)),
            "API 部分读取保留已取得的原帖，不依赖外部 RSS 补充");
        Check(partial.Coverage.Single(c => c.Account == Primary).Timeline is { State: "Unavailable", Pages: 1 } &&
            Completed() == completed, "翻页失败保存先前页，增量基准在失败时保持");

        api.Round = 3;
        Check((await Run()) is { Status: "RetryDeferred", RetryAfter: not null },
            "雪球 API 限流后按服务端重试时间退避");
        var calls = api.Calls;
        await session.StopAsync(token);
        await session.StartAsync(token);
        appliedCookie = null;
        Check((await Run()).Status == "RetryDeferred" && api.Calls == calls &&
            (await Leads(Primary)).Total == 3, "重启后遵守 API 退避并保留历史线索");
        Check(appliedCookie == "xq_a_token=fixture-access; xq_is_login=1; u=25", "重启后重新读取加密保存的登录凭据");

        using (var store = new WatchStore(directory, context.OpenDataKey()))
        {
            var probeTime = WatchProtocol.BeijingNow;
            store.SaveTimeline(Primary, new("Unavailable", probeTime, [], 0), token);
            // 独立动态退避到期时才执行单页恢复探测。全局限流本身不创建独立退避。
            store.PauseEndpoint(XueqiuEndpoint.Timeline, probeTime.AddMinutes(-1),
                new(XueqiuFailureKind.Restricted, 405));
        }
        api.Round = 4;
        var detailCalls = api.DetailCalls;
        var restricted = await Run();
        Check(restricted is { Status: "RetryDeferred", RetryAfter.TotalMinutes: 30 } &&
            restricted.Checkpoint?.Contains("HTTP 405", StringComparison.Ordinal) == true &&
            api.Calls == calls + 1 && api.DetailCalls == detailCalls + 1 && Completed() == completed,
            $"作者动态 API 的 HTTP 405 仅暂停动态接口并保留增量基准" +
            $"（结果 {restricted.Status}，等待 {restricted.RetryAfter}，动态请求 {api.Calls - calls}，" +
            $"原帖请求 {api.DetailCalls - detailCalls}，增量基准是否保留 {Completed() == completed}，检查点 {restricted.Checkpoint}）");
        var statusBeforeClear = (await Ask(new("login-status"))).Login;
        Check(statusBeforeClear is { RestrictedUntil: null, HttpStatus: null, TimelineHttpStatus: 405,
                TimelineRestrictedUntil: not null },
            "单接口 HTTP 405 不再被错误展示为全局暂停");
        using (var store = new WatchStore(directory, context.OpenDataKey()))
        {
            var detailTime = WatchProtocol.BeijingNow;
            var pending = store.OriginalPageQueue(detailTime, 1).Single();
            var failure = new XueqiuApiFailure(XueqiuFailureKind.Restricted, 405);
            store.SaveOriginalPage(pending, new("AccessRestricted", HttpStatus: 405, Failure: failure), detailTime, token);
            store.PauseEndpoint(XueqiuEndpoint.Original, detailTime.Add(XueqiuApiFailure.EndpointDelay), failure);
        }
        var independent = (await Ask(new("login-status"))).Login;
        Check(independent is { RestrictedUntil: null, HttpStatus: null, TimelineHttpStatus: 405,
                OriginalHttpStatus: 405, OriginalRestrictedUntil: not null } &&
            independent.TimelineRestrictedUntil == statusBeforeClear!.TimelineRestrictedUntil,
            "原帖详情 API 的 405 单独登记暂停，动态接口原有退避不变");
        var cleared = (await Ask(new("login-clear"))).Login;
        Check(cleared is { UpdatedAt: null, RestrictedUntil: null, HttpStatus: null,
                TimelineHttpStatus: 405, OriginalHttpStatus: 405, OriginalRestrictedUntil: not null } &&
            (await Ask(new("browser-cookie"))).BrowserSession is null,
            "清除凭据不抹除接口诊断，且原帖 405 不转成全局暂停");
        await session.StopAsync(token);
        await session.StartAsync(token);
        Check((await Run()).Status == "RetryDeferred" && api.Calls == calls + 1 &&
            api.DetailCalls == detailCalls + 1 && appliedCookie is null,
            "插件重启后不再读取已清除凭据，HTTP 405 的暂停期限仍生效");

        using (var store = new WatchStore(directory, context.OpenDataKey()))
        {
            var text = new string('长', 2500);
            var posts = Enumerable.Range(200, WatchProtocol.LeadsPerPage).Select(id =>
                new TimelinePost(id.ToString(), "长帖", text, text, api.NewPostTime)).ToArray();
            store.SaveTimeline(ApiOnly, new("Read", WatchProtocol.BeijingNow, posts, 2), token);
        }
        var dense = await Leads(ApiOnly);
        var framed = JsonEncodedText.Encode(WatchProtocol.Encode(new WatchReply { Leads = dense })).EncodedUtf8Bytes.Length;
        Check(dense.Rows.Length == WatchProtocol.LeadsPerPage && framed <= 120 * 1024,
            "长帖密集时预览适配双层管道，仍返回完整的一页线索");

        var authorRows = (await Ask(new("authors"))).Authors!;
        var groupedAuthor = authorRows.Single(author => author.Account == ApiOnly);
        var groupedFilter = new ReviewFilter { AuthorGroup = "港股观察" };
        await Save(groupedAuthor with { Group = " 港股观察 " });
        await session.StopAsync(token);
        await session.StartAsync(token);
        var grouped = (await Ask(new("leads", groupedFilter))).Leads!;
        var nextGrouped = (await Ask(new("leads", groupedFilter with { Offset = WatchProtocol.LeadsPerPage }))).Leads!;
        var ungrouped = (await Ask(new("leads", new ReviewFilter { AuthorGroup = "" }))).Leads!;
        Check(grouped.Total == dense.Total && grouped.Rows.Length == WatchProtocol.LeadsPerPage &&
            nextGrouped.Total == grouped.Total && nextGrouped.Rows is [{ Account: ApiOnly }] &&
            grouped.Rows.All(row => row.Account == ApiOnly) &&
            ungrouped.Total == partial.Total && ungrouped.Rows.All(row => row.Account == Primary) &&
            (await Ask(new("leads", groupedFilter with { Account = Primary }))).Leads?.Total == 0 &&
            (await Ask(new("leads"))).Leads?.Total == dense.Total + partial.Total,
            "分组可与作者组合筛选，先筛选再计数和分页，旧作者归入未分组");
        var storedGroup = grouped.Authors.Single(author => author.Account == ApiOnly);
        await Save(storedGroup with { Group = null, Note = "旧版客户端编辑" });
        Check((await Ask(new("leads", groupedFilter))).Leads?.Total == dense.Total,
            "省略分组字段的旧客户端编辑保留已有分组");
        await Save(storedGroup with { Revision = storedGroup.Revision + 1, Group = "" });
        Check((await Ask(new("leads", groupedFilter))).Leads?.Total == 0 &&
            (await Ask(new("leads", new ReviewFilter { AuthorGroup = "" }))).Leads?.Total == dense.Total + partial.Total,
            "清空分组后历史消息随作者移入未分组");

        var time = WatchProtocol.BeijingNow.AddHours(-1);
        const string mentionId = "890";
        var mentionUrl = $"https://xueqiu.com/{ApiOnly}/{mentionId}";
        var mobile = new Security("港股", "00941", "中国移动", "");
        var rongjie = new Security("深市", "002192", "融捷股份", "");
        using (var store = new WatchStore(directory, context.OpenDataKey()))
        {
            store.SaveTimeline(ApiOnly, new("Read", time, [new(mentionId, "", "", "$中国移动(00941)$", time)], 1), token);
        }
        var overview = (await Ask(new("overview"))).Overview!;
        Check(overview.Stocks is [{ Mentions: 1, Bullish: 0, Bearish: 0 }] && overview.Stocks[0].Security == mobile,
            "线索写入即显示股票提及，未把标签当作观点");

        const string fullText = "$融捷股份(SZ002192)$ 这里讨论矿产。$腾讯控股(00700)$ 后面讨论游戏。$融捷股份(SZ002192)$";
        using (var store = new WatchStore(directory, context.OpenDataKey()))
        {
            Check(store.SaveOriginalPage(new(ApiOnly, mentionUrl, time.ToUnixTimeSeconds(), 0),
                new("FullText", fullText, time), WatchProtocol.BeijingNow, token), "全文进入自动归类");
        }
        await CheckMentions();

        await session.StopAsync(token);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "opinions.db"), Password = Convert.ToHexString(context.OpenDataKey()), Pooling = false
        }.ToString()))
        {
            db.Open();
            using var reset = db.CreateCommand();
            reset.CommandText = """
                DROP TABLE hidden_stocks;
                DROP TABLE lead_stocks;
                DROP TABLE login_session;
                DROP TABLE api_endpoint_pause;
                DROP TABLE timeline_batch;
                DROP TABLE api_login_status;
                ALTER TABLE author_timeline DROP COLUMN continuation;
                ALTER TABLE author_timeline DROP COLUMN succeeded;
                PRAGMA user_version=15;
                """;
            reset.ExecuteNonQuery();
        }
        await session.StartAsync(token);
        await CheckMentions();

        var tencent = new Security("港股", "00700", "腾讯控股", "");
        foreach (var (security, stance, excerpt) in new[]
        {
            (rongjie, Stance.Neutral, "这里讨论矿产。"),
            (tencent, Stance.Bullish, "后面讨论游戏。")
        })
        {
            var opinion = new Opinion(Guid.NewGuid(), ApiOnly, security, time, stance, Attribution.Author,
                excerpt, excerpt, mentionUrl, PostBodyRevision: 1);
            Check((await Ask(new("opinion-save", Opinion: opinion, ChangeId: Guid.NewGuid()))).Error is null,
                "同一原帖可以分别核对不同股票的观点");
        }
        var verified = (await Ask(new("overview"))).Overview!.Stocks;
        Check(verified.Single(stock => stock.Security == rongjie) is { Mentions: 1, Bullish: 0 } &&
            verified.Single(stock => stock.Security == tencent) is { Mentions: 1, Bullish: 1 },
            "多空只汇总各股票已核对的方向");
        Check((await Ask(new("mentions", new(Security: rongjie)))).Mentions!.Rows.Single().RecordedStance == Stance.Neutral &&
            (await Ask(new("mentions", new(Security: tencent)))).Mentions!.Rows.Single().RecordedStance == Stance.Bullish,
            "同一原帖按股票展示分别核对的方向");

        var hide = new WatchRequest("stock-visibility-save", ChangeId: Guid.NewGuid()) { StockVisibility = new(rongjie, true) };
        Check((await Ask(hide)).Error is null && (await Ask(hide)).Error is null, "按市场与代码隐藏股票并允许安全重试");
        await session.StopAsync(token);
        await session.StartAsync(token);
        var filteredStocks = (await Ask(new("overview"))).Overview!;
        var hiddenStocks = (await Ask(new("hidden-stocks", new(Search: tencent.Code)))).HiddenStocks!;
        Check(filteredStocks is { HiddenStockCount: 1, StockCount: 1 } && filteredStocks.Stocks.Single().Security == tencent &&
            hiddenStocks is { Total: 1, Rows: [{ } hiddenRow] } && hiddenRow == rongjie &&
            (await Ask(new("overview", new(Search: rongjie.Code)))).Overview?.StockCount == 0 &&
            (await Ask(new("overview", new(Offset: 1)))).Overview?.Stocks.Length == 0,
            "隐藏设置在重启后保留，先排除股票再搜索、计数和分页，名单独立于当前筛选");
        var visibility = (await Ask(new("stock-visibility"))).StockVisibility!;
        Check(filteredStocks.StockVisibilitySupported && visibility.Total == 2 &&
            visibility.Rows.Contains(new(rongjie, true)) && visibility.Rows.Contains(new(tencent, false)),
            "显示设置列出同一清单中的可见和隐藏股票");
        var visibilityA = (await Ask(new("stock-visibility", new(Market: WatchProtocol.AShareMarket)))).StockVisibility!;
        var visibilityHk = (await Ask(new("stock-visibility", new(Market: "港股")))).StockVisibility!;
        Check(visibilityA.Total == 1 && visibilityA.Rows.Single() == new StockVisibilityChange(rongjie, true) &&
            visibilityHk.Total == 1 && visibilityHk.Rows.Single() == new StockVisibilityChange(tencent, false),
            "显示设置的市场筛选包含隐藏项，并分别计算市场总数");
        var visibleLeads = await Leads(ApiOnly);
        var leadStillExists = visibleLeads.Rows.Any(lead => lead.Url == mentionUrl) ||
            (await Ask(new("leads", new(Account: ApiOnly, Offset: WatchProtocol.LeadsPerPage))))
                .Leads!.Rows.Any(lead => lead.Url == mentionUrl);
        Check((await Ask(new("mentions", new(Security: rongjie)))).Mentions?.Total == 1 &&
            (await Ask(new("detail", new(Security: rongjie, Mode: "timeline")))).Detail?.Total == 1 &&
            leadStillExists, "隐藏不改动线索、原帖提及和观点");
        var show = hide with { ChangeId = Guid.NewGuid(), StockVisibility = new(rongjie, false) };
        Check((await Ask(show)).Error is null &&
            (await Ask(new("hidden-stocks"))).HiddenStocks?.Total == 0 &&
            (await Ask(new("overview"))).Overview is { HiddenStockCount: 0, StockCount: 2 } &&
            (await Ask(new("stock-visibility"))).StockVisibility!.Rows.Contains(new(rongjie, false)),
            "恢复显示后重新纳入股票列表，清单状态随之更新");

        var shanghai = new Security("沪市", "601899", "紫金矿业", "采矿");
        var shanghaiOpinion = new Opinion(Guid.NewGuid(), ApiOnly, shanghai, time, Stance.Bullish, Attribution.Author,
            "样例已核对观点", "", $"https://xueqiu.com/{ApiOnly}/892");
        Check((await Ask(new("opinion-save", Opinion: shanghaiOpinion, ChangeId: Guid.NewGuid()))).Error is null,
            "为市场合并验证保存独立的沪市观点");
        using (var store = new WatchStore(directory, context.OpenDataKey()))
        {
            store.SaveTimeline(ApiOnly, new("Read", time,
                [new("891", "", "", "$样例北交(BJ835185)$ $微软(US:MSFT)$", time.AddSeconds(1))], 1), token);
        }
        var aSharesFilter = new ReviewFilter(Market: WatchProtocol.AShareMarket) { SortByActivity = true };
        var aShares = (await Ask(new("overview", aSharesFilter))).Overview!;
        Check(aShares.StockCount == 3 && aShares.Stocks.Select(stock => stock.Security.Market).ToHashSet()
            .SetEquals(["沪市", "深市", "北交所"]) && aShares.Stocks.First().Security == rongjie &&
            aShares.Stocks.Single(stock => stock.Security == shanghai) is { Bullish: 1, Mentions: 0 },
            "A 股合并沪深与北交所的观点和发言，按讨论与提及排序");
        Check((await Ask(new("overview", aSharesFilter with { Search = "601899.sh" }))).Overview!
            .Stocks.Single().Security == shanghai, "支持用清单显示的完整代码搜索");
        Check((await Ask(new("overview", new(Market: "港股")))).Overview!.Stocks.Single().Security == tencent &&
            (await Ask(new("overview", new(Market: "美股")))).Overview!.Stocks.Single().Security.Code == "MSFT" &&
            (await Ask(new("overview", new(Market: "深市")))).Overview!.Stocks.Single().Security == rongjie &&
            (await Ask(new("overview", aSharesFilter with { SortByActivity = false }))).Overview!.Stocks.First().Security == shanghai,
            "港美股独立筛选，旧版交易所与行业排序继续可用");
        var fullList = (await Ask(new("stock-visibility", new(Offset: 1)))).StockVisibility!;
        Check(fullList.Total == 5 && fullList.Rows.Length == 4 &&
            fullList.Rows.Any(row => row.Security.Market == "美股") && fullList.Rows.All(row => !row.Hidden),
            "所有股票清单跨市场，独立于主页市场选择且支持分页");
        var scopedA = (await Ask(new("stock-visibility", aSharesFilter with { Offset = 1 }))).StockVisibility!;
        var scopedUs = (await Ask(new("stock-visibility", new(Market: "美股")))).StockVisibility!;
        Check(scopedA.Total == 3 && scopedA.Rows.Length == 2 &&
            scopedA.Rows.All(row => row.Security.Market is "沪市" or "深市" or "北交所") &&
            scopedUs.Total == 1 && scopedUs.Rows.Single().Security.Code == "MSFT",
            "股票显示清单先按市场筛选再分页，覆盖 A 股三个交易所和美股");

        using (var store = new WatchStore(directory, context.OpenDataKey()))
        {
            var posts = Enumerable.Range(900, WatchProtocol.DetailRowsPerPage).Select(id =>
                new TimelinePost(id.ToString(), "", "", "$融捷股份(SZ002192)$ $融捷股份(SZ002192)$", time)).ToArray();
            store.SaveTimeline(Primary, new("Read", time, posts, 1), token);
            store.SaveTimeline(Primary, new("Read", time,
                [new("999", "", "", "$融捷股份(SZ002192)$", time.AddDays(-10))], 1), token);
        }
        var mentionFilter = new ReviewFilter(Days: 7, Security: rongjie) { MentionPageSize = WatchProtocol.DetailRowsPerPage };
        var firstMentions = (await Ask(new("mentions", mentionFilter))).Mentions!;
        var moreMentions = (await Ask(new("mentions", mentionFilter with { Offset = 20 }))).Mentions!;
        var legacyMentions = (await Ask(new("mentions", mentionFilter with { MentionPageSize = 0 }))).Mentions!;
        Check(firstMentions.Total == 21 && firstMentions.Rows.Length == 20 && moreMentions.Rows.Length == 1 &&
            legacyMentions.Rows.Length == 6 && !firstMentions.Rows.Any(x => x.Url == moreMentions.Rows[0].Url) &&
            firstMentions.AuthorCounts is [{ } leader, { } other] &&
            leader == new AuthorMentionCount(Primary, 20) &&
            other == new AuthorMentionCount(ApiOnly, 1) &&
            firstMentions.AuthorCounts.SequenceEqual(moreMentions.AuthorCounts!), "按作者统计跨页汇总、按篇数排序且同帖去重");
        Check(firstMentions.Rows.Concat(moreMentions.Rows).All(row =>
            row.RecordedStance == (row.Url == mentionUrl ? Stance.Neutral : (Stance?)null)),
            "原帖明细只展示该作者在该原帖登记的方向，其余原帖仅标记为提及");
        var recent = (await Ask(new("overview", aSharesFilter with { StockSort = StockListSort.RecentMention }))).Overview!;
        var byCount = (await Ask(new("overview", aSharesFilter with { StockSort = StockListSort.MostMentions }))).Overview!;
        Check(recent.StockSortSupported && recent.Stocks[0].Security.Market == "北交所" &&
            byCount.Stocks[0].Security == rongjie && byCount.Stocks[0].Mentions == 22 &&
            recent.Stocks[^1].Security == shanghai && byCount.Stocks[^1].Security == shanghai,
            "最近提及与提及篇数独立排序，仅录入观点的股票排在有原帖提及的股票之后");
        var authorMentions = (await Ask(new("mentions", mentionFilter with { Days = 30, Account = Primary }))).Mentions!;
        Check(authorMentions.Total == 21 &&
            authorMentions.AuthorCounts is [{ } authorCount] &&
            authorCount == new AuthorMentionCount(Primary, authorMentions.Total), "作者统计遵循时间范围和作者筛选");

        var authorsBefore = (await Ask(new("authors"))).Authors!;
        var removed = authorsBefore.Single(author => author.Account == ApiOnly);
        var paused = authorsBefore.Single(author => author.Account == Primary);
        await Save(removed with { Archived = true });
        await Save(paused with { Active = false });
        var watchlistFilter = mentionFilter with { WatchlistOnly = true };
        var watchlistMentions = (await Ask(new("mentions", watchlistFilter))).Mentions!;
        Check(watchlistMentions.Total == 20 && watchlistMentions.Rows.All(row => row.Account == Primary) &&
            watchlistMentions.AuthorCounts!.SequenceEqual([new AuthorMentionCount(Primary, 20)]) &&
            (await Ask(new("mentions", watchlistFilter with { Account = ApiOnly }))).Mentions!.Total == 0,
            "当前观察名单的提及和作者统计保留暂停作者，排除已移除作者");
        var watchlistOverview = (await Ask(new("overview", aSharesFilter with { WatchlistOnly = true }))).Overview!;
        Check(watchlistOverview.Stocks is [{ Mentions: 21, Discussions: 0 } only] && only.Security == rongjie &&
            (await Ask(new("mentions", mentionFilter))).Mentions!.Total == 21 &&
            (await Ask(new("detail", new(Security: shanghai, Mode: "timeline")))).Detail!.Total == 1,
            "当前观察名单的汇总排除已移除作者的观点和原帖，历史仍可查询");
        await Save(removed with { Revision = removed.Revision + 1 });
        Check((await Ask(new("mentions", watchlistFilter))).Mentions!.Total == 21,
            "恢复作者后其历史提及重新纳入当前观察名单");

        var now = WatchProtocol.BeijingNow;
        var today = new DateTimeOffset(now.Date, now.Offset);
        var start90 = today.AddDays(-89);
        var start365 = today.AddDays(-364);
        var periodStock = new Security("沪市", "600519", "贵州茅台", "");
        const string periodText = "$贵州茅台(SH600519)$ 日期边界样例";
        TimelinePost[] boundaryPosts =
        [
            new("1101", "", "", periodText, start90),
            new("1102", "", "", periodText, start90.AddSeconds(-1)),
            new("1103", "", "", periodText, start365),
            new("1104", "", "", periodText, start365.AddSeconds(-1))
        ];
        using (var store = new WatchStore(directory, context.OpenDataKey()))
            store.SaveTimeline(ApiOnly, new("Read", now, boundaryPosts, 1), token);
        var periodOpinion = new Opinion(Guid.NewGuid(), ApiOnly, periodStock, start90.AddSeconds(-1),
            Stance.Bullish, Attribution.Author, "样例已核对观点", "", $"https://xueqiu.com/{ApiOnly}/1102");
        Check((await Ask(new("opinion-save", Opinion: periodOpinion, ChangeId: Guid.NewGuid()))).Error is null,
            "为日期边界验证保存近 1 年内的观点");
        foreach (var (days, expectedMentions, expectedOpinions) in new[] { (90, 1, 0), (365, 3, 1) })
        {
            var periodFilter = new ReviewFilter(Days: days, Security: periodStock, Account: ApiOnly);
            var periodOverview = (await Ask(new("overview", periodFilter))).Overview!.Stocks.Single();
            var periodMentions = (await Ask(new("mentions", periodFilter))).Mentions!;
            var expectedDates = boundaryPosts.Take(expectedMentions).Select(post => (DateTimeOffset?)post.Published);
            Check(periodOverview.Mentions == expectedMentions && periodOverview.Bullish == expectedOpinions &&
                periodMentions is { AuthorCounts: [{ } periodAuthor] } &&
                periodAuthor == new AuthorMentionCount(ApiOnly, expectedMentions) && periodMentions.Total == expectedMentions &&
                periodMentions.Rows.Select(row => row.PublishedAt).SequenceEqual(expectedDates),
                $"近 {days} 天按北京时间午夜统计，清单、观点、原帖和作者篇数使用同一边界");
        }

        async Task CheckMentions()
        {
            var stocks = (await Ask(new("overview"))).Overview!.Stocks;
            Check(stocks.Length == 2 && stocks.Any(stock => stock.Security == rongjie) &&
                stocks.Any(stock => stock.Security.Key == "港股:00700") &&
                stocks.All(stock => stock is { Mentions: 1, Discussions: 0, Bullish: 0, Bearish: 0 }),
                "全文多个股票分别归类，重复标签只计一次，支持已有原帖重建");
            var mentions = (await Ask(new("mentions", new(Account: ApiOnly, Security: rongjie)))).Mentions!;
            Check(mentions is { Total: 1, Rows: [{ } row] } && row.Url == mentionUrl && row.Excerpt.Contains("讨论矿产") &&
                (await Ask(new("mentions", new(Account: Primary, Security: rongjie)))).Mentions?.Total == 0,
                "按股票、作者过滤引用，保留带标签的证据片段");
        }
    }

    private static void CheckPublishedDateFilter()
    {
        var directory = Path.Combine(Path.GetTempPath(), "CRS.XueqiuDates", Guid.NewGuid().ToString("N"));
        using var store = new WatchStore(directory, new byte[32]);
        var date = WatchProtocol.BeijingToday.AddDays(-2);
        var midnight = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8));
        var now = WatchProtocol.BeijingNow;
        var primary = WatchProtocol.InitialAuthors.Single(author => author.Account == Primary);
        var group = new WatchRequest("author-save", Author: primary with { Group = "日期筛选", Revision = 1 }, ChangeId: Guid.NewGuid());
        store.Access(group, WatchProtocol.Encode(group), CancellationToken.None);
        store.SaveTimeline(Primary, new("Read", now,
            [
                new("910", "", "", "", midnight.AddSeconds(-1)), new("911", "", "", "", midnight),
                new("912", "", "", "", midnight.AddDays(1).AddSeconds(-1)), new("913", "", "", "", midnight.AddDays(1))
            ], 1), CancellationToken.None);
        var apiOnly = new WatchRequest("author-save", Author: new Author(ApiOnly, "日期辅助作者"), ChangeId: Guid.NewGuid());
        store.Access(apiOnly, WatchProtocol.Encode(apiOnly), CancellationToken.None);
        store.SaveTimeline(ApiOnly, new("Read", now, [new("920", "", "", "", midnight.AddMinutes(1))], 1), CancellationToken.None);

        LeadPage Read(ReviewFilter filter)
        {
            var request = new WatchRequest("leads", filter);
            return store.Access(request, WatchProtocol.Encode(request), CancellationToken.None).Leads!;
        }

        var filtered = Read(new() { PublishedOn = date });
        Check(filtered is { Total: 3, Rows.Length: 3 } && filtered.AppliedPublishedOn == date &&
            filtered.Rows.All(row => row.PublishedAt >= midnight && row.PublishedAt < midnight.AddDays(1)),
            "日期筛选使用北京时间午夜边界和发帖日期");
        var scoped = Read(new(Account: Primary, Offset: 1) { PublishedOn = date, AuthorGroup = "日期筛选" });
        Check(scoped is { Total: 2, Rows: [{ Account: Primary }] } && Read(new()).Total == 5 &&
            Read(new() { PublishedOn = WatchProtocol.BeijingToday }).Total == 0,
            "日期与作者分组先合并筛选再分页，支持查看全部历史");

        var ranged = Read(new() { PublishedFrom = date, PublishedBefore = date.AddDays(2) });
        var rangedScoped = Read(new(Account: Primary, Offset: 2)
            { PublishedFrom = date, PublishedBefore = date.AddDays(2), AuthorGroup = "日期筛选" });
        Check(ranged is { Total: 4, Rows.Length: 4 } &&
            ranged.Rows.All(row => row.PublishedAt >= midnight && row.PublishedAt < midnight.AddDays(2)) &&
            rangedScoped is { Total: 3, Rows: [{ Account: Primary }] } &&
            Read(new() { PublishedFrom = WatchProtocol.BeijingToday, PublishedBefore = WatchProtocol.BeijingToday.AddDays(1) }).Total == 0 &&
            Read(new() { PublishedFrom = null, PublishedBefore = null }).Total == 5,
            "消息日期区间使用北京时间左闭右开边界，支持区间、分组组合及全部日期");

        var today = new DateTimeOffset(now.Date, now.Offset);
        var success = Read(new()).Coverage.Single(row => row.Account == Primary).LastSucceededAt;
        store.SaveTimeline(Primary, new("Unavailable", now,
            [new("914", "", "", "", today), new("915", "", "", "", midnight.AddDays(-1))], 1,
            HttpStatus: 403), CancellationToken.None);
        var history = Read(new(Account: Primary));
        var coverage = history.Coverage.Single(row => row.Account == Primary);
        Check(history.Rows[0].Url.EndsWith("/914", StringComparison.Ordinal) &&
            history.Rows[^1].Url.EndsWith("/915", StringComparison.Ordinal),
            "采集到历史原帖后仍按发布时间排序");
        Check(coverage is { TodayCount: 1, Timeline.State: "Unavailable" } &&
            coverage.LastSucceededAt == success && success is not null &&
            Read(new() { PublishedOn = date }).Coverage.Single(row => row.Account == Primary).TodayCount == 1,
            "显示今日发帖数，历史日期筛选与失败尝试不改写成功时间");
        Check(history.Login is { HttpStatus: null, TimelineHttpStatus: 403, OriginalHttpStatus: null },
            "动态接口的 HTTP 403 只出现在该端点的登录状态");
        store.SaveTimeline(Primary, new("Read", now, [], 1), CancellationToken.None);
        Check(Read(new()).Login is { HttpStatus: null, TimelineHttpStatus: 200, OriginalHttpStatus: null },
            "同一端点恢复后用 HTTP 200 替换之前的错误");
    }

    private static async Task RunEndpointPauseAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = deadline.Token;
        var context = new FixtureContext(Path.Combine(Path.GetTempPath(), "CRS.XueqiuPause", Guid.NewGuid().ToString("N")));
        var api = new EndpointFixture();
        await using var session = new XueqiuBackgroundEntry().CreateSession(context, _ => api);
        using (var initial = new WatchStore(context.DataDirectory, context.OpenDataKey()))
        {
            foreach (var account in new[] { "9000000011", "9000000012", "9000000013" })
            {
                var request = new WatchRequest("author-save", Author: new Author(account, $"动态测试作者{account}"),
                    ChangeId: Guid.NewGuid());
                Check(initial.Access(request, WatchProtocol.Encode(request), token).Error is null, "准备动态访问受限夹具");
            }
            var now = WatchProtocol.BeijingNow;
            initial.SaveTimeline(Primary, new("Read", now, [new("980", "", "", "", now.AddHours(-1))], 1), token);
        }
        await session.StartAsync(token);
        var first = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        Check(first is { Status: "RetryDeferred", RetryAfter.TotalMinutes: 30, Checkpoint: { } summary } &&
            summary.Contains("3/4", StringComparison.Ordinal) && summary.Contains("第 1 页", StringComparison.Ordinal) &&
            summary.Contains("10022", StringComparison.Ordinal) && summary.Contains("取得全文 1 条", StringComparison.Ordinal) &&
            api.TimelineCalls == 3 && api.OriginalCalls == 1, "三个首页出现同类错误后只暂停动态，原帖继续保存");
        await session.StopAsync(token);
        using (var reopened = new WatchStore(context.DataDirectory, context.OpenDataKey()))
        {
            var now = WatchProtocol.BeijingNow;
            Check(reopened.ReadEndpointPause(XueqiuEndpoint.Timeline, now) is { IsGlobal: false } &&
                reopened.ReadEndpointPause(XueqiuEndpoint.Original, now) is null &&
                reopened.ReadEndpointPause(XueqiuEndpoint.Timeline, now.AddMinutes(31)) is null,
                "独立暂停在重启后保留并按期解除");
            reopened.SaveTimeline(Primary, new("Read", now, [new("981", "", "", "", now.AddHours(-1))], 1), token);
        }
        await session.StartAsync(token);
        var replay = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        Check(replay is { Status: "RetryDeferred" } && api.TimelineCalls == 3 && api.OriginalCalls == 2,
            "重启后仍跳过受限动态并核对下一篇原帖");

        ExpireTimelinePause();
        var failedProbe = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        Check(failedProbe is { Status: "RetryDeferred", RetryAfter.TotalMinutes: 30, Checkpoint: { } failure } &&
            failure.Contains("第 1 页恢复检查未通过", StringComparison.Ordinal) && api.TimelineCalls == 4,
            "退避到期且首页仍受限时只发一页请求，并重新进入退避");
        Check((await session.ExecuteAsync(WatchProtocol.LeadJobId, token)).Status == "RetryDeferred" && api.TimelineCalls == 4,
            "新退避期限内没有继续探测");

        ExpireTimelinePause();
        api.TimelineOpen = true;
        var resumed = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        Check(resumed is { Status: "Succeeded", Checkpoint: { } recovered } &&
            recovered.Contains("首页恢复检查通过", StringComparison.Ordinal) && api.TimelineCalls == 5,
            "有效首页恢复未检查作者，已取得的首页不重复请求");

        void ExpireTimelinePause()
        {
            using var database = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(context.DataDirectory, "opinions.db"),
                Password = Convert.ToHexString(context.OpenDataKey()),
                Pooling = false
            }.ToString());
            database.Open();
            using var change = database.CreateCommand();
            change.CommandText = "UPDATE api_endpoint_pause SET until=0 WHERE endpoint=$endpoint";
            change.Parameters.AddWithValue("$endpoint", (int)XueqiuEndpoint.Timeline);
            Check(change.ExecuteNonQuery() == 1, "测试时钟推进到动态接口退避之后");
        }
    }

    private static async Task RunTimelineBatchAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        var context = new FixtureContext(Path.Combine(Path.GetTempPath(), "CRS.XueqiuBatch", Guid.NewGuid().ToString("N")));
        var api = new EmptyTimelineFixture();
        var enabled = new[] { Primary }.Concat(Enumerable.Range(1, 39)
            .Select(index => $"90000001{index:D2}")).ToHashSet(StringComparer.Ordinal);
        using (var initial = new WatchStore(context.DataDirectory, context.OpenDataKey()))
        {
            foreach (var account in enabled.Where(account => account != Primary))
            {
                var request = new WatchRequest("author-save", Author: new Author(account, $"批次作者{account}"),
                    ChangeId: Guid.NewGuid());
                Check(initial.Access(request, WatchProtocol.Encode(request), token).Error is null, "准备动态分批夹具");
            }
            initial.SaveTimeline(Primary, new("Read", WatchProtocol.BeijingNow.AddHours(-1), [], 1), token);
        }
        await using var session = new XueqiuBackgroundEntry().CreateSession(context, _ => api);
        await session.StartAsync(token);
        var first = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        // 默认每小时 900 页：30 页对应 120 秒，扣除本批实际用时（约 58 秒主动间隔）后再等待，而不是固定 5 分钟。
        Check(first is { Status: "RetryDeferred", RetryAfter: { } paced } && paced >= TimeSpan.FromSeconds(30) && paced <= TimeSpan.FromSeconds(120) &&
            api.Accounts.Count == 30 && first.Checkpoint?.Contains("剩余 10 位", StringComparison.Ordinal) == true &&
            first.Checkpoint.Contains("每小时 900 页", StringComparison.Ordinal),
            $"30 页全部用于单页作者，按每小时额度续查，实时队列未清空时不读取历史分页：retry={first.RetryAfter}");
        Check(first.Checkpoint is { Length: <= 1024 } timing && timing.Contains("到期40") &&
            timing.Contains("待续10") && timing.Contains("/30页") && timing.Contains("主动间隔") &&
            timing.Contains("写库") && !timing.Contains(Primary), "任务摘要区分请求、等待、写入和积压，不包含账号");
        await session.StopAsync(token);
        await session.StartAsync(token);
        Check((await session.ExecuteAsync(WatchProtocol.LeadJobId, token)).Status == "RetryDeferred" && api.Accounts.Count == 30,
            "重启后分批间隔仍生效且不会重复采集");

        ExpireBatch();
        Check((await session.ExecuteAsync(WatchProtocol.LeadJobId, token)).Status == "Succeeded" &&
            api.Accounts.Count == enabled.Count && enabled.SetEquals(api.Accounts),
            "第二批完成剩余作者，每位作者只检查一次");

        void ExpireBatch()
        {
            using var database = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(context.DataDirectory, "opinions.db"), Password = Convert.ToHexString(context.OpenDataKey()), Pooling = false
            }.ToString());
            database.Open();
            using var change = database.CreateCommand();
            change.CommandText = "UPDATE timeline_batch SET resume=0 WHERE id=1";
            Check(change.ExecuteNonQuery() == 1, "测试时钟推进到下一批");
        }
    }

    internal static async Task RunConfiguredFrequencyAsync()
    {
        var metrics = new CollectionMetrics();
        using (metrics.Original.Measure()) { }
        var bounded = metrics.Append(new string('测', 1100), TimeSpan.FromMinutes(5));
        Check(bounded.Length == 1024 && bounded.Contains("/1条") && bounded.EndsWith("下次等待300秒。"),
            "长错误摘要保留耗时和退避信息，并遵守 Worker 1024 字符限制");
        // 摘要预算刚好耗尽或为负时，只截取指标，不能因切片长度为负抛异常。
        var metricsOnly = metrics.Append("", null).Length;
        Check(metrics.Append(new string('测', 1024 - metricsOnly), null).Length == 1024 &&
              metrics.Append(new string('测', 1025 - metricsOnly), null).Length == 1024,
            "摘要刚好填满或多出一个字符时，结果都是 1024 字符");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = deadline.Token;
        var context = new FixtureContext(Path.Combine(Path.GetTempPath(), "CRS.XueqiuFrequency", Guid.NewGuid().ToString("N")));
        var api = new EmptyTimelineFixture();
        await using var session = new XueqiuBackgroundEntry().CreateSession(context, _ => api);
        await session.StartAsync(token);
        async Task<WatchReply> Ask(WatchRequest request) => WatchProtocol.Decode<WatchReply>(
            await ((IBackgroundPrivateDataSession)session).AccessPrivateDataAsync(WatchProtocol.Encode(request), token));
        var defaults = (await Ask(new("collection-frequency"))).Frequency;
        Check(defaults == new CollectionFrequency(15, 60, 90, 5), "collection frequency defaults");
        var configured = new CollectionFrequency(10, 20, 30, 7) { NewAuthorHistoryDays = 60 };
        var write = new WatchRequest("collection-frequency-save", ChangeId: Guid.NewGuid()) { Frequency = configured };
        Check((await Ask(write)).Error is null && (await Ask(write)).Error is null, "frequency save is idempotent");
        Check((await Ask(write with { ChangeId = Guid.NewGuid() })).Error is not null, "stale revision rejected");
        Check((await Ask(new("collection-frequency-save", ChangeId: Guid.NewGuid())
            { Frequency = configured with { ContinueMinutes = 1, Revision = 1 } })).Error is not null &&
            (await Ask(new("collection-frequency-save", ChangeId: Guid.NewGuid())
            { Frequency = configured with { NewAuthorHistoryDays = 0, Revision = 1 } })).Error is not null &&
            (await Ask(new("collection-frequency-save", ChangeId: Guid.NewGuid())
            { Frequency = configured with { NewAuthorHistoryDays = 366, Revision = 1 } })).Error is not null,
            "invalid collection intervals and history ranges rejected");
        var author = (await Ask(new("authors"))).Authors!.Single();
        Check((await Ask(new("author-save", Author: author with { Priority = AuthorPriority.High }, ChangeId: Guid.NewGuid()))).Error is null,
            "configured high priority author");
        await session.StopAsync(token);
        await session.StartAsync(token);
        Check((await Ask(new("collection-frequency"))).Frequency == configured with { Revision = 1 }, "frequency persisted after reopening");

        var first = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        Check(first is { Status: "RetryDeferred", RetryAfter.TotalMinutes: 7 } && api.Accounts.Count == 1 &&
            first.Checkpoint!.Contains("重点检查1/1"), "configured small list uses priority scheduling");
        var second = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        Check(second is { Status: "RetryDeferred", RetryAfter.TotalMinutes: 7 } && api.Accounts.Count == 1,
            "eligible time prevents premature small list collection");
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(context.DataDirectory, "opinions.db"), Password = Convert.ToHexString(context.OpenDataKey()), Pooling = false
        }.ToString()))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = "UPDATE author_timeline SET observed=$old WHERE account=$account";
            command.Parameters.AddWithValue("$old", WatchProtocol.BeijingNow.AddMinutes(-11).ToUnixTimeSeconds());
            command.Parameters.AddWithValue("$account", Primary);
            Check(command.ExecuteNonQuery() == 1, "advance fixture past configured interval");
        }
        var third = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        Check(third is { Status: "RetryDeferred", RetryAfter.TotalMinutes: 7 } && api.Accounts.Count == 2,
            "saved high priority interval applies to later collection");
    }

    private sealed class EmptyTimelineFixture : IAuthorTimelineReader, IOriginalPageReader
    {
        internal List<string> Accounts { get; } = [];

        public Task<TimelinePage> ReadTimelineAsync(string account, int page, CancellationToken token)
        {
            if (page != 1) throw new InvalidOperationException("空动态不应额外翻页。");
            Accounts.Add(account);
            return Task.FromResult(new TimelinePage("Read", [], LastPage: 1));
        }

        public Task<OriginalPageRead> ReadAsync(OriginalPageLead post, CancellationToken token) =>
            throw new InvalidOperationException("夹具未生成需要补全的原帖。");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task RunIncrementalContinuationAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var context = new FixtureContext(Path.Combine(Path.GetTempPath(), "CRS.XueqiuContinuation", Guid.NewGuid().ToString("N")));
        var previous = DateTimeOffset.FromUnixTimeSeconds(WatchProtocol.BeijingNow.AddHours(-1).ToUnixTimeSeconds());
        using (var store = OpenStore())
            store.SaveTimeline(Primary, new("Read", previous, [], 1), token);
        var api = new IncrementalTimelineFixture(previous.AddMinutes(5));
        await using var session = new XueqiuBackgroundEntry().CreateSession(context, _ => api);
        await session.StartAsync(token);
        var firstBatch = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        Check(firstBatch.Status == "RetryDeferred",
            $"活跃作者达到每批八页时应登记增量续查：status={firstBatch.Status}, message={firstBatch.Checkpoint}, pages=[{string.Join(",", api.Pages)}]");
        Check(api.Pages.SequenceEqual(Enumerable.Range(1, 8)),
            $"增量续查首批应连续读取第1至8页：actual=[{string.Join(",", api.Pages)}]");
        TimelineContinuation saved;
        using (var store = OpenStore())
        {
            saved = store.ReadTimelineContinuation(Primary) ?? throw new Exception("缺少增量续查位置");
            var batch = store.ReadTimelineBatch();
            Check(batch?.PendingAccounts.SequenceEqual([Primary]) == true && batch.ResumeAt > WatchProtocol.BeijingNow,
                "仅将未完成作者持久化到下一批，并保存续查等待时间");
            Check(saved.Page == 8 && store.TimelineCompleted(Primary) == previous,
                "单批未接回旧边界时保存尾部动态和页码，保持原增量基准");
        }
        await session.StopAsync(token);
        await session.StartAsync(token);
        Check((await session.ExecuteAsync(WatchProtocol.LeadJobId, token)).Status == "RetryDeferred" && api.Pages.Count == 8,
            "重启后保留增量续查和批次间隔");

        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(context.DataDirectory, "opinions.db"), Password = Convert.ToHexString(context.OpenDataKey()), Pooling = false
        }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE timeline_batch SET resume=0 WHERE id=1";
            Check(command.ExecuteNonQuery() == 1, "测试时钟推进到增量续查批次");
        }
        api.NewPosts = 2;
        api.Pages.Clear();
        Check((await session.ExecuteAsync(WatchProtocol.LeadJobId, token)).Status == "Succeeded" &&
            api.Pages.SequenceEqual(Enumerable.Range(7, 6)),
            "新帖导致页码移动时，从锚点前一页接回已读位置并继续查到末页");
        using (var store = OpenStore())
        {
            var leads = new WatchRequest("leads", new(Account: Primary));
            var result = store.Access(leads, WatchProtocol.Encode(leads), token).Leads!;
            Check(result.Total == 10 && result.Coverage.Single(row => row.Account == Primary).Timeline?.State == "Read" &&
                store.ReadTimelineContinuation(Primary) is null, "续查保留此前帖子并去重，完成后清除续查位置");
            Check(store.TimelineCompleted(Primary)?.ToUnixTimeSeconds() == saved.Started.ToUnixTimeSeconds(),
                "以第一批启动时间推进基准，后续新增留到下一轮");
        }

        WatchStore OpenStore() => new(context.DataDirectory, context.OpenDataKey());
    }

    private sealed class IncrementalTimelineFixture(DateTimeOffset timestamp) : IAuthorTimelineReader, IOriginalPageReader
    {
        internal int NewPosts { get; set; }
        internal List<int> Pages { get; } = [];

        public Task<TimelinePage> ReadTimelineAsync(string account, int page, CancellationToken token)
        {
            Pages.Add(page);
            var id = 100 + NewPosts - page;
            return Task.FromResult(new TimelinePage("Read", [new(id.ToString(), "", "", "", timestamp)], 1, 10 + NewPosts));
        }

        public Task<OriginalPageRead> ReadAsync(OriginalPageLead post, CancellationToken token) =>
            Task.FromResult(new OriginalPageRead("FullText", "测试正文", timestamp));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BlockingAuthorTimelineFixture(string archivedAccount) : IAuthorTimelineReader, IOriginalPageReader
    {
        internal TaskCompletionSource<bool> FirstPageStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> ReleaseFirstPage { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<(string Account, int Page)> Requests { get; } = [];

        public async Task<TimelinePage> ReadTimelineAsync(string account, int page, CancellationToken token)
        {
            Requests.Add((account, page));
            if (account == archivedAccount && page == 1)
            {
                FirstPageStarted.TrySetResult(true);
                await ReleaseFirstPage.Task.WaitAsync(token);
                return new TimelinePage("Read",
                    [new TimelinePost("7301", "移出期间返回的动态", "摘要", "正文", WatchProtocol.BeijingNow)],
                    1, 2);
            }
            return new TimelinePage("Read", [], LastPage: 1);
        }

        public Task<OriginalPageRead> ReadAsync(OriginalPageLead post, CancellationToken token) =>
            Task.FromResult(new OriginalPageRead("BodyUnavailable"));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AuthorLifecycleFixture : IAuthorTimelineReader, IOriginalPageReader
    {
        internal List<string> Accounts { get; } = [];
        internal List<string> OriginalAccounts { get; } = [];

        public Task<TimelinePage> ReadTimelineAsync(string account, int page, CancellationToken token)
        {
            if (page != 1) throw new InvalidOperationException("作者生命周期夹具不应额外翻页。");
            Accounts.Add(account);
            return Task.FromResult(new TimelinePage("Read", [], LastPage: 1));
        }

        public Task<OriginalPageRead> ReadAsync(OriginalPageLead post, CancellationToken token)
        {
            OriginalAccounts.Add(post.Account);
            return Task.FromResult(new OriginalPageRead("BodyUnavailable"));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EndpointFixture : IAuthorTimelineReader, IOriginalPageReader
    {
        internal bool TimelineOpen { get; set; }
        internal int TimelineCalls { get; private set; }
        internal int OriginalCalls { get; private set; }

        public Task<TimelinePage> ReadTimelineAsync(string account, int page, CancellationToken token)
        {
            TimelineCalls++;
            if (TimelineOpen)
                return Task.FromResult(new TimelinePage("Read", [new("990", "", "", "", WatchProtocol.BeijingNow.AddMinutes(-5))], 1, 1));
            return Task.FromResult(new TimelinePage("AccessRestricted", [], HttpStatus: 200,
                Failure: new(XueqiuFailureKind.LoginOrPagination, 200, 10022)));
        }

        public Task<OriginalPageRead> ReadAsync(OriginalPageLead post, CancellationToken token)
        {
            OriginalCalls++;
            return Task.FromResult(new OriginalPageRead("FullText", "测试原帖正文", WatchProtocol.BeijingNow.AddHours(-1)));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal static async Task RunBackfillAsync()
    {
        const string account = "3333333333";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var token = deadline.Token;
        var directory = Path.Combine(Path.GetTempPath(), "CRS.XueqiuBackfill", Guid.NewGuid().ToString("N"));
        var context = new FixtureContext(directory);
        const int historyDays = 45;
        var api = new BackfillFixture(account, historyDays);
        await using var session = new XueqiuBackgroundEntry().CreateSession(context, _ => api);
        await session.StartAsync(token);
        async Task<WatchReply> Ask(WatchRequest request) => WatchProtocol.Decode<WatchReply>(
            await ((IBackgroundPrivateDataSession)session).AccessPrivateDataAsync(WatchProtocol.Encode(request), token));
        var defaults = (await Ask(new("collection-frequency"))).Frequency!;
        Check((await Ask(new("collection-frequency-save", ChangeId: Guid.NewGuid())
            { Frequency = defaults with { NewAuthorHistoryDays = historyDays } })).Error is null,
            "配置新增作者历史回补天数");
        async Task<LeadPage> Leads() => (await Ask(new("leads", new(Account: account)))).Leads!;
        async Task Save(Author author)
        {
            if ((await Ask(new("author-save", Author: author, ChangeId: Guid.NewGuid()))).Error is not null)
                throw new InvalidOperationException("保存回补测试作者失败。");
        }
        foreach (var author in (await Ask(new("authors"))).Authors!)
            await Save(author with { Active = false });
        await Save(new(account, "新增作者"));
        await Save(new("4444444444", "暂停作者", Active: false));
        using (var store = new WatchStore(directory, context.OpenDataKey()))
            api.WindowEnd = store.PendingBackfill(account)!.WindowEnd!.Value;
        Check((await Leads()).Coverage.Single(row => row.Account == account).BackfillPending,
            $"保存新作者即登记近 {historyDays} 天回补");

        var first = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        var partial = await Leads();
        Check(first.Status == "RetryDeferred" && api.Pages.SequenceEqual(Enumerable.Range(1, 8)) &&
            partial.Total == 8 && partial.Coverage.Single(row => row.Account == account) is
                { Timeline.State: "Read", BackfillPending: true } && first.Checkpoint!.Contains("历史回补 7 页"),
            "首页建立实时基准，空闲时读历史分页，回补状态不覆盖实时成功");
        await session.StopAsync(token);
        await session.StartAsync(token);
        api.Pages.Clear();
        api.Shifted = true;
        // 修改历史天数后启用优先级调度，重启不会提前到期。只推进隔离测试库中的采集时间。
        var waiting = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        Check(waiting.Status == "RetryDeferred" && api.Pages.Count == 0, "重启后未到续查时间不重复请求回补页");
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "opinions.db"), Password = Convert.ToHexString(context.OpenDataKey()), Pooling = false
        }.ToString()))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = "UPDATE backfill_attempt SET observed=$old WHERE account=$account";
            command.Parameters.AddWithValue("$old", WatchProtocol.BeijingNow.AddMinutes(-defaults.ContinueMinutes - 1).ToUnixTimeSeconds());
            command.Parameters.AddWithValue("$account", account);
            Check(command.ExecuteNonQuery() == 1, "推进到历史回补的下一次调度时间");
        }
        var second = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        var completed = await Leads();
        Check(second.Status == "RetryDeferred" && second.RetryAfter == TimeSpan.FromMinutes(defaults.ContinueMinutes) &&
            api.Pages.SequenceEqual(new[] { 7, 8, 9, 10, 11 }) &&
            completed.Total == 9 && completed.Rows.Any(row => row.PublishedAt == api.WindowEnd.AddDays(-historyDays)),
            $"重启后通过锚点续页，正确处理页码变化，纳入第 {historyDays} 天边界并排除更早的帖子");
        using var reopened = new WatchStore(directory, context.OpenDataKey());
        Check(reopened.PendingBackfill(account) is null && reopened.TimelineCompleted(account) == api.WindowEnd &&
            reopened.OriginalPageQueue(WatchProtocol.BeijingNow, 20, false).Length == 0,
            "历史分页完成不推进实时基准，历史正文不抢近期配额");
        Check(completed.Rows.Count(row => row.PostBodyRevision == 1) + reopened.OriginalPageQueue(WatchProtocol.BeijingNow, 20, true).Length == 9,
            "每篇历史正文均已核对或进入独立的低峰队列");
    }

    private sealed class BackfillFixture(string account, int historyDays) : IAuthorTimelineReader, IOriginalPageReader
    {
        internal DateTimeOffset WindowEnd { get; set; }
        internal bool Shifted { get; set; }
        internal List<int> Pages { get; } = [];

        public Task<TimelinePage> ReadTimelineAsync(string requested, int page, CancellationToken token)
        {
            if (requested != account) throw new InvalidOperationException("暂停作者进入回补。");
            Pages.Add(page);
            var position = Shifted ? page - 1 : page;
            var post = new TimelinePost((100 + position).ToString(), "回补动态", "正文片段", "", Published(position));
            TimelinePost[] posts = page == 1 ? [new("99", "旧置顶", "", "", WindowEnd.AddDays(-60)), post] : [post];
            return Task.FromResult(new TimelinePage("Read", posts, posts.Length, 100));
        }

        public Task<OriginalPageRead> ReadAsync(OriginalPageLead post, CancellationToken token) =>
            Task.FromResult(new OriginalPageRead("FullText", "原帖正文。",
                Published(int.Parse(post.Url[(post.Url.LastIndexOf('/') + 1)..]) - 100)));

        private DateTimeOffset Published(int position) => position < 9 ? WindowEnd.AddDays(-2 * position) :
            WindowEnd.AddDays(-historyDays - (position - 9));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static void RunAuthorArchiveTransactionChecks()
    {
        var directory = Path.Combine(Path.GetTempPath(), "CRS.XueqiuAuthorTransaction", Guid.NewGuid().ToString("N"));
        var key = new byte[32];
        var account = "9000000991";
        using var store = new WatchStore(directory, key);
        var add = new WatchRequest("author-save", Author: new Author(account, "事务测试作者"), ChangeId: Guid.NewGuid());
        store.Access(add, WatchProtocol.Encode(add), CancellationToken.None);
        var author = store.Access(new("authors"), WatchProtocol.Encode(new WatchRequest("authors")), CancellationToken.None)
            .Authors!.Single(row => row.Account == account);
        var now = WatchProtocol.BeijingNow;
        var security = new Security("沪市", "600001", "事务样本", "样例行业");
        var opinion = new Opinion(Guid.NewGuid(), account, security, now.AddDays(-1), Stance.Bullish,
            Attribution.Author, "事务测试观点", "事务测试证据", $"https://xueqiu.com/{account}/7101");
        var opinionSave = new WatchRequest("opinion-save", Opinion: opinion, ChangeId: Guid.NewGuid());
        store.Access(opinionSave, WatchProtocol.Encode(opinionSave), CancellationToken.None);
        store.SaveTimeline(account, new("Read", now, [new("7101", "历史动态", "历史摘要", "历史正文", now.AddMinutes(-10))], 1),
            CancellationToken.None);

        var archive = new WatchRequest("author-save",
            Author: author with { Active = false, Archived = true }, ChangeId: Guid.NewGuid());
        var payload = WatchProtocol.Encode(archive);
        using (var database = OpenDatabase())
        using (var command = database.CreateCommand())
        {
            command.CommandText = $"""
                CREATE TRIGGER reject_archive_receipt BEFORE INSERT ON changes
                WHEN NEW.id='{archive.ChangeId:N}'
                BEGIN SELECT RAISE(ABORT, 'simulated receipt failure'); END;
                """;
            command.ExecuteNonQuery();
        }

        var rolledBack = false;
        try { store.Access(archive, payload, CancellationToken.None); }
        catch (SqliteException) { rolledBack = true; }
        var afterFailure = store.Access(new("authors"), WatchProtocol.Encode(new WatchRequest("authors")),
            CancellationToken.None).Authors!.Single(row => row.Account == account);
        Check(rolledBack && afterFailure is { Active: true, Archived: false, Revision: 1 } &&
            ReadReceiptCount() == 0,
            "作者移出与幂等回执在同一数据库事务中提交，回执失败时完整回滚");

        using (var database = OpenDatabase())
        using (var command = database.CreateCommand())
        {
            command.CommandText = "DROP TRIGGER reject_archive_receipt";
            command.ExecuteNonQuery();
        }

        store.Access(archive, payload, CancellationToken.None);
        var archived = store.Access(new("authors"), WatchProtocol.Encode(new WatchRequest("authors")),
            CancellationToken.None).Authors!.Single(row => row.Account == account);
        store.Access(archive, payload, CancellationToken.None); // exact replay must not increment revision
        var replayed = store.Access(new("authors"), WatchProtocol.Encode(new WatchRequest("authors")),
            CancellationToken.None).Authors!.Single(row => row.Account == account);
        var historicalLeads = store.Access(new("leads", new(Account: account)),
            WatchProtocol.Encode(new WatchRequest("leads", new(Account: account))), CancellationToken.None).Leads!;
        var historicalOpinions = store.Access(new("detail", new(Security: security, Mode: "timeline")),
            WatchProtocol.Encode(new WatchRequest("detail", new(Security: security, Mode: "timeline"))), CancellationToken.None).Detail!;
        Check(archived is { Active: false, Archived: true, Revision: 2 } &&
            replayed.Revision == archived.Revision && ReadReceiptCount() == 1 &&
            historicalLeads.Total == 1 && historicalOpinions.Rows.Any(row => row.Id == opinion.Id),
            "作者移出成功后保留观点、原帖和采集历史，重复请求保持幂等");

        var restore = new WatchRequest("author-save", Author: archived with { Active = true, Archived = false },
            ChangeId: Guid.NewGuid());
        store.Access(restore, WatchProtocol.Encode(restore), CancellationToken.None);
        var restored = store.Access(new("authors"), WatchProtocol.Encode(new WatchRequest("authors")),
            CancellationToken.None).Authors!.Single(row => row.Account == account);
        Check(restored is { Active: true, Archived: false, Revision: 3 } &&
            store.LeadAuthors().Any(row => row.Account == account) &&
            store.PendingBackfill(account) is not null && historicalLeads.Total == 1,
            "恢复作者重新进入后台采集并保留既有历史与待回补状态");

        SqliteConnection OpenDatabase()
        {
            var database = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "opinions.db"),
                Password = Convert.ToHexString(key),
                Pooling = false
            }.ToString());
            database.Open();
            return database;
        }

        long ReadReceiptCount()
        {
            using var database = OpenDatabase();
            using var command = database.CreateCommand();
            command.CommandText = "SELECT count(*) FROM changes WHERE id=$id";
            command.Parameters.AddWithValue("$id", archive.ChangeId.ToString("N"));
            return Convert.ToInt64(command.ExecuteScalar());
        }
    }

    private static async Task RunAuthorRemovalStopsCollectionAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = deadline.Token;
        var directory = Path.Combine(Path.GetTempPath(), "CRS.XueqiuAuthorStop", Guid.NewGuid().ToString("N"));
        var context = new FixtureContext(directory);
        var api = new AuthorLifecycleFixture();
        await using var session = new XueqiuBackgroundEntry().CreateSession(context, _ => api);
        await session.StartAsync(token);

        async Task<WatchReply> Ask(WatchRequest request) => WatchProtocol.Decode<WatchReply>(
            await ((IBackgroundPrivateDataSession)session).AccessPrivateDataAsync(WatchProtocol.Encode(request), token));
        async Task Save(Author author)
        {
            var request = new WatchRequest("author-save", Author: author, ChangeId: Guid.NewGuid());
            var reply = await Ask(request);
            Check(reply.Error is null, "作者生命周期测试资料保存成功");
        }

        var candidate = new Author("9000000992", "移出后停止采集测试作者");
        await Save(candidate);
        OriginalPageLead pendingOriginal;
        using (var store = new WatchStore(directory, context.OpenDataKey()))
        {
            var now = WatchProtocol.BeijingNow;
            store.SaveTimeline(candidate.Account, new("Read", now,
                [new("7201", "移出前动态", "历史摘要", "历史正文", now.AddMinutes(-5))], 1), token);
            pendingOriginal = store.OriginalPageQueue(now, 1).Single(row => row.Account == candidate.Account);
            store.SaveTimeline(Primary, new("Read", now, [], 1), token);
            store.SaveTimelineBatch(new Queue<string>([candidate.Account, Primary]));
        }

        var saved = (await Ask(new("authors"))).Authors!.Single(row => row.Account == candidate.Account);
        await Save(saved with { Active = false, Archived = true });
        using (var store = new WatchStore(directory, context.OpenDataKey()))
        {
            var archivedRow = store.Access(new("authors"), WatchProtocol.Encode(new WatchRequest("authors")),
                token).Authors!.Single(row => row.Account == candidate.Account);
            var leads = store.Access(new("leads", new(Account: candidate.Account)),
                WatchProtocol.Encode(new WatchRequest("leads", new(Account: candidate.Account))), token).Leads!;
            var lateTimelineWrites = store.SaveTimeline(candidate.Account,
                new("Read", WatchProtocol.BeijingNow, [new("7202", "移出后的迟到动态", "", "", WatchProtocol.BeijingNow)], 1), token);
            var lateOriginalSaved = store.SaveOriginalPage(pendingOriginal,
                new("FullText", "移出后的迟到原帖正文", WatchProtocol.BeijingNow), WatchProtocol.BeijingNow, token);
            Check(archivedRow is { Active: false, Archived: true } && !store.LeadAuthors().Any(row => row.Account == candidate.Account) &&
                leads.Total == 1 && lateTimelineWrites == 0 && !lateOriginalSaved,
                "移出后保留历史线索，且迟到的动态/原帖响应不能再写入数据库");
        }

        var removedRun = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        Check(removedRun.Status == "Succeeded" && api.Accounts.SequenceEqual([Primary]) &&
            !api.Accounts.Contains(candidate.Account) && !api.OriginalAccounts.Contains(candidate.Account),
            "作者移出后，持久化分批队列和原帖队列都会过滤该作者，不再请求其动态或原帖");

        var archived = (await Ask(new("authors"))).Authors!.Single(row => row.Account == candidate.Account);
        await Save(archived with { Active = true, Archived = false });
        api.Accounts.Clear();
        var restoredRun = await session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        var restoredLeads = (await Ask(new("leads", new(Account: candidate.Account)))).Leads!;
        Check(restoredRun.Status == "Succeeded" && api.Accounts.Contains(candidate.Account) &&
            api.OriginalAccounts.Contains(candidate.Account) && restoredLeads.Total == 1 &&
            !restoredLeads.Coverage.Single(row => row.Account == candidate.Account).BackfillPending,
            "恢复作者后重新进入动态和原帖采集并完成待回补，历史记录不丢失");
    }

    private static async Task RunRemovalDuringActiveScanStopsNextPageAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = deadline.Token;
        var directory = Path.Combine(Path.GetTempPath(), "CRS.XueqiuAuthorInFlight", Guid.NewGuid().ToString("N"));
        var context = new FixtureContext(directory);
        const string account = "9000000993";
        var api = new BlockingAuthorTimelineFixture(account);
        await using var session = new XueqiuBackgroundEntry().CreateSession(context, _ => api);
        await session.StartAsync(token);

        async Task<WatchReply> Ask(WatchRequest request) => WatchProtocol.Decode<WatchReply>(
            await ((IBackgroundPrivateDataSession)session).AccessPrivateDataAsync(WatchProtocol.Encode(request), token));
        async Task Save(Author author)
        {
            var request = new WatchRequest("author-save", Author: author, ChangeId: Guid.NewGuid());
            Check((await Ask(request)).Error is null, "在途采集测试作者资料保存成功");
        }

        await Save(new Author(account, "在途移出测试作者"));
        using (var store = new WatchStore(directory, context.OpenDataKey()))
            store.SaveTimeline(Primary, new("Read", WatchProtocol.BeijingNow, [], 1), token);

        var running = session.ExecuteAsync(WatchProtocol.LeadJobId, token);
        await api.FirstPageStarted.Task.WaitAsync(token);
        try
        {
            var author = (await Ask(new("authors"))).Authors!.Single(row => row.Account == account);
            await Save(author with { Active = false, Archived = true });
        }
        finally
        {
            api.ReleaseFirstPage.TrySetResult(true);
        }

        var result = await running;
        var leads = (await Ask(new("leads", new(Account: account)))).Leads!;
        Check(result.Status == "Succeeded" &&
            api.Requests.Where(request => request.Account == account).Select(request => request.Page).SequenceEqual([1]) &&
            leads.Total == 0,
            "作者在第一页请求期间被移出后，后台不再请求第二页且不保存迟到响应");
    }

    private static void Check(bool result, string label)
    {
        if (!result) throw new InvalidOperationException(label);
        Console.WriteLine($"PASS 雪球主动发现：{label}");
    }

    private sealed class FixtureContext(string directory) : IBackgroundHostContext
    {
        public string PluginId => WatchProtocol.PluginId;
        public string DataDirectory { get; } = directory;
        public byte[] OpenDataKey() => new byte[32];
    }

    private sealed class TimelineFixture : IAuthorTimelineReader, IOriginalPageReader
    {
        private readonly DateTimeOffset seen = DateTimeOffset.FromUnixTimeSeconds(WatchProtocol.BeijingNow.ToUnixTimeSeconds());
        internal string? Nickname { get; init; }
        internal DateTimeOffset NewPostTime => seen.AddMinutes(-1);
        internal int Round { get; set; } = 1;
        internal int Calls { get; private set; }
        internal int DetailCalls { get; private set; }

        public Task<TimelinePage> ReadTimelineAsync(string account, int page, CancellationToken token)
        {
            Calls++;
            var pinned = new TimelinePost("121", "置顶", "", "", seen.AddDays(-2));
            var first = new TimelinePost("122", "动态", "", "", NewPostTime);
            var newest = new TimelinePost("123", "雪球标题", "接口片段", "", NewPostTime);
            TimelinePage result = (Round, account, page) switch
            {
                (1, Primary, 1) => new("Read", [pinned], 1, 10),
                (1, Primary, 2) => new("Read", [pinned, first], 2, 10),
                (1 or 2, ApiOnly, 1) => new("Read", [first], 1, 1),
                (2, Primary, 1) => new("Read", [pinned, newest], 2, 10),
                (2, Primary, 2) => new("Unavailable", []),
                (3, Primary, 1) => new("RateLimited", [], RetryAfter: TimeSpan.FromMinutes(3), HttpStatus: 429),
                (4, Primary or ApiOnly, 1) => new("AccessRestricted", [], HttpStatus: 405,
                    Failure: new(XueqiuFailureKind.Restricted, 405)),
                _ => throw new InvalidOperationException($"意外地读取作者 {account} 的第 {page} 页。")
            };
            return Task.FromResult(result with { Nickname=Nickname });
        }

        public Task<OriginalPageRead> ReadAsync(OriginalPageLead post, CancellationToken token)
        {
            DetailCalls++;
            return Task.FromResult(new OriginalPageRead("AccessRestricted"));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

}
