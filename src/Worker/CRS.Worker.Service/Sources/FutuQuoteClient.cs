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
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var message = Encoding.UTF8.GetBytes($"{timestamp}\n{request.Method.Method}\n{path}\n\n{hash}");
        using (var rsa = RSA.Create())
        {
            rsa.ImportPkcs8PrivateKey(credential.PrivateKey, out _);
            var signature = rsa.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.Headers.TryAddWithoutValidation("Authorization", Convert.ToBase64String(signature));
        }
        request.Headers.Add("X-Timestamp", timestamp);
        request.Headers.Add("X-Nonce", Guid.NewGuid().ToString("N"));
        request.Headers.Add("X-Api-Key", credential.AppKey);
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
