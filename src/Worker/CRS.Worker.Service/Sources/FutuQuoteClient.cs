using CRS.Worker.Ipc;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRS.Common.Net;

namespace CRS.Worker.Service;

/// <summary>富途只读 REST。只允许查询行情权限和受限标的快照，签名与发送共用同一份字节。</summary>
public sealed class FutuQuoteClient(HttpClient? http = null)
{
    public const string Host = "webapi.futunn.com";
    private static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 2 * 1024 * 1024 };

    internal async Task<(FutuResult Result, DateTimeOffset? Retry)> QueryAsync(FutuCredential credential, string? code, CancellationToken token,
        IReadOnlyList<string>? batch = null, Action<byte[]>? receive = null)
    {
        var path = code is null ? "/api/v1.0/quote/permissions" : "/api/v1.0/quote/snapshot";
        using var request = new HttpRequestMessage(code is null ? HttpMethod.Get : HttpMethod.Post, $"https://{Host}{path}");
        var hash = "";
        if (code is not null)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(new { code_list = batch ?? new[] { code } });
            hash = Convert.ToHexStringLower(SHA256.HashData(body));
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new("application/json");
        }
        Sign(request, credential, path, "", hash);
        using var response = await (http ?? Shared).SendAsync(request, token);
        var retry = response.Headers.RetryAfter;
        var until = retry?.Date ?? (DateTimeOffset.UtcNow + retry?.Delta);
        if (!response.IsSuccessStatusCode)
            return (new((int)response.StatusCode switch
            {
                401 or 403 => "AuthorizationFailed", 429 => "RateLimited", _ => "Unavailable"
            }), until);

        // 响应有用户标识及自由文本，严禁将原始 JSON 或供应商错误消息发回桌面。
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var root = doc.RootElement;
        var ret = root.GetProperty("ret_code").GetInt32();
        if (ret != 0)
            return (new(ret switch
            {
                -11 => "RateLimited", -9 => "PermissionDenied", -7 or -8 => "InvalidSymbol",
                -3 when code is null => "AuthorizationFailed", -13 => "QuotaUnavailable", _ => "Unavailable"
            }), until);
        var data = root.GetProperty("data");
        if (batch is not null)
        {
            var rows = ProjectSnapshots(data, batch);
            if (rows is null) return (new("InvalidResponse"), null);
            receive!(rows);
            return (new("Connected"), null);
        }
        return (code is null ? Permissions(data) : Snapshot(data, code), null);
    }

    // 签名原文为 时间戳、方法、路径、查询串、正文摘要，查询串与实际发送的字节一致。
    private static void Sign(HttpRequestMessage request, FutuCredential credential, string path, string query, string hash)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var message = Encoding.UTF8.GetBytes($"{timestamp}\n{request.Method.Method}\n{path}\n{query}\n{hash}");
        using (var rsa = RSA.Create())
        {
            rsa.ImportPkcs8PrivateKey(credential.PrivateKey, out _);
            var signature = rsa.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.Headers.TryAddWithoutValidation("Authorization", Convert.ToBase64String(signature));
        }
        request.Headers.Add("X-Timestamp", timestamp);
        request.Headers.Add("X-Nonce", Guid.NewGuid().ToString("N"));
        request.Headers.Add("X-Api-Key", credential.AppKey);
    }

    /// <summary>
    /// 港股年报与分红。路径和查询串由固定表生成，代码已在调用方校验。
    /// 返回投影后的公开字段；无数据和未知代码返回空数组，由插件记为缺失。
    /// </summary>
    internal async Task<(string Status, byte[]? Body, DateTimeOffset? Retry)> FundamentalsAsync(FutuCredential credential,
        string code, string kind, CancellationToken token)
    {
        var (path, query) = kind switch
        {
            "income" or "balance" or "cashflow" or "indicators" => ($"/api/v1.0/quote/{code}/financials/statements",
                $"statement_type={kind switch { "income" => 1, "balance" => 2, "cashflow" => 3, _ => 4 }}&financial_type=7&limit=6"),
            "dividends" => ($"/api/v1.0/quote/{code}/corporate-actions/dividends", ""),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{Host}{path}" + (query.Length == 0 ? "" : "?" + query));
        Sign(request, credential, path, query, "");
        using var response = await (http ?? Shared).SendAsync(request, token);
        var retry = response.Headers.RetryAfter;
        var until = retry?.Date ?? (DateTimeOffset.UtcNow + retry?.Delta);
        if (!response.IsSuccessStatusCode)
            return ((int)response.StatusCode switch { 401 or 403 => "AuthorizationFailed", 429 => "RateLimited", _ => "Unavailable" }, null, until);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var root = doc.RootElement;
        var ret = root.GetProperty("ret_code").GetInt32();
        if (ret is -10 or -7) return ("Connected", "[]"u8.ToArray(), null);
        if (ret != 0)
            return (ret switch { -11 => "RateLimited", -9 => "PermissionDenied", -13 => "QuotaUnavailable", _ => "Unavailable" }, null, until);
        var data = root.GetProperty("data");
        return ("Connected", kind == "dividends" ? ProjectDividends(data) : ProjectStatements(data), null);
    }

    // 只保留年报期的财年、币种、准则、审计意见、报表结构和数值字段，字段名为供应商英文名。
    internal static byte[] ProjectStatements(JsonElement data)
    {
        var reports = new List<object>();
        foreach (var report in data.GetProperty("report_list").EnumerateArray())
        {
            if (Int(report, "financial_type") != 7) continue;
            var items = new List<object>();
            foreach (var item in report.GetProperty("item_list").EnumerateArray())
            {
                if (!item.TryGetProperty("data", out var value) || value.ValueKind != JsonValueKind.Number) continue;
                items.Add(new
                {
                    Id = item.GetProperty("field_id").GetInt32(), Name = Text(item, "display_name", 80),
                    Percent = Text(item, "value_type", 16) == "percent", Value = value.GetDecimal()
                });
            }
            reports.Add(new
            {
                Year = Int(report, "fiscal_year"), Date = Long(report, "date_time"), Currency = Text(report, "currency_code", 8),
                Standards = Text(report, "accounting_standards", 40), Auditor = Text(report, "auditor_report", 80),
                Structure = Text(report, "structure_name", 40), Items = items
            });
        }
        return JsonSerializer.SerializeToUtf8Bytes(reports);
    }

    internal static byte[] ProjectDividends(JsonElement data)
    {
        var rows = new List<object>();
        foreach (var row in data.GetProperty("dividend_list").EnumerateArray())
        {
            rows.Add(new
            {
                Year = Text(row, "fiscal_year", 8), Process = Text(row, "process", 20), Statement = Text(row, "statement", 120),
                PerShare = row.TryGetProperty("dividend_per_share", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDecimal() : (decimal?)null,
                Currency = Text(row, "currency", 8), ExDate = Text(row, "ex_date", 12), PayDate = Text(row, "dividend_payable_date", 12),
                Published = Text(row, "pub_date", 12)
            });
        }
        return JsonSerializer.SerializeToUtf8Bytes(rows);
    }

    private static string? Text(JsonElement row, string key, int max) =>
        row.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } s
            ? s.Length <= max ? s : s[..max] : null;
    private static int? Int(JsonElement row, string key) =>
        row.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
    private static long? Long(JsonElement row, string key) =>
        row.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    // 只投影公开行情字段。单股停牌或缺失不能当作整批失败，不接受重复或未请求的代码。
    internal static byte[]? ProjectSnapshots(JsonElement data, IReadOnlyList<string> codes)
    {
        var pending = codes.ToHashSet(StringComparer.Ordinal);
        var rows = new List<object>();
        foreach (var item in data.GetProperty("snapshot_list").EnumerateArray())
        {
            var code = item.GetProperty("code").GetString();
            if (code is null || !pending.Remove(code)) return null;
            decimal? Number(string key) => item.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null
                ? value.GetDecimal() : null;
            DateTimeOffset? Time(string key) => item.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null &&
                value.GetInt64() > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(value.GetInt64()) : null;
            var status = item.TryGetProperty("sec_status", out var state) ? state.GetString() : null;
            rows.Add(new
            {
                Code = code, Status = status is "NORMAL" or "SUSPENDED" or "DELISTED" ? status : "UNKNOWN",
                Price = Number("last_price"), Updated = Time("update_time"), Listed = Time("listing_date"),
                Pe = Number("pe_ttm_ratio"), Pb = Number("pb_ratio"), Yield = Number("dividend_ratio_ttm") / 100m,
                MarketCap = Number("total_market_val"), Turnover = Number("turnover")
            });
        }
        return JsonSerializer.SerializeToUtf8Bytes(rows);
    }

    private static FutuResult Permissions(JsonElement data)
    {
        if (!data.GetProperty("open_api_granted").GetBoolean()) return new("PermissionDenied");
        var limits = data.GetProperty("quotas");
        var hk = "NONE";
        var us = "NONE";
        foreach (var market in data.GetProperty("markets").EnumerateArray())
        {
            var region = market.GetProperty("market").GetString();
            if (region is not ("HK" or "US")) continue;
            foreach (var item in market.GetProperty("items").EnumerateArray())
            {
                if (item.GetProperty("category").GetString() != "stock") continue;
                var level = item.GetProperty("level").GetString();
                if (level is not ("LV1" or "LV2" or "LV3" or "SF" or "NONE")) return new("InvalidResponse");
                if (region == "HK") hk = level;
                else us = level;
            }
        }
        return new("Connected", new(hk, us, limits.GetProperty("sub_limit").GetInt32(), limits.GetProperty("history_kline_limit").GetInt32()));
    }

    private static FutuResult Snapshot(JsonElement data, string code)
    {
        foreach (var item in data.GetProperty("snapshot_list").EnumerateArray())
        {
            if (item.GetProperty("code").GetString() != code) continue;
            var time = item.GetProperty("update_time").GetInt64();
            var suspended = item.TryGetProperty("sec_status", out var status) && status.GetString() == "SUSPENDED";
            if (!item.TryGetProperty("last_price", out var price) || price.ValueKind != JsonValueKind.Number || price.GetDecimal() <= 0)
                return new(suspended ? "Suspended" : "NoData");
            return new("Connected", Snapshot: new(code, price.GetDecimal(),
                time > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(time) : null, suspended));
        }
        return new("NoData");
    }
}
