using System.Globalization;
using System.Net;
using System.Text.Json;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed record PortfolioEndpointResult(
    string Name, string Host, string State, int? HttpStatus, string? ContentType,
    int? BusinessCode, int? RecordCount, int? RetryAfterSeconds, long ElapsedMilliseconds, string? Detail = null);

internal sealed record PortfolioProbeResult(string Symbol, DateTimeOffset CheckedAt, PortfolioEndpointResult[] Endpoints)
{
    internal bool HasBlocked => Endpoints.Any(x => x.State == "BLOCKED");
    internal bool IsComplete => Endpoints.All(x => x.State == "PASS");
    internal string Summary =>
        $"雪球组合只读诊断 {Symbol}：{string.Join("；", Endpoints.Select(x => $"{x.Name}={x.State}" + (x.HttpStatus is { } s ? $"(HTTP {s})" : "")))}。未执行任何组合写入或交易操作。";
}

/// <summary>独立组合 API 会话；仅发起 GET，不与作者时间线会话或退避状态共享。</summary>
internal sealed class XueqiuPortfolioApi : IAsyncDisposable
{
    private static readonly Uri ApiRoot = new("https://api.xueqiu.com/");
    private const int MaximumResponseBytes = 2 * 1024 * 1024;
    private readonly HttpClient http;

    internal XueqiuPortfolioApi(HttpMessageHandler handler)
    {
        http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        http.DefaultRequestHeaders.Referrer = new Uri("https://xueqiu.com/");
    }

