using System.Net;
using System.Text;
using CRS.Plugins.XueqiuWatch.Jobs;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;
using CRS.Plugins.XueqiuWatch.Core;

internal static class XueqiuPortfolioProbeChecks
{
    // 查询会话变更时间，不获取 Cookie，不创建采集命令。
    internal static async Task<int> ReadWorkerStatusAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var client = new BackgroundPipeClient();
        var status = await client.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(),
            WorkerProtocol.PrivatePluginData, WatchProtocol.PluginId, Payload: WatchProtocol.Encode(new WatchRequest("login-status"))),
            deadline.Token);
        if (status.Code != "Ok" || status.Payload == null ||
            WatchProtocol.Decode<WatchReply>(status.Payload).Login is not { } login)
        {
            Console.Error.WriteLine($"无法读取 Worker 登录状态（{status.Code}）。");
            return 3;
        }
        Console.WriteLine(login.UpdatedAt is { } updated
            ? $"Worker 上次变更登录会话 {updated:yyyy-MM-dd HH:mm:ss zzz}"
            : "Worker 尚未保存登录会话。");
        foreach (var job in new[] { XueqiuBackgroundEntry.PortfolioProbeJobId, XueqiuBackgroundEntry.AnonymousProbeJobId })
        {
            var page = await client.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(), "GetFilteredHistory",
                WatchProtocol.PluginId, job, PageSize: 1), deadline.Token);
            if (page.Code != "Ok") return 3;
            var last = page.History?.FirstOrDefault();
            var summary = last == null ? "暂无记录" : $"{last.StartedUtc:yyyy-MM-dd HH:mm:ss zzz} {last.Result}";
            Console.WriteLine($"{job} 最近执行 {summary}，待执行 {page.PendingRequests?.Count ?? 0}");
        }
        return 0;
    }

    // 仅由显式本机诊断命令调用。只提交一次，随后轮询收据，不按最近一条历史猜测结果。
    internal static async Task<int> RunWorkerAsync(bool anonymous)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var client = new BackgroundPipeClient();
        var job = anonymous ? XueqiuBackgroundEntry.AnonymousProbeJobId : XueqiuBackgroundEntry.PortfolioProbeJobId;
        var jobs = await client.QueryAsync("GetDiagnosticJobs", deadline.Token);
        if (jobs.Jobs?.Any(x => x.PluginId == WatchProtocol.PluginId && x.JobId == job && !x.Enabled) != true)
        {
            Console.Error.WriteLine($"未找到手动诊断 {job}，未提交请求。");
            return 2;
        }

        var request = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "RunNow", WatchProtocol.PluginId, job);
        Console.WriteLine($"Worker 诊断 {job} 请求 {request.RequestId}");
        var accepted = await client.SendAsync(request, deadline.Token);
        if (accepted.Code != "Accepted")
        {
            Console.Error.WriteLine(accepted.Code);
            return 3;
        }

        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token);
            var command = await client.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(), "GetCommand",
                RelatedRequestId: request.RequestId), deadline.Token);
            if (command.Receipt is not { } receipt) return 3;
            if (receipt.State != "Completed") continue;
            if (receipt.ExecutionId is null)
            {
                Console.Error.WriteLine(receipt.Code);
                return 3;
            }
            var detail = await client.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(), "GetExecution",
                ExecutionId: receipt.ExecutionId), deadline.Token);
            if (detail.Execution is not { } record || record.JobId != job || record.PluginId != WatchProtocol.PluginId ||
                record.ExecutionId != receipt.ExecutionId) return 3;
            Console.WriteLine($"{record.StartedUtc:O} {record.ExecutionId} {record.Result} {record.Checkpoint}");
            return record.Result == "Succeeded" ? 0 : 4;
        }
    }

    internal static async Task RunAsync()
    {
        const string history = """{"list":[{"id":123456,"status":"success","updated_at":1700000000000}],"total_count":1}""";
        const string current = """{"last_rb":{"id":123456,"holdings":[{"stock_symbol":"SH600000","weight":25}],"cash":75}}""";
        const string detail = """{"id":123456,"cube_symbol":"ZH162137","rebalancing_histories":[{"stock_symbol":"SH600000","target_weight":25}]}""";
        static FixtureHandler Fixture(string records = history, string snapshot = current, string origin = detail, bool blockCheck = false)
        {
            var calls = 0;
            return new FixtureHandler(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (blockCheck && path.EndsWith("/current.json") && ++calls == 2)
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(2)) }
                    };
                var json = path.EndsWith("/history.json") ? records :
                    path.EndsWith("/current.json") ? snapshot :
                    path.EndsWith("/show_origin.json") ? origin :
                    path.EndsWith("/show.json") ? """{"symbol":"ZH162137","name":"sample","user_id":1}""" :
                    path.EndsWith("/search.json") ? """{"list":[{"symbol":"ZH162137","user_id":1}]}""" :
                    path.EndsWith("/quote.json") ? """{"symbol":"ZH162137","net_value":1}""" :
                    """{"list":[]}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            });
        }

        static async Task<PortfolioProbeResult> Probe(FixtureHandler fixture)
        {
            await using var client = new XueqiuPortfolioApi(fixture);
            return await client.ProbeAsync("ZH162137", CancellationToken.None);
        }

        foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.OK })
        {
            var denied = new FixtureHandler(_ => new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"error_code":"400016","error_description":"private-message"}""", Encoding.UTF8, "application/json")
            });
            var result = await Probe(denied);
            var report = result.Report(false);
            Check(result.HasBlocked && !result.CanBrowse && denied.Requests.Count == 1 &&
                result.HistoryValidation == null && report.Length <= 1024 && report.Contains("400016") &&
                !report.Contains("private-message"), $"HTTP {(int)status} + 400016 只请求一次且报告不含原文");
            if (status == HttpStatusCode.BadRequest) await CheckPauseAsync(result);
        }

        var empty = await Probe(Fixture("""{"list":[],"total_count":0}"""));
        Check(empty.HistoryValidation?.ConsistencyState == "NO_HISTORY", "明确空历史与分页不完整分开报告");
        var unknown = await Probe(Fixture("""{"list":[]}"""));
        Check(!unknown.IsComplete && unknown.HistoryValidation?.ConsistencyState == "INCOMPLETE", "缺少总数不能证明空历史");
        var unsuccessful = await Probe(Fixture("""{"list":[{"id":1,"status":"failed"}],"total":1}"""));
        Check(unsuccessful.HistoryValidation?.ConsistencyState == "NO_SUCCESS", "全部非成功记录不等于空历史");
        var partial = await Probe(Fixture(history.Replace("count\":1", "count\":2")));
        Check(!partial.IsComplete && partial.HistoryValidation?.ConsistencyState != "MATCH", "部分历史不能确认最新事件");
        var foreign = await Probe(Fixture(snapshot: current.Replace("\"last_rb\":", "\"cube_symbol\":\"ZH000001\",\"last_rb\":")));
        Check(foreign.Endpoints.Single(x => x.Name == "CurrentHolding").State == "FAIL" &&
            foreign.HistoryValidation?.ConsistencyState == "INCONCLUSIVE", "其他组合的持仓不能用于复核");

        await CheckSessionUpdateAsync();
        foreach (var invalid in new[] { "ZH12345", "ZH12345678", "ZH122831A", "ZH１２２８３１７", "https://example.org/P/ZH1228317" })
        {
            try { PortfolioCommand.Normalize(invalid); throw new Exception("接受了无效组合代码或域名"); }
            catch (ArgumentException) { }
        }
        Check(PortfolioCommand.Normalize(" zh1228317 ") == "ZH1228317", "七位组合代码保留全部数字");
        await CheckPortfoliosAsync("ZH162137");
        await CheckPortfoliosAsync("ZH1228317");

        var gap = await Probe(Fixture("""{"total":2,"list":[{"id":1,"status":"failed"}]}"""));
        Check(!gap.IsComplete && gap.HistoryValidation?.ConsistencyState == "INCOMPLETE", "缺页时不能因没有成功记录而判空");
        var conflict = await Probe(Fixture("""{"total":1,"list":[{"id":1,"rb_id":2,"status":"success"}]}"""));
        Check(!conflict.IsComplete && conflict.HistoryValidation?.DetailAttempts == 0, "冲突 ID 不请求详情");
        var duplicate = await Probe(Fixture(snapshot: current.Replace("[{", """[{"stock_symbol":"SH600000","weight":20},{""")));
        Check(duplicate.HistoryValidation?.ConsistencyState == "INCONCLUSIVE", "重复证券不能覆盖后判匹配");
        var missing = await Probe(Fixture("""{"total":2,"list":[{"id":123456,"updated_at":1700000000000,"status":"success"},{"id":2,"updated_at":1700000001000,"status":"success"}]}"""));
        Check(missing.HistoryValidation is { DetailSuccesses: 1, ConsistencyState: "INCONCLUSIVE" }, "最新详情不匹配不得用较旧记录顶替");
        var blocked = await Probe(Fixture(blockCheck: true));
        Check(blocked.HasBlocked && blocked.Endpoints.Any(x => x.Name == "CurrentHoldingConsistency" && x.RetryAfterSeconds == 120), "复核限流保留退避信息");
        var version = await Probe(Fixture(snapshot: current.Replace("123456","123457")));
        Check(version.HistoryValidation?.ConsistencyState == "INCONCLUSIVE", "跨版本快照不可比");
        var handler = Fixture();
        await using (var api = new XueqiuPortfolioApi(handler))
        {
            var result = await new PortfolioProbe(api).RunAsync("ZH162137", CancellationToken.None);
            Check(result.Endpoints.Count(x => x.HttpStatus != null) == 8 && result.IsComplete, "组合只读诊断包含五类基础响应、历史分页和详情");
            Check(result.Endpoints.Any(x => x.Name == "HistoryPage1" && x.State == "PASS") && result.IsComplete, "组合只读诊断读取历史分页和调仓详情");
            Check(result.HistoryValidation is { PagesRead: 1, SuccessfulRecords: 1, DetailSuccesses: 1, ConsistencyState: "MATCH" }, "最新调仓详情与当前持仓逐标的权重一致");
            Check(handler.Requests.Count >= 8 && handler.Requests.All(item => item.Method == HttpMethod.Get),
                "组合探测只发送 GET 请求");
            Check(handler.Requests.All(item => item.Uri.Host == "api.xueqiu.com"),
                "默认探测只访问 api.xueqiu.com");
            Check(handler.Requests.Any(item => item.Uri.AbsolutePath.EndsWith("history.json", StringComparison.Ordinal) &&
                item.Uri.Query.Contains("page=1", StringComparison.Ordinal)),
                "历史调仓从第一页开始只读验证");
        }

        var limitedHandler = new FixtureHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("current.json", StringComparison.Ordinal)
                ? new HttpResponseMessage((HttpStatusCode)429)
                {
                    Content = new StringContent("""{"error_code":110017}""", Encoding.UTF8, "application/json"),
                    Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(5)) }
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"list":[{"symbol":"ZH162137"}]}""", Encoding.UTF8, "application/json")
                });
        await using (var api = new XueqiuPortfolioApi(limitedHandler))
        {
            var result = await new PortfolioProbe(api).RunAsync("ZH162137", CancellationToken.None);
            Check(result.HasBlocked && limitedHandler.Requests.Count == 3 &&
                result.Endpoints.Last().State == "BLOCKED" &&
                result.Endpoints[2].RetryAfterSeconds == 300,
                "遇到 429 后停止请求并标记为 BLOCKED");
        }

        var pagedHistoryHandler = new FixtureHandler(request =>
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var page = uri.Query.Contains("page=2", StringComparison.Ordinal) ? "2" : "1";
            if (path.EndsWith("history.json", StringComparison.Ordinal))
            {
                var records = page == "2"
                    ? """[{"id":"rb-20","status":"success"},{"id":"rb-21","status":"success"}]"""
                    : "[" + string.Join(",", Enumerable.Range(1, 20).Select(i => "{\"id\":\"rb-" + i + "\",\"status\":\"success\"}")) + "]";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"list\":" + records + "}", Encoding.UTF8, "application/json")
                };
            }
            if (path.EndsWith("show_origin.json", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"rebalancing_histories":[]}""", Encoding.UTF8, "application/json")
                };
            if (path.EndsWith("current.json", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"last_rb":{"holdings":[]}}""", Encoding.UTF8, "application/json")
                };
            if (path.EndsWith("show.json", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"symbol":"ZH162137"}""", Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"list":[]}""", Encoding.UTF8, "application/json")
            };
        });
        await using (var api = new XueqiuPortfolioApi(pagedHistoryHandler))
        {
            var result = await new PortfolioProbe(api).RunAsync("ZH162137", CancellationToken.None);
            Check(result.HistoryValidation is { PagesRead: 2, SuccessfulRecords: 21 } &&
                pagedHistoryHandler.Requests.Any(x => x.Uri.Query.Contains("page=2", StringComparison.Ordinal)),
                "历史分页读取至不足一页并统计去重后的成功调仓记录");
        }

        var businessLimitedHandler = new FixtureHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("search.json", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error_code":110017}""", Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"symbol":"ZH162137"}""", Encoding.UTF8, "application/json")
                });
        await using (var api = new XueqiuPortfolioApi(businessLimitedHandler))
        {
            var result = await new PortfolioProbe(api).RunAsync("ZH162137", CancellationToken.None);
            Check(result.HasBlocked && businessLimitedHandler.Requests.Count == 2 &&
                result.Endpoints[1].BusinessCode == 110017,
                "HTTP 400 + error_code 110017 识别为限流并停止后续请求");
        }

        var htmlHandler = new FixtureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>challenge</html>", Encoding.UTF8, "text/html")
        });
        await using (var api = new XueqiuPortfolioApi(htmlHandler))
        {
            var result = await new PortfolioProbe(api).RunAsync("ZH162137", CancellationToken.None);
            Check(result.Endpoints[0].State == "BLOCKED" && htmlHandler.Requests.Count == 1,
                "HTTP 200 HTML 挑战页不被误判为接口成功");
        }

        try
        {
            await using var api = new XueqiuPortfolioApi(new FixtureHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{}", Encoding.UTF8, "application/json") }));
            await api.ProbeAsync("not-a-cube", CancellationToken.None);
            throw new Exception("无效组合代码未被拒绝。");
        }
        catch (ArgumentException) { Check(true, "组合代码格式在发起网络请求前校验"); }

        static void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
            Console.WriteLine("PASS " + name);
        }
    }

    private sealed class FixtureContext(string directory) : IBackgroundHostContext
    {
        public string PluginId => "crs.xueqiu-watch";
        public string DataDirectory => directory;
        public byte[] OpenDataKey() => new byte[32];
    }

    // 只用合成凭据和临时加密库，验证登录更新从桌面协议一直传到组合 API 会话。
    private static async Task CheckSessionUpdateAsync()
    {
        var directory = Directory.CreateTempSubdirectory("CRS.PortfolioLogin.");
        try
        {
            var context = new FixtureContext(directory.FullName);
            var sessions = new List<string?>();
            await using var session = new XueqiuBackgroundEntry().CreateProbeSession(context, (_, cookie) =>
            {
                sessions.Add(cookie);
                return new XueqiuPortfolioApi(new FixtureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                }));
            });
            await session.StartAsync(default);
            async Task<DateTimeOffset?> Save(string cookie)
            {
                var request = new WatchRequest("login-save") { Login = new() { Cookie = cookie } };
                var reply = await ((IBackgroundPrivateDataSession)session).AccessPrivateDataAsync(WatchProtocol.Encode(request), default);
                if (reply.Contains("fixture-")) throw new InvalidOperationException("保存结果不应暴露登录凭据");
                return WatchProtocol.Decode<WatchReply>(reply).Login?.UpdatedAt;
            }

            var first = await Save("xq_a_token=fixture-old; u=25; xq_is_login=1");
            await Task.Delay(1100);
            var unchanged = await Save("Cookie: u=25; xq_is_login=1; extra=ignored; xq_a_token=fixture-old");
            if (first is null || unchanged != first) throw new InvalidOperationException("无关字段或排序变化不应刷新登录时间");
            var updated = await Save("xq_a_token=fixture-new; u=25; xq_is_login=1");
            if (updated is null || updated <= first) throw new InvalidOperationException("登录字段变化未刷新时间");
            await session.ExecuteAsync(XueqiuBackgroundEntry.PortfolioProbeJobId, default);
            await session.ExecuteAsync(XueqiuBackgroundEntry.AnonymousProbeJobId, default);
            if (sessions is not ["xq_a_token=fixture-new; xq_is_login=1; u=25", null])
                throw new InvalidOperationException("组合任务未按模式使用最新会话");
            await session.StopAsync(default);
            Console.WriteLine("PASS 登录字段实质变化刷新时间，登录诊断读取新会话，匿名诊断不传入凭据");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task CheckPortfoliosAsync(string symbol)
    {
        void Require(bool condition, string text)
        {
            if (!condition) throw new InvalidOperationException(text);
            Console.WriteLine("PASS 组合跟踪 " + text);
        }
        var path = Directory.CreateTempSubdirectory("CRS.MultiPortfolio.");
        var context = new FixtureContext(path.FullName);
        var total = 23;
        var foreign = false;
        decimal target = 60m;
        try
        {
            await using var session = new XueqiuBackgroundEntry().CreateProbeSession(context, (_, _) =>
                new XueqiuPortfolioApi(new FixtureHandler(request =>
                {
                    var uri = request.RequestUri!;
                    if (uri.AbsolutePath.EndsWith("/history.json") && !uri.Query.Contains("count=20"))
                        throw new InvalidOperationException("组合历史只能按已验证的 20 条分页。");
                    var line = new { stock_symbol = "SH600000", stock_name = "示例股票", weight = 60, prev_weight = 50, target_weight = target };
                    var page = uri.Query.Contains("page=") ? int.Parse(uri.Query.Split("page=")[1].Split('&')[0]) : 1;
                    object json = Path.GetFileName(uri.AbsolutePath) switch
                    {
                        "show.json" => new { symbol, id = 11, owner_id = 23, name = "示例", owner = new { id = 23, screen_name = "作者" } },
                        "current.json" => new { last_rb = new { cube_id = foreign ? 12 : 11, id = total, holdings = new[] { line }, cash = 40, updated_at = 1700000000000L } },
                        "history.json" => new { totalCount = total, page, maxPage = (total + 19) / 20,
                            list = Enumerable.Range(1, total).Reverse().Skip((page - 1) * 20).Take(20).Select(i =>
                                new { id = i, cube_id = 11, status = total > 40 && i == 7 ? "failed" : "success", updated_at = 1700000000000L + i, rebalancing_histories = new[] { line } }) },
                        "show_origin.json" => new { rebalancing = new { id = int.Parse(uri.Query.Split("rb_id=")[1].Split('&')[0]), cube_id = 11, rebalancing_histories = new[] { line } } },
                        "all.json" => new[] { new { symbol, list = new[] { new { time = 1700000000000L, value = 1.23m } } } },
                        _ => throw new InvalidOperationException("出现未知请求")
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(json), Encoding.UTF8, "application/json") };
                })));
            await session.StartAsync(default);
            async Task<WatchReply> Ask(WatchRequest r) => WatchProtocol.Decode<WatchReply>(
                await ((IBackgroundPrivateDataSession)session).AccessPrivateDataAsync(WatchProtocol.Encode(r), default));
            async Task Login(int account) => await Ask(new("login-save") { Login = new() { Cookie = $"u={account}; xq_is_login=1; xq_a_token=fixture" } });
            async Task<PortfolioPage> Call(string action, PortfolioHeader? h = null, string? cursor = null, string? query = null)
            {
                var r = await Ask(new("portfolio") { Portfolio = new($"https://xueqiu.com/P/{symbol.ToLowerInvariant()}?test", action,
                    h?.Revision ?? default, Search: query, Cursor: cursor) });
                return r.Portfolio ?? throw new InvalidOperationException(r.Error);
            }
            async Task<PortfolioHeader> Sync()
            {
                await session.ExecuteAsync(PortfolioCommand.SyncJob, default);
                return (await Call("list")).Items.Single();
            }
            await Login(1);
            await Call("preview");
            var header = await Sync();
            Require(header is { State: "预览", Events: 20, Unread: 0, Manager: "作者" } &&
                (await Call("list", query: "示例股票")).Total == 1, $"{symbol} 链接预览、持仓搜索与静默基线");
            var detail = await Call("detail", header);
            Require(detail.Snapshot is { Cash: 40, Nav: [{ Value: 1.23m }] } && detail.Events is { Length: 4 } &&
                (await Call("detail", header, detail.Next)).Events![0].Id == "19", "持仓、净值与稳定分页");
            await Call("follow", header);
            header = await Sync();
            Require(header.Events == 20 && header.Unread == 0, "确认跟踪不重复写入");
            await Call("backfill", header);
            header = await Sync();
            Require(header.Events == 23 && header.Unread == 0, "重叠补采去重且不追发旧消息");
            total++;
            await Call("refresh", header);
            header = await Sync();
            Require(header.Unread == 1 && header.Events == 24, "新事件只计一次未读");
            Require((await Call("detail", header)).Events![0] is { HasDetail: true, Draft: true },
                "仅同版持仓核对后的新增调仓写入模拟提醒");
            await Call("refresh", header);
            header = await Sync();
            Require(header.Unread == 1 && (await Call("detail", header)).Events!.Count(x => x.Draft) == 1,
                "重放不重复提醒且摘要不覆盖已核对详情");
            target = 59.33m;
            total++;
            await Call("refresh", header);
            header = await Sync();
            var drift = await Call("detail", header);
            Require(drift.Snapshot?.Holdings.Single().Weight == 60 && drift.Events![0] is
                { Draft: false, HasDetail: true, Rows: [{ Weight: 59.33m }] },
                "同一编号下持仓与目标权重分开保存，差异不触发模拟提醒");
            var read = (await Call("read", header)).Items.Single();
            await Call("refresh", read);
            header = await Sync();
            Require(header.Unread == 0 && header.Events == 25 && (await Call("detail", header)).Events![0].Draft == false,
                "标为已读后重放既有调仓不增加未读");
            foreign = true;
            await Call("refresh", header);
            header = await Sync();
            Require(header.Issue != null && (await Call("detail", header)).Snapshot?.Cash == 40, "身份冲突保留旧数据");
            var paused = (await Call("pause", header)).Items.Single();
            Require((await Sync()).Revision == paused.Revision, "暂停不再同步");
            await Login(2);
            Require((await Call("list")).Total == 0, "换号隔离");
            await Login(1);
            var archived = (await Call("archive", paused)).Items.Single();
            await Call("delete", archived);
            Require((await Call("list")).Total == 0, "归档与删除");
            total = 63;
            foreign = false;
            var created = (await Ask(new("portfolio") { Portfolio = new(symbol, "preview", Group: "低波") })).Portfolio!;
            var duplicate = await Call("preview");
            Require(created.Created && !duplicate.Created && duplicate.Items.Single().Group == "低波", "重复预览保留原分组");
            header = await Sync();
            await Call("follow", header);
            header = await Sync();
            await Call("backfill", header);
            header = await Sync();
            Require(header is { Events: 40, Backfilling: true, History.Scanned: 40 }, "按实际容量记录跨批进度");
            for (var i = 0; i < 2; i++)
            {
                await Call("backfill", header);
                header = await Sync();
            }
            Require(header is { Events: 62, Unread: 0, History: { Complete: true, Scanned: 63, Successful: 62 } } &&
                (await Call("other-states", header)).OtherStates is [{ Status: "failed" }], "按唯一编号对账，单列非成功状态");
            await Call("verify-detail", header, "62");
            header = await Sync();
            Require((await Call("detail", header)).Events![1] is { Id: "62", HasDetail: true, Draft: false } && header.Unread == 0,
                "单条历史复核静默补全明细");
            header = (await Ask(new("portfolio") { Portfolio = new(symbol, "group", header.Revision, Group: "红利") })).Portfolio!.Items.Single();
            Require((await Ask(new("portfolio") { Portfolio = new("", Group: "红利") })).Portfolio is { Total: 1, Groups: ["红利"] },
                "移动分组和按组查询");
            await Call("delete", (await Call("archive", header)).Items.Single());
            for (var i = 0; i < 105; i++)
                await Ask(new("portfolio") { Portfolio = new($"ZH{i:000000}", "preview") });
            var first = await Call("list");
            var end = (await Ask(new("portfolio") { Portfolio = new("", Offset: 90) })).Portfolio!;
            Require(first.Total == 105 && first.Items.Length == 30 && end.Items.Length == 15 &&
                end.Items[0].Symbol == "ZH000090", "百个组合稳定分页");
            var pick = end.Items[^1];
            await Ask(new("portfolio") { Portfolio = new(pick.Symbol, "pin", pick.Revision) });
            Require((await Call("list")).Items[0].Symbol == pick.Symbol && (await Call("list", query: "ZH00010")).Total == 5,
                "跨页置顶与按代码筛选");
            await session.StopAsync(default);
            using var reopened = new WatchStore(context.DataDirectory, context.OpenDataKey());
            Require(reopened.GetPortfolio("1", pick.Symbol)?.Header.Pinned == true &&
                reopened.GetPortfolio("1", symbol) == null, "重开加密库保留置顶和删除状态");
        }
        finally { path.Delete(true); }
    }

    private static async Task CheckPauseAsync(PortfolioProbeResult result)
    {
        var directory = Directory.CreateTempSubdirectory("CRS.PortfolioProbe.");
        try
        {
            var context = new FixtureContext(directory.FullName);
            using (var store = new WatchStore(context.DataDirectory, context.OpenDataKey()))
            {
                result.SavePause(store);
                if (store.ReadEndpointPause(XueqiuEndpoint.Timeline, result.CheckedAt) != null ||
                    store.ReadEndpointPause(XueqiuEndpoint.Original, result.CheckedAt) != null ||
                    store.ReadEndpointPause(XueqiuEndpoint.Portfolio, result.CheckedAt.AddSeconds(1799)) == null ||
                    store.ReadEndpointPause(XueqiuEndpoint.Portfolio, result.CheckedAt.AddSeconds(1801)) != null)
                    throw new InvalidOperationException("组合冷却时间或隔离错误");
            }
            await using var session = new XueqiuBackgroundEntry().CreateProbeSession(context,
                (_, _) => throw new InvalidOperationException("冷却期间不得创建网络会话"));
            await session.StartAsync(default);
            foreach (var id in new[] { XueqiuBackgroundEntry.PortfolioProbeJobId, XueqiuBackgroundEntry.AnonymousProbeJobId })
            {
                if (!session.DescribeJobs().Single(x => x.JobId == id).Diagnostic)
                    throw new InvalidOperationException("组合探测必须仅手动执行");
                var response = await session.ExecuteAsync(id, default);
                if (response.Status != "Rejected" || response.Checkpoint?.Contains("冷却") != true || response.RetryAfter != null)
                    throw new InvalidOperationException("组合诊断未正确执行冷却");
            }
            await session.StopAsync(default);
            Console.WriteLine("PASS 组合冷却重启后保留，两种模式均不重试，不影响动态和原帖");
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class FixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        internal List<(HttpMethod Method, Uri Uri)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!));
            return Task.FromResult(response(request));
        }
    }
}
