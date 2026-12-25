using System.Net;
using System.Text;
using CRS.Plugins.XueqiuWatch.Jobs;

internal static class XueqiuPortfolioProbeChecks
{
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
