using System.Globalization;
using System.Net;
using System.Text;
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
    PortfolioHistoryValidation? HistoryValidation = null, bool OwnerVerified = false)
{
    internal bool HasBlocked => Endpoints.Any(x => x.State == "BLOCKED");
    internal bool IdentityVerified => OwnerVerified && Endpoints.Any(x => (x.Name is "BasicInfo" or "CubeSearch") && x.State == "PASS");
    internal bool CanBrowse => IdentityVerified && !HasBlocked && (Endpoints.Any(x => x.Name == "CurrentHolding" && x.State == "PASS" && x.RecordCount > 0) ||
        HistoryValidation is { DetailSuccesses: > 0 });
    internal bool IsComplete => IdentityVerified && Endpoints.All(x => x.State == "PASS") &&
        HistoryValidation is { PagesRead: > 0 } history &&
        (history.SuccessfulRecords == 0 && history.ConsistencyState is "NO_HISTORY" or "NO_SUCCESS" ||
         history.DetailAttempts > 0 && history.DetailSuccesses == history.DetailAttempts && history.ConsistencyState == "MATCH");
    private int CooldownSeconds => Endpoints.Where(x => x.State == "BLOCKED").Max(x => x.RetryAfterSeconds) ?? 1800;

    internal void SavePause(WatchStore store)
    {
        if (Endpoints.FirstOrDefault(x => x.State == "BLOCKED") is not { } blocked) return;
        var reason = blocked.BusinessCode == 110017 || blocked.HttpStatus == 429
            ? XueqiuFailureKind.RateLimited : XueqiuFailureKind.Restricted;
        // 库中只保存整秒，向上取整以免提前解除限制。
        var until = CheckedAt.AddSeconds(CooldownSeconds);
        if (until.Ticks % TimeSpan.TicksPerSecond != 0) until = until.AddSeconds(1);
        store.PauseEndpoint(XueqiuEndpoint.Portfolio, until, new(reason, blocked.HttpStatus, blocked.BusinessCode));
    }

    internal string Report(bool anonymous)
    {
        // Worker 检查点最多 1024 字符，优先保留访问限制和覆盖结论。
        var report = $"{Symbol} {(anonymous ? "匿名" : "登录")} 身份={IdentityVerified} 浏览候选={CanBrowse}" +
            (HasBlocked ? $" 受限，至少等待{CooldownSeconds}秒" : "") +
            (HistoryValidation is { } h ? $" 成功调仓={h.SuccessfulRecords} 复核={h.ConsistencyState}({h.ConsistencyDetail})" : "");
        foreach (var item in Endpoints.OrderByDescending(x => x.State == "BLOCKED"))
            report += $"；{item.Name}={item.State}/{item.HttpStatus}/{item.RecordCount}/{item.ElapsedMilliseconds}ms" +
                (item.BusinessCode is { } code ? $" code={code}" : "") + item.Detail;
        return report.Length > 1024 ? report[..1023] + "…" : report;
    }
}