    internal static XueqiuPortfolioApi Open(IWebProxy? proxy, string? loginCookie)
    {
        var cookies = new CookieContainer();
        if (!string.IsNullOrWhiteSpace(loginCookie))
            XueqiuLoginCookie.AddTo(cookies, new Uri(ApiRoot, "cubes/"), loginCookie);
        return new XueqiuPortfolioApi(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            CookieContainer = cookies,
            UseProxy = proxy is not null,
            Proxy = proxy
        });
    }

    internal async Task<PortfolioProbeResult> ProbeAsync(string symbol, CancellationToken token)
    {
        if (symbol is null || symbol.Length != 8 || !symbol.StartsWith("ZH", StringComparison.Ordinal) ||
            !symbol.AsSpan(2).ToString().All(char.IsAsciiDigit))
            throw new ArgumentException("雪球组合代码格式无效。", nameof(symbol));

        var encoded = Uri.EscapeDataString(symbol);
        var requests = new (string Name, string Path)[]
        {
            ("BasicInfo", $"cubes/show.json?symbol={encoded}"),
            ("CubeSearch", $"query/v1/cube/search.json?q={encoded}&count=5"),
            ("CurrentHolding", $"cubes/rebalancing/current.json?cube_symbol={encoded}"),
            ("History", $"cubes/rebalancing/history.json?cube_symbol={encoded}&page=1&count=20"),
            ("Quote", $"cubes/quote.json?code={encoded}&cube_symbol={encoded}"),
            ("NavHistory", $"cubes/nav_daily/all.json?cube_symbol={encoded}")
        };

        var results = new List<PortfolioEndpointResult>(requests.Length);
        foreach (var (name, path) in requests)
        {
            token.ThrowIfCancellationRequested();
            var endpoint = await ReadEndpointAsync(name, new Uri(ApiRoot, path), symbol, token);
            results.Add(endpoint);
            if (endpoint.State == "BLOCKED")
            {
                foreach (var remaining in requests.Skip(results.Count))
                    results.Add(new PortfolioEndpointResult(remaining.Name, ApiRoot.Host, "BLOCKED", null, null, null, null,
                        endpoint.RetryAfterSeconds, 0, "上游访问受限，已停止后续请求。"));
                break;
            }
        }
        return new PortfolioProbeResult(symbol, DateTimeOffset.UtcNow, results.ToArray());
    }

    private async Task<PortfolioEndpointResult> ReadEndpointAsync(string name, Uri address, string symbol, CancellationToken token)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            var retryAfter = response.Headers.RetryAfter?.Delta is { } delta
                ? (int?)Math.Clamp(delta.TotalSeconds, 1, 86400)
                : response.Headers.RetryAfter?.Date is { } retryDate
                    ? (int?)Math.Clamp((retryDate - DateTimeOffset.UtcNow).TotalSeconds, 1, 86400)
                    : null;

            if (status == 429)
                return Result("BLOCKED", status, mediaType, null, null, retryAfter, "雪球限流，停止本轮探测。");
            if (status is 401 or 403 or 405 or 418 or 432 or 446 or 451 or 567 || status is >= 300 and < 400)
                return Result("BLOCKED", status, mediaType, null, null, retryAfter, "接口拒绝访问或需要身份验证。");
            if (status == 400 && mediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                var errorBytes = await ReadBoundedAsync(response.Content, deadline.Token);
                using var errorDocument = JsonDocument.Parse(errorBytes);
                var errorCode = ReadBusinessCode(errorDocument.RootElement);
                return Result(errorCode == 110017 ? "BLOCKED" : "FAIL", status, mediaType, errorCode, null,
                    retryAfter, errorCode == 110017 ? "雪球业务限流，停止本轮探测。" : "HTTP 400 业务错误。");
            }
            if (status != 200)
                return Result("FAIL", status, mediaType, null, null, retryAfter, "HTTP 请求未成功。");
            if (mediaType is null || (!mediaType.Contains("json", StringComparison.OrdinalIgnoreCase)))
                return Result("BLOCKED", status, mediaType, null, null, retryAfter, "响应不是 JSON，可能为登录页或访问验证页。");

            var bytes = await ReadBoundedAsync(response.Content, deadline.Token);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                return Result("FAIL", status, mediaType, null, null, retryAfter, "JSON 根节点类型异常。");

            var businessCode = ReadBusinessCode(root);
            if (businessCode is { } code && code != 0)
                return Result(code == 110017 ? "BLOCKED" : "FAIL", status, mediaType, code, null, retryAfter,
                    code == 110017 ? "雪球业务限流，停止本轮探测。" : "雪球返回业务错误码。");

            var count = CountRecords(root);
            var valid = name switch
            {
                "BasicInfo" => HasPortfolioIdentity(root, symbol),
                "CubeSearch" => HasExactSearchResult(root, symbol),
                "CurrentHolding" => HasPropertyPath(root, "last_rb") && HasHoldings(root),
                "History" => HasArrayProperty(root, "list") || HasArrayProperty(root, "data"),
                "Quote" => root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Any(),
                "NavHistory" => root.ValueKind == JsonValueKind.Array || HasArrayProperty(root, "list") || HasArrayProperty(root, "data"),
                _ => false
            };
            return Result(valid ? "PASS" : "FAIL", status, mediaType, businessCode, count, retryAfter,
                valid ? null : "响应 JSON 未包含预期数据结构；未将空结果视为成功。");

            PortfolioEndpointResult Result(string state, int? httpStatus, string? contentType,
                int? code, int? records, int? retry, string? detail) =>
                new(name, address.Host, state, httpStatus, contentType, code, records, retry,
                    started.ElapsedMilliseconds, detail);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(name, address.Host, "FAIL", null, null, null, null, null,
                started.ElapsedMilliseconds, "请求超时。");
        }
        catch (JsonException)
        {
            return new(name, address.Host, "FAIL", 200, "application/json", null, null, null,
                started.ElapsedMilliseconds, "JSON 格式无效。");
        }
        catch (InvalidDataException)
        {
            return new(name, address.Host, "FAIL", 200, null, null, null, null,
                started.ElapsedMilliseconds, "响应超过大小限制。");
        }
        catch (HttpRequestException)
        {
            return new(name, address.Host, "FAIL", null, null, null, null, null,
                started.ElapsedMilliseconds, "网络请求失败。");
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidDataException("Response too large.");
        await using var input = await content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer, token);
            if (read == 0) break;
            if (output.Length + read > MaximumResponseBytes)
                throw new InvalidDataException("Response too large.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static int? ReadBusinessCode(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error_code", out var value) ||
            value.ValueKind == JsonValueKind.Null) return null;
        var raw = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ? code : null;
    }


    private static bool HasPortfolioIdentity(JsonElement root, string symbol)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name.Equals("symbol", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String &&
                string.Equals(property.Value.GetString(), symbol, StringComparison.OrdinalIgnoreCase))
                return true;
            if (property.Value.ValueKind == JsonValueKind.Object && HasPortfolioIdentity(property.Value, symbol))
                return true;
        }
        return false;
    }

    private static bool HasExactSearchResult(JsonElement root, string symbol)
    {
        if (root.ValueKind == JsonValueKind.Array)
            return root.EnumerateArray().Any(item => HasPortfolioIdentity(item, symbol));
        foreach (var name in new[] { "list", "data", "result" })
            if (root.TryGetProperty(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(item => HasPortfolioIdentity(item, symbol)))
                    return true;
                if (value.ValueKind == JsonValueKind.Object && HasPortfolioIdentity(value, symbol))
                    return true;
            }
        return false;
    }

    private static bool HasSearchResult(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root.GetArrayLength() > 0;
        foreach (var name in new[] { "list", "data", "result" })
            if (root.TryGetProperty(name, out var value) &&
                (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0 ||
                 value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Any()))
                return true;
        return false;
    }

    private static bool HasPropertyPath(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object &&
        (root.TryGetProperty(property, out _) ||
         root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object && data.TryGetProperty(property, out _));


    private static bool HasHoldings(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (root.TryGetProperty("last_rb", out var rebalance) &&
            rebalance.ValueKind == JsonValueKind.Object &&
            rebalance.TryGetProperty("holdings", out var holdings) &&
            holdings.ValueKind == JsonValueKind.Array) return true;
        return root.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("last_rb", out var nested) &&
            nested.ValueKind == JsonValueKind.Object &&
            nested.TryGetProperty("holdings", out var nestedHoldings) &&
            nestedHoldings.ValueKind == JsonValueKind.Array;
    }

    private static bool HasArrayProperty(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object &&
        (root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array ||
         root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
         data.TryGetProperty(property, out var nested) && nested.ValueKind == JsonValueKind.Array);

    private static int? CountRecords(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root.GetArrayLength();
        foreach (var name in new[] { "list", "holdings", "statuses", "data" })
            if (root.TryGetProperty(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.Array) return value.GetArrayLength();
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("list", out var list) &&
                    list.ValueKind == JsonValueKind.Array) return list.GetArrayLength();
            }
        return null;
    }

    public ValueTask DisposeAsync()
    {
        http.Dispose();
        return ValueTask.CompletedTask;
    }
}
