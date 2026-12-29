using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CRS.Worker.Service;

/// <summary>
/// 富途交易只读查询。路径只能由 <see cref="FutuTradeQuery"/> 的固定工厂生成，且只发 GET；
/// 本类型不包含下单、改单、撤单或二次确认接口，也不接受调用方自定义路径。
/// </summary>
public sealed class FutuTradeClient(HttpClient? http = null)
{
    private static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 512 * 1024 };

    internal async Task<FutuTradeResponse> GetAsync(FutuCredential credential, FutuTradeQuery query, CancellationToken token)
    {
        var target = query.Query.Length == 0 ? query.Path : query.Path + "?" + query.Query;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{FutuQuoteClient.Host}{target}");
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        // 原始查询串与实际发送的完全一致；无请求体时第 5 行为空字符串。
        var message = Encoding.UTF8.GetBytes($"{timestamp}\nGET\n{query.Path}\n{query.Query}\n");
        using (var rsa = RSA.Create())
        {
            rsa.ImportPkcs8PrivateKey(credential.PrivateKey, out _);
            request.Headers.TryAddWithoutValidation("Authorization",
                Convert.ToBase64String(rsa.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)));
        }
        request.Headers.Add("X-Timestamp", timestamp);
        request.Headers.Add("X-Nonce", Guid.NewGuid().ToString("N"));
        request.Headers.Add("X-Api-Key", credential.AppKey);
        using var response = await (http ?? Shared).SendAsync(request, token);
        var status = (int)response.StatusCode;
        var retry = response.Headers.RetryAfter;
        var until = retry?.Date ?? (DateTimeOffset.UtcNow + retry?.Delta);
        if (!response.IsSuccessStatusCode)
            return new(status, status switch { 401 or 403 => "AuthorizationFailed", 429 => "RateLimited", _ => "Unavailable" }, null, null, until);

        // 响应含账户、金额和自由文本，只在 Worker 内存中解析；errmsg 和原文都不离开本方法的调用方。
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return new(status, "InvalidResponse", null, null, null);
        int? code = root.TryGetProperty("errcode", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var c) ? c : null;
        if (root.TryGetProperty("ret_code", out var ret) && ret.ValueKind == JsonValueKind.Number && ret.TryGetInt32(out var r) && r != 0)
            return new(status, r switch { -11 => "RateLimited", -3 or -9 => "PermissionDenied", _ => "BusinessError" }, r, null, until);
        var state = root.TryGetProperty("s", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        if (state == "ok") return new(status, "Ok", code, root.TryGetProperty("d", out var d) ? d.Clone() : null, null);
        if (state == "error") return new(status, "BusinessError", code, null, until);
        return new(status, "InvalidResponse", code, null, null);
    }
}

internal sealed record FutuTradeResponse(int Http, string Status, int? ErrorCode, JsonElement? Data, DateTimeOffset? Retry);

/// <summary>只读查询白名单。账户和订单标识只在 Worker 内部流转，从不进入诊断报告。</summary>
internal sealed record FutuTradeQuery(string Endpoint, string Path, string Query)
{
    private const string Root = "/api/v1.0/accounts/";
    internal static readonly string[] Markets = ["HK", "US", "HKCC"];

    public static FutuTradeQuery Accounts() => new("accounts", Root + "authorized_trd_accs", "");
    public static FutuTradeQuery Funds(string account) => new("funds", $"{Root}{Id(account)}/funds", "currency=USD");
    public static FutuTradeQuery Positions(string account) => new("positions", $"{Root}{Id(account)}/positions", "");
    public static FutuTradeQuery Fills(string account, string market, long start, long end, string? page = null) =>
        new("fills", $"{Root}{Id(account)}/fills_history",
            (page is null ? "" : $"page_flag={Cursor(page)}&") + $"page_size=50&start={Time(start)}&end={Time(end)}&trd_market={Market(market)}");
    public static FutuTradeQuery CashLogs(string account, long start, long end, string? page = null) =>
        new("cash-logs", $"{Root}{Id(account)}/cash_logs", $"begin_time={Time(start)}&end_time={Time(end)}&page_size=20" + (page is null ? "" : $"&page_flag={Cursor(page)}"));
    public static FutuTradeQuery Fees(string account, string order) => new("fees", $"{Root}{Id(account)}/orders/{Id(order)}/fees", "");

    /// <summary>分页游标原样放进查询串并参与签名，所以只接受无需 URL 编码的字符。</summary>
    public static bool IsSafeCursor(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(x => char.IsAsciiLetterOrDigit(x) || x is '-' or '_' or '.');

    private static string Id(string value) =>
        value is { Length: > 0 and <= 32 } && value.All(char.IsAsciiLetterOrDigit) ? value : throw new InvalidDataException("Invalid identifier.");
    private static string Market(string value) => Markets.Contains(value) ? value : throw new InvalidDataException("Invalid market.");
    private static string Cursor(string value) => IsSafeCursor(value) ? value : throw new InvalidDataException("Invalid cursor.");
    private static string Time(long value) => value > 0 ? value.ToString(CultureInfo.InvariantCulture) : throw new InvalidDataException("Invalid time.");
}
