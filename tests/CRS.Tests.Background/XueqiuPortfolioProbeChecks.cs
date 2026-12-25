using System.Net;
using System.Text;
using CRS.Plugins.XueqiuWatch.Jobs;

internal static class XueqiuPortfolioProbeChecks
{
    internal static async Task RunAsync()
    {
        var handler = new FixtureHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var json = path.EndsWith("/show.json", StringComparison.Ordinal) ? """{"symbol":"ZH162137","name":"sample"}""" :
                path.EndsWith("/search.json", StringComparison.Ordinal) ? """{"list":[{"symbol":"ZH162137"}]}""" :
                path.EndsWith("/current.json", StringComparison.Ordinal) ? """{"last_rb":{"holdings":[],"cash":0}}""" :
                path.EndsWith("/history.json", StringComparison.Ordinal) ? """{"list":[{"id":"rb-1"}],"count":1}""" :
                path.EndsWith("/quote.json", StringComparison.Ordinal) ? """{"symbol":"ZH162137","net_value":1}""" :
                """{"list":[]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        await using (var api = new XueqiuPortfolioApi(handler))
        {
            var result = await new PortfolioProbe(api).RunAsync("ZH162137", CancellationToken.None);
            Check(result.Endpoints.Length == 6 && result.IsComplete, "组合只读诊断逐项读取五类 API JSON 响应");
            Check(handler.Requests.Count == 6 && handler.Requests.All(item => item.Method == HttpMethod.Get),
                "组合探测只发送 GET 请求");
            Check(handler.Requests.All(item => item.Uri.Host == "api.xueqiu.com"),
                "默认探测只访问 api.xueqiu.com");
            Check(handler.Requests.Any(item => item.Uri.AbsolutePath.EndsWith("history.json", StringComparison.Ordinal) &&
                item.Uri.Query.Contains("page=1", StringComparison.Ordinal)),
                "历史调仓从第一页开始只读验证");
        }

        var mismatchedIdentityHandler = new FixtureHandler(request =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    request.RequestUri!.AbsolutePath.EndsWith("/show.json", StringComparison.Ordinal)
                        ? """{"symbol":"ZH000000","name":"wrong portfolio"}"""
                        : """{"list":[{"symbol":"ZH162137"}]}""",
                    Encoding.UTF8, "application/json")
            });
        await using (var api = new XueqiuPortfolioApi(mismatchedIdentityHandler))
        {
            var result = await new PortfolioProbe(api).RunAsync("ZH162137", CancellationToken.None);
            Check(result.Endpoints[0].State == "FAIL" && mismatchedIdentityHandler.Requests.Count == 6,
                "组合详情 symbol 不匹配时不得误认目标组合");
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
            Check(result.HasBlocked && limitedHandler.Requests.Count == 2 &&
                result.Endpoints.Skip(1).All(item => item.State == "BLOCKED"),
                "遇到 429 后停止请求并将剩余接口标记为 BLOCKED");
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
