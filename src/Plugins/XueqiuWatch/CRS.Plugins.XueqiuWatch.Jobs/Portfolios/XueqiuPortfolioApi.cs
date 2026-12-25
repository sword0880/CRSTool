using System.Globalization;
using System.Net;
using System.Text.Json;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Jobs;

internal sealed record PortfolioEndpointResult(
    string Name, string Host, string State, int? HttpStatus, string? ContentType,
    int? BusinessCode, int? RecordCount, int? RetryAfterSeconds, long ElapsedMilliseconds, string? Detail = null);

internal sealed record PortfolioHistoryValidation(
    int PagesRead, int SuccessfulRecords, int DetailAttempts, int DetailSuccesses,
    string ConsistencyState, string ConsistencyDetail);

internal sealed record PortfolioProbeResult(
    string Symbol, DateTimeOffset CheckedAt, PortfolioEndpointResult[] Endpoints,
    PortfolioHistoryValidation? HistoryValidation = null)
{
    internal bool HasBlocked => Endpoints.Any(x => x.State == "BLOCKED");
    internal bool IsComplete => Endpoints.All(x => x.State == "PASS") &&
        HistoryValidation is { PagesRead: > 0 } history &&
        (history.SuccessfulRecords == 0 && history.ConsistencyState == "NO_HISTORY" ||
         history.DetailAttempts > 0 && history.DetailSuccesses == history.DetailAttempts && history.ConsistencyState == "MATCH");
    internal string Summary =>
        $"雪球组合只读诊断 {Symbol}：{string.Join("；", Endpoints.Select(x => $"{x.Name}={x.State}" + (x.HttpStatus is { } s ? $"(HTTP {s})" : "")))}" +
        (HistoryValidation is { } h ? $"；历史页数={h.PagesRead}，成功调仓={h.SuccessfulRecords}，详情={h.DetailSuccesses}/{h.DetailAttempts}，持仓核对={h.ConsistencyState}" : "") +
        "。未执行任何组合写入或交易操作。";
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
        if (results.Any(x => x.State == "BLOCKED"))
        {
            var blocked = results.First(x => x.State == "BLOCKED");
            var blockedHistory = new PortfolioHistoryValidation(0, 0, 0, 0, "BLOCKED",
                "基础接口已触发限流或访问拒绝；已停止全部后续历史分页和详情请求。");
            return new PortfolioProbeResult(symbol, DateTimeOffset.UtcNow, results.ToArray(), blockedHistory);
        }

        var historyValidation = await ProbeHistoryDetailsAsync(symbol, results, token);
        return new PortfolioProbeResult(symbol, DateTimeOffset.UtcNow, results.ToArray(), historyValidation);
    }

    private async Task<PortfolioHistoryValidation> ProbeHistoryDetailsAsync(
        string symbol, List<PortfolioEndpointResult> results, CancellationToken token)
    {
        const int pageSize = 20;
        const int maximumPages = 5;
        const int maximumDetails = 3;
        var successful = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pagesRead = 0;
        var totalRecords = 0;
        int? expectedTotal = null;
        for (var page = 1; page <= maximumPages; page++)
        {
            token.ThrowIfCancellationRequested();
            var address = new Uri(ApiRoot,
                $"cubes/rebalancing/history.json?cube_symbol={Uri.EscapeDataString(symbol)}&page={page}&count={pageSize}");
            var (endpoint, payload) = await ReadJsonPayloadAsync($"HistoryPage{page}", address, token);
            results.Add(endpoint);
            if (endpoint.State == "BLOCKED")
            {
                AddRemainingHistoryBlocked(results, page + 1, maximumPages, endpoint.RetryAfterSeconds);
                return new PortfolioHistoryValidation(pagesRead, successful.Count, 0, 0, "BLOCKED", "历史接口受到限流或访问拒绝。");
            }
            if (endpoint.State != "PASS" || payload is null)
                return new PortfolioHistoryValidation(pagesRead, successful.Count, 0, 0, "INCOMPLETE", "历史分页响应无效，停止完整性推断。");

            pagesRead++;
            var list = FindArray(payload.Value, "list");
            if (list is null)
                return new PortfolioHistoryValidation(pagesRead, successful.Count, 0, 0, "INCOMPLETE", "历史记录列表结构缺失。");

            foreach (var item in list.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = ReadIdentifier(item, "id") ?? ReadIdentifier(item, "rb_id");
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
                totalRecords++;
                if (string.Equals(ReadString(item, "status"), "success", StringComparison.OrdinalIgnoreCase))
                    successful.Add(item.Clone());
            }

            var total = ReadInteger(payload.Value, "total_count") ?? ReadInteger(payload.Value, "total");
            if (total is > 0) expectedTotal = Math.Max(expectedTotal ?? 0, total.Value);
            var hasMoreByTotal = total is > 0 && page * pageSize < total.Value;
            if (!hasMoreByTotal && list.Value.GetArrayLength() < pageSize) break;
            if (total is > 0 && page * pageSize >= total.Value) break;
            if (list.Value.GetArrayLength() == 0) break;
        }

        if (pagesRead == maximumPages)
        {
            var last = results.LastOrDefault(x => x.Name == $"HistoryPage{maximumPages}");
            if (last?.RecordCount == pageSize)
                results.Add(new PortfolioEndpointResult("HistoryPageLimit", ApiRoot.Host, "INCOMPLETE",
                    null, null, null, totalRecords, null, 0, "达到最多 5 页安全上限；需后续低频补采剩余历史。"));
        }

        if (successful.Count == 0)
            return new PortfolioHistoryValidation(pagesRead, 0, 0, 0, "NO_HISTORY", "历史接口未返回成功调仓记录；当前组合可继续作为空历史样本核验。");

        if (expectedTotal is > 0 && totalRecords < expectedTotal.Value)
            results.Add(new PortfolioEndpointResult("HistoryCoverage", ApiRoot.Host, "INCOMPLETE",
                200, "application/json", null, totalRecords, null, 0,
                $"接口声明历史记录 {expectedTotal.Value} 条，实际仅取得 {totalRecords} 条；不允许将部分历史标记为完整。"));

        var details = successful.Take(maximumDetails).ToArray();
        var detailSuccesses = 0;
        JsonElement? latestDetail = null;
        foreach (var record in details)
        {
            var rbId = ReadIdentifier(record, "rb_id") ?? ReadIdentifier(record, "id");
            if (string.IsNullOrWhiteSpace(rbId)) continue;
            var address = new Uri(ApiRoot,
                $"cubes/rebalancing/show_origin.json?rb_id={Uri.EscapeDataString(rbId)}&cube_symbol={Uri.EscapeDataString(symbol)}");
            var (endpoint, payload) = await ReadJsonPayloadAsync($"RebalanceDetail_{rbId}", address, token);
            results.Add(endpoint);
            if (endpoint.State == "BLOCKED")
                return new PortfolioHistoryValidation(pagesRead, successful.Count, details.Length, detailSuccesses, "BLOCKED", "调仓详情接口受到限流或访问拒绝。");
            if (endpoint.State == "PASS" && payload is { } detail && HasRebalanceDetails(detail))
            {
                detailSuccesses++;
                if (latestDetail is null) latestDetail = detail.Clone();
            }
            else if (endpoint.State == "PASS")
            {
                results[^1] = endpoint with { State = "FAIL", Detail = "调仓详情 JSON 未包含可识别的 rebalancing_histories 数组。" };
            }
        }

        var (consistencyState, consistencyDetail) = await CompareLatestDetailWithCurrentAsync(symbol, latestDetail, token);
        return new PortfolioHistoryValidation(pagesRead, successful.Count, details.Length, detailSuccesses,
            consistencyState, consistencyDetail);
    }

    private void AddRemainingHistoryBlocked(List<PortfolioEndpointResult> results, int fromPage, int maximumPages, int? retryAfter)
    {
        for (var page = fromPage; page <= maximumPages; page++)
            results.Add(new PortfolioEndpointResult($"HistoryPage{page}", ApiRoot.Host, "BLOCKED",
                null, null, null, null, retryAfter, 0, "上游访问受限，已停止后续请求。"));
    }

    private async Task<(PortfolioEndpointResult Result, JsonElement? Payload)> ReadJsonPayloadAsync(
        string name, Uri address, CancellationToken token)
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
                : response.Headers.RetryAfter?.Date is { } date
                    ? (int?)Math.Clamp((date - DateTimeOffset.UtcNow).TotalSeconds, 1, 86400)
                    : null;
            if (status == 429 || status is 401 or 403 or 405 or 418 or 432 or 446 or 451 or 567 ||
                status is >= 300 and < 400)
                return (Make("BLOCKED", status, mediaType, null, null, retryAfter, "历史接口限流或访问受限。"), null);
            if (status == 400 && mediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                var errorBytes = await ReadBoundedAsync(response.Content, deadline.Token);
                using var errorDocument = JsonDocument.Parse(errorBytes);
                var errorCode = ReadBusinessCode(errorDocument.RootElement);
                return (Make(errorCode is 110017 or 400016 or 401 or 403 ? "BLOCKED" : "FAIL", status, mediaType, errorCode, null,
                    retryAfter, errorCode == 110017 ? "雪球业务限流，停止历史采集。" : "历史接口 HTTP 400 业务错误。"), null);
            }
            if (status == 400)
                return (Make("FAIL", status, mediaType, null, null, retryAfter, "历史接口 HTTP 400。"), null);
            if (status != 200)
                return (Make("FAIL", status, mediaType, null, null, retryAfter, "历史接口 HTTP 请求失败。"), null);
            if (mediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
                return (Make("BLOCKED", status, mediaType, null, null, retryAfter, "响应不是 JSON，可能为挑战页。"), null);
            var bytes = await ReadBoundedAsync(response.Content, deadline.Token);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement.Clone();
            var code = ReadBusinessCode(root);
            if (code is { } business && business != 0)
                return (Make(business == 110017 ? "BLOCKED" : "FAIL", status, mediaType, business, null, retryAfter, "雪球业务错误码。"), null);
            if (name.StartsWith("HistoryPage", StringComparison.Ordinal))
            {
                var list = FindArray(root, "list");
                if (list is null)
                    return (Make("FAIL", status, mediaType, code, null, retryAfter, "历史响应缺少 list 数组。"), root);
                return (Make("PASS", status, mediaType, code, list.Value.GetArrayLength(), retryAfter, null), root);
            }
            var detailRows = FindArray(root, "rebalancing_histories");
            var count = detailRows?.GetArrayLength() ?? CountRecords(root);
            return (Make("PASS", status, mediaType, code, count, retryAfter, null), root);

            PortfolioEndpointResult Make(string state, int? httpStatus, string? contentType,
                int? businessCode, int? count, int? retry, string? detail) =>
                new(name, address.Host, state, httpStatus, contentType, businessCode, count, retry,
                    started.ElapsedMilliseconds, detail);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return (new(name, address.Host, "FAIL", null, null, null, null, null, started.ElapsedMilliseconds, "请求超时。"), null);
        }
        catch (JsonException)
        {
            return (new(name, address.Host, "FAIL", 200, "application/json", null, null, null, started.ElapsedMilliseconds, "JSON 格式无效。"), null);
        }
        catch (HttpRequestException)
        {
            return (new(name, address.Host, "FAIL", null, null, null, null, null, started.ElapsedMilliseconds, "网络请求失败。"), null);
        }
        catch (InvalidDataException)
        {
            return (new(name, address.Host, "FAIL", 200, null, null, null, null, started.ElapsedMilliseconds, "响应超过大小限制。"), null);
        }
    }

    private async Task<(string State, string Detail)> CompareLatestDetailWithCurrentAsync(
        string symbol, JsonElement? latestDetail, CancellationToken token)
    {
        if (latestDetail is null)
            return ("INCONCLUSIVE", "没有成功解析的调仓详情，不能推断历史与当前持仓一致。");
        var historyRows = FindArray(latestDetail.Value, "rebalancing_histories");
        if (historyRows is null || historyRows.Value.GetArrayLength() == 0)
            return ("INCONCLUSIVE", "详情未提供完整持仓行，无法与 current 快照进行逐标的核对。");

        // 详情只要含 prev_weight/target_weight 的变动行，就不能冒充完整持仓快照。
        var rows = historyRows.Value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).ToArray();
        if (rows.Length == 0 || rows.Any(x => !TryReadNumber(x, "target_weight", out _) ||
                (ReadString(x, "stock_symbol") is null && ReadString(x, "symbol") is null)))
            return ("INCONCLUSIVE", "调仓详情缺少完整股票代码或目标权重。");
        if (rows.Any(x => TryReadNumber(x, "prev_weight", out _)))
            return ("INCONCLUSIVE", "详情包含前后权重变动行，无法确认它是全量目标持仓快照。");

        var currentAddress = new Uri(ApiRoot, $"cubes/rebalancing/current.json?cube_symbol={Uri.EscapeDataString(symbol)}");
        var (currentResult, currentPayload) = await ReadJsonPayloadAsync("CurrentHoldingConsistency", currentAddress, token);
        if (currentResult.State != "PASS" || currentPayload is null)
            return ("INCONCLUSIVE", "一致性核对所需 current 快照读取失败。");
        var currentRows = FindNestedArray(currentPayload.Value, "last_rb", "holdings");
        if (currentRows is null)
            return ("INCONCLUSIVE", "current 快照缺少 last_rb.holdings。");

        var expected = ToWeightMap(rows);
        var actual = ToWeightMap(currentRows.Value.EnumerateArray().ToArray());
        if (expected.Count != actual.Count || expected.Keys.Except(actual.Keys, StringComparer.OrdinalIgnoreCase).Any())
            return ("MISMATCH", $"历史详情标的数 {expected.Count} 与 current 标的数 {actual.Count} 不一致。");
        var mismatches = expected.Where(pair => !actual.TryGetValue(pair.Key, out var weight) ||
            Math.Abs(weight - pair.Value) > 0.02).Select(x => x.Key).Take(5).ToArray();
        return mismatches.Length == 0
            ? ("MATCH", $"逐标的核对 {expected.Count} 个标的，权重容差 0.02 个百分点。")
            : ("MISMATCH", $"权重不一致标的：{string.Join(", ", mismatches)}。");

        static Dictionary<string, double> ToWeightMap(IEnumerable<JsonElement> elements)
        {
            var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in elements)
            {
                var stock = ReadString(row, "stock_symbol");
                if (string.IsNullOrWhiteSpace(stock)) stock = ReadString(row, "symbol");
                if (string.IsNullOrWhiteSpace(stock)) continue;
                if (!TryReadNumber(row, "target_weight", out var weight) &&
                    !TryReadNumber(row, "weight", out weight)) continue;
                map[stock] = weight;
            }
            return map;
        }
    }

    private static bool HasRebalanceDetails(JsonElement root) =>
        FindArray(root, "rebalancing_histories") is not null ||
        FindNestedArray(root, "data", "rebalancing_histories") is not null;

    private static JsonElement? FindArray(JsonElement root, string property)
    {
        if (root.ValueKind == JsonValueKind.Array) return root;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array) return value;
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty(property, out var nested) && nested.ValueKind == JsonValueKind.Array) return nested;
        return null;
    }

    private static JsonElement? FindNestedArray(JsonElement root, string parent, string property)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty(parent, out var value) && value.ValueKind == JsonValueKind.Object &&
            value.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array) return array;
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty(parent, out var nested) && nested.ValueKind == JsonValueKind.Object &&
            nested.TryGetProperty(property, out var nestedArray) && nestedArray.ValueKind == JsonValueKind.Array) return nestedArray;
        return null;
    }

    private static string? ReadIdentifier(JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static string? ReadString(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? ReadInteger(JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number)) return number;
        return null;
    }

    private static bool TryReadNumber(JsonElement root, string property, out double number)
    {
        number = 0;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var value)) return false;
        if (value.ValueKind == JsonValueKind.Number) return value.TryGetDouble(out number);
        return value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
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