/// <summary>独立组合 API 会话；仅发起 GET，不与作者时间线会话或退避状态共享。</summary>
internal sealed partial class XueqiuPortfolioApi : IAsyncDisposable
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

        var results = new List<PortfolioEndpointResult>();
        var owners = new HashSet<string>(StringComparer.Ordinal);
        bool conflict = false;
        foreach (var (name, path) in requests.Take(2))
        {
            var (endpoint, payload) = await ReadJsonPayloadAsync(name, new Uri(ApiRoot, path), token);
            if (payload is { } root && endpoint.State == "PASS")
            {
                var matches = (name == "CubeSearch" ? SearchRows(root) : new[] { Data(root) })
                    .Where(x => ReadString(x, "symbol") == symbol).ToArray();
                if (matches.Length > 1 || name == "BasicInfo" && ReadString(Data(root), "symbol") is { } found && found != symbol)
                    conflict = true;
                foreach (var row in matches)
                {
                    var owner = ReadIdentifier(row, "user_id") ?? ReadIdentifier(row, "owner_id") ??
                        ReadIdentifier(Child(row, "user"), "id");
                    if (owner is { Length: > 0 and <= 20 } && owner.All(char.IsAsciiDigit) && owner.Any(c => c != '0'))
                        owners.Add(owner);
                }
                if (matches.Length != 1 || owners.Count > 1)
                    endpoint = endpoint with { State = "FAIL", Detail = "组合身份未唯一命中或主理人冲突。" };
                else endpoint = endpoint with { RecordCount = 1, Detail = owners.Count == 1 ? "代码及主理人可读" : "仅代码可核对" };
            }
            results.Add(endpoint);
            if (endpoint.State == "BLOCKED") return Finish();
        }
        if (conflict || owners.Count > 1 || !results.Any(x => x.State == "PASS")) return Finish();
        PortfolioHistoryValidation? history = null;
        foreach (var (name, path) in requests.Skip(2))
        {
            var (endpoint, payload) = await ReadJsonPayloadAsync(name, new Uri(ApiRoot, path), token);
            if (payload is { } raw && endpoint.State == "PASS")
            {
                var root = Data(raw);
                var snapshot = Child(root, "last_rb");
                var rows = FindArray(snapshot, "holdings");
                var valid = BelongsTo(root, symbol) && BelongsTo(snapshot, symbol) && name switch
                {
                    "CurrentHolding" => rows is { } items && Weights(items, false) is not null,
                    "Quote" => TryReadNumber(root, "net_value", out _) || TryReadNumber(root, "current", out _),
                    "NavHistory" => FindArray(root, "list") is not null || FindArray(raw, "data") is not null,
                    _ => false
                };
                endpoint = endpoint with
                {
                    State = valid ? "PASS" : "FAIL",
                    RecordCount = name == "CurrentHolding" ? rows?.GetArrayLength() : endpoint.RecordCount,
                    Detail = valid ? name == "CurrentHolding" ? $"现金={TryReadNumber(snapshot, "cash", out _)},版本={Key(snapshot) != null}" : null
                        : "字段缺失或格式异常"
                };
            }
            results.Add(endpoint);
            if (endpoint.State == "BLOCKED") break;
            if (name == "CurrentHolding")
            {
                history = await ProbeHistoryDetailsAsync(symbol, results, token);
                if (history.ConsistencyState == "BLOCKED") break;
            }
        }
        return Finish(history);

        PortfolioProbeResult Finish(PortfolioHistoryValidation? validation = null) =>
            new(symbol, DateTimeOffset.UtcNow, results.ToArray(), validation, !conflict && owners.Count == 1);
    }

    private static bool BelongsTo(JsonElement item, string symbol) =>
        Child(item, "cube_symbol").ValueKind == JsonValueKind.Undefined || ReadString(item, "cube_symbol") == symbol;

    private static JsonElement Child(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) ? value : default;

    private static JsonElement Data(JsonElement root) =>
        Child(root, "data") is { ValueKind: JsonValueKind.Object } data ? data : root;

    private static IEnumerable<JsonElement> SearchRows(JsonElement root)
    {
        foreach (var name in new[] { "list", "data", "result", "cubes" })
            if (FindArray(root, name) is { } items) return items.EnumerateArray();
        return [];
    }

    private static string? Key(JsonElement item)
    {
        var id = ReadIdentifier(item, "id");
        var rb = ReadIdentifier(item, "rb_id");
        if (id != null && rb != null && id != rb) return null;
        var key = rb ?? id;
        return key is { Length: > 0 and <= 64 } && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? key : null;
    }

    private static long? Timestamp(JsonElement item) =>
        long.TryParse(ReadIdentifier(item, "updated_at"), NumberStyles.None, CultureInfo.InvariantCulture, out var time)
            && time > 0 ? time : null;

    private async Task<PortfolioHistoryValidation> ProbeHistoryDetailsAsync(
        string symbol, List<PortfolioEndpointResult> results, CancellationToken token)
    {
        var seen = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var successes = new List<JsonElement>();
        int? total = null;
        int pages = 0, rawCount = 0, attempts = 0, parsed = 0;
        bool invalid = false, repeated = false;
        PortfolioHistoryValidation Outcome(string state, string reason) =>
            new(pages, successes.Count, attempts, parsed, state, reason);
        for (int page = 1; page <= 5; page++)
        {
            var address = new Uri(ApiRoot, $"cubes/rebalancing/history.json?cube_symbol={symbol}&page={page}&count=20");
            var (endpoint, payload) = await ReadJsonPayloadAsync($"HistoryPage{page}", address, token);
            results.Add(endpoint);
            if (endpoint.State == "BLOCKED") return Outcome("BLOCKED", "历史访问受限");
            if (endpoint.State != "PASS" || payload is null || FindArray(payload.Value, "list") is not { } list)
                return Outcome("INCOMPLETE", "历史分页不可用");
            pages++;
            int before = seen.Count;
            var root = Data(payload.Value);
            var count = ReadInteger(root, "total_count");
            var alternate = ReadInteger(root, "total") ?? ReadInteger(root, "totalCount");
            if (count != null && alternate != null && count != alternate || !BelongsTo(root, symbol)) invalid = true;
            var declared = count ?? alternate;
            if (declared < 0 || total != null && declared != null && declared != total) invalid = true;
            total ??= declared;
            foreach (var row in list.EnumerateArray())
            {
                rawCount++;
                var status = ReadString(row, "status");
                if (Key(row) is not { } id || string.IsNullOrWhiteSpace(status) ||
                    ReadString(row, "cube_symbol") is { } cube && cube != symbol)
                {
                    invalid = true;
                    continue;
                }
                if (!seen.TryAdd(id, row))
                {
                    repeated = true;
                    if (ReadString(seen[id], "status") != status || Timestamp(seen[id]) != Timestamp(row)) invalid = true;
                    continue;
                }
                if (status.Equals("success", StringComparison.OrdinalIgnoreCase)) successes.Add(row);
            }
            if (invalid || seen.Count == before || total <= seen.Count || list.GetArrayLength() < 20 && total == null) break;
        }

        bool covered = !invalid && !repeated && total == seen.Count;
        results.Add(new("HistoryCoverage", ApiRoot.Host, covered ? "PASS" : "INCOMPLETE", null, null, null, seen.Count, null, 0,
            $"原始={rawCount},唯一={seen.Count},声明={total?.ToString() ?? "未知"},异常={invalid},重复={repeated}"));
        if (invalid) return Outcome("INCOMPLETE", "记录身份、状态或总数异常");
        if (successes.Count == 0)
            return !covered ? Outcome("INCOMPLETE", "覆盖不足") :
                seen.Count == 0 ? Outcome("NO_HISTORY", "已确认空历史") : Outcome("NO_SUCCESS", "只有非成功记录");

        var ordered = successes.OrderByDescending(Timestamp).ToArray();
        bool orderedTime = !repeated && ordered.All(x => Timestamp(x) != null) &&
            (ordered.Length == 1 || Timestamp(ordered[0]) > Timestamp(ordered[1]));
        JsonElement? latest = null;
        foreach (var row in ordered.Take(3))
        {
            var id = Key(row)!;
            var address = new Uri(ApiRoot, $"cubes/rebalancing/show_origin.json?rb_id={id}&cube_symbol={symbol}");
            var (endpoint, payload) = await ReadJsonPayloadAsync($"RebalanceDetail{++attempts}", address, token);
            results.Add(endpoint);
            if (endpoint.State == "BLOCKED") return Outcome("BLOCKED", "详情访问受限");
            if (endpoint.State != "PASS" || payload is null) continue;
            var detail = Detail(payload.Value);
            var rows = FindArray(detail, "rebalancing_histories");
            var sameId = Key(detail) == id;
            var sameCube = BelongsTo(detail, symbol) && (ReadString(detail, "cube_symbol") == symbol ||
                ReadIdentifier(row, "cube_id") is { } cubeId && ReadIdentifier(detail, "cube_id") == cubeId);
            endpoint = endpoint with { RecordCount = rows?.GetArrayLength() };
            var weights = rows is { } lines ? Weights(lines, true) : null;
            bool valid = sameId && sameCube && weights is { Count: > 0 };
            var previous = rows?.EnumerateArray().Count(x => TryReadNumber(x, "prev_weight", out _)) ?? 0;
            results[^1] = endpoint with { State = valid ? "PASS" : "FAIL",
                Detail = $"事件匹配={sameId},组合匹配={sameCube},目标行={weights?.Count},调前行={previous},时间={Timestamp(row) != null}" };
            if (!valid) continue;
            parsed++;
            if (attempts == 1 && orderedTime) latest = detail;
        }
        if (latest == null) return Outcome("INCONCLUSIVE", "无法确定最新成功详情");
        var currentAddress = new Uri(ApiRoot, $"cubes/rebalancing/current.json?cube_symbol={symbol}");
        var (current, body) = await ReadJsonPayloadAsync("CurrentHoldingConsistency", currentAddress, token);
        results.Add(current);
        if (current.State == "BLOCKED") return Outcome("BLOCKED", "复核访问受限");
        if (body == null) return Outcome("INCONCLUSIVE", "复核失败");
        var snapshot = Child(Data(body.Value), "last_rb");
        if (!BelongsTo(Data(body.Value), symbol) || !BelongsTo(snapshot, symbol) || Key(snapshot) != Key(latest.Value) ||
            ReadIdentifier(latest.Value, "cube_id") is { } latestCube && ReadIdentifier(snapshot, "cube_id") != latestCube || FindArray(snapshot, "holdings") is not { } holdings ||
            Weights(holdings, false) is not { } actual)
            return Outcome("INCONCLUSIVE", "持仓版本或证券行无法核对");
        var targets = FindArray(latest.Value, "rebalancing_histories")!.Value;
        var expected = Weights(targets, true)!;
        // 仅报告同版原始数字的逐行相等性，不假设单位或把差异推断成交易。
        if (expected.Count != actual.Count || expected.Keys.Any(k => !actual.ContainsKey(k)))
            return Outcome("INCONCLUSIVE", "标的集合不同，无法确认是否全量");
        if (expected.Any(pair => actual[pair.Key] != pair.Value))
            return Outcome("INCONCLUSIVE", "原始权重不同，待核实单位和口径");
        if (!covered) return Outcome("INCONCLUSIVE", "同版原始权重相等，历史仅部分覆盖");
        return Outcome("MATCH", "同版相同标的原始权重相等，未验证单位");
    }

    private static Dictionary<string, decimal>? Weights(JsonElement rows, bool target)
    {
        var map = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.EnumerateArray())
        {
            var stock = ReadString(row, "stock_symbol") ?? ReadString(row, "symbol");
            if (string.IsNullOrWhiteSpace(stock) || stock != stock.Trim() ||
                !TryReadNumber(row, target ? "target_weight" : "weight", out var weight) ||
                weight is < 0 or > 100 || !map.TryAdd(stock, weight)) return null;
        }
        return map;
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
                return (Make("BLOCKED", status, mediaType, null, null, retryAfter, "组合接口限流或访问受限。"), null);
            if (status == 400 && mediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                var errorBytes = await ReadBoundedAsync(response.Content, deadline.Token);
                using var errorDocument = JsonDocument.Parse(errorBytes);
                var errorCode = ReadBusinessCode(errorDocument.RootElement);
                return (BusinessError(errorCode), null);
            }
            if (status == 400)
                return (Make("FAIL", status, mediaType, null, null, retryAfter, "组合接口 HTTP 400。"), null);
            if (status != 200)
                return (Make("FAIL", status, mediaType, null, null, retryAfter, "组合接口 HTTP 请求失败。"), null);
            if (mediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
                return (Make("BLOCKED", status, mediaType, null, null, retryAfter, "响应不是 JSON，可能为挑战页。"), null);
            var bytes = await ReadBoundedAsync(response.Content, deadline.Token);
            if (LooksLikeHtml(bytes))
                return (Make("BLOCKED", status, mediaType, null, null, retryAfter, "收到 HTML，已停止。"), null);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement.Clone();
            if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                return (Make("FAIL", status, mediaType, null, null, retryAfter, "无效 JSON 根节点"), null);
            var code = ReadBusinessCode(root);
            if (code is { } business && business != 0)
                return (BusinessError(business), null);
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

            PortfolioEndpointResult BusinessError(int? business) =>
                Make(business is 110017 or 400016 or 401 or 403 ? "BLOCKED" : "FAIL", status, mediaType, business,
                    null, retryAfter, business switch
                    {
                        110017 => "雪球业务限流，已停止。",
                        400016 => "请核对雪球登录会话及组合访问权限，已停止。",
                        _ => "雪球业务错误。"
                    });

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
        catch (IOException)
        {
            return (new(name, address.Host, "FAIL", null, null, null, null, null, started.ElapsedMilliseconds, "响应读取中断。"), null);
        }
        catch (InvalidDataException)
        {
            return (new(name, address.Host, "FAIL", 200, null, null, null, null, started.ElapsedMilliseconds, "响应超过大小限制。"), null);
        }
    }

    private static bool LooksLikeHtml(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        foreach (var b in bytes)
            if (b > 32) return b == '<';
        return false;
    }

    private static JsonElement? FindArray(JsonElement root, string property)
    {
        if (root.ValueKind == JsonValueKind.Array) return root;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array) return value;
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty(property, out var nested) && nested.ValueKind == JsonValueKind.Array) return nested;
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

    private static bool TryReadNumber(JsonElement root, string property, out decimal number)
    {
        number = 0;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var value)) return false;
        if (value.ValueKind == JsonValueKind.Number) return value.TryGetDecimal(out number);
        return value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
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
