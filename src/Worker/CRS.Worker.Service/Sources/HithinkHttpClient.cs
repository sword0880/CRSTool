using System.Text.Json;
using CRS.Common.Concurrency;
using CRS.Common.Net;

namespace CRS.Worker.Service;

public sealed class HithinkFinanceException(string message, int status = 0) : IOException(message)
{
    public int Status { get; } = status;
}

/// <summary>同花顺只读适配器。仅由 Worker 使用，凭据不进入响应。</summary>
public sealed class HithinkHttpClient(HttpClient? transport = null)
{
    public const string Host = "fuyao.aicubes.cn";
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10), MaxConnectionsPerServer = 2
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly BoundedWorkAdmission Admission = new(2, 4, TimeSpan.FromSeconds(3));
    // 原有两条路径的 data 必须是对象。研究数据集的返回结构由 P0 实测确认，允许对象或数组。
    private static readonly HashSet<string> LegacyRoutes = new(StringComparer.Ordinal)
    {
        "/api/fund/holders/top", "/api/a-share-index/prices/historical"
    };
    internal static readonly HashSet<string> DatasetRoutes = new(StringComparer.Ordinal)
    {
        "/api/meta/tickers/list",
        "/api/a-share/valuations/snapshot",
        "/api/a-share/financials/income-statements-batch",
        "/api/a-share/financials/balance-sheets-batch",
        "/api/a-share/financials/cash-flow-statements-batch",
        "/api/a-share/financials/indicators",
        "/api/a-share-index/catalog/ths-index-list",
        "/api/a-share-index/constituents/ths-stock-list",
        "/api/dump/market-dumps/daily-k/download-url",
        "/api/dump/market-dumps/daily-k-10d/download-url",
        "/api/dump/market-dumps/adjustment-factors/download-url"
    };

    public async Task<byte[]> GetAsync(string path, string? key, CancellationToken token)
    {
        var separator = path.IndexOf('?');
        var route = separator < 0 ? path : path[..separator];
        var legacy = separator > 0 && LegacyRoutes.Contains(route);
        if (!legacy && !DatasetRoutes.Contains(route))
            throw new ArgumentException("Unsupported financial data endpoint.", nameof(path));
        if (string.IsNullOrWhiteSpace(key)) throw new HithinkFinanceException("同花顺 API Key 未配置。", 401);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var admission = await Admission.EnterAsync(deadline.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://" + Host + path);
            request.Headers.Add("X-api-key", key.Trim());
            using var response = await (transport ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode != System.Net.HttpStatusCode.OK) throw new HithinkFinanceException($"同花顺 HTTP {(int)response.StatusCode}", (int)response.StatusCode);
            const int limit = 4 * 1024 * 1024;
            byte[] bytes;
            try { bytes = await BoundedContentReader.ReadAsync(response.Content, limit, deadline.Token); }
            catch (InvalidDataException) { throw new HithinkFinanceException("同花顺响应超限。"); }
            using var json = JsonDocument.Parse(bytes);
            var code = json.RootElement.GetProperty("code").GetInt32();
            if (code != 0) throw new HithinkFinanceException($"同花顺业务错误 {code}。", code switch { 2001 or 2002 => 401, 2003 or 2004 => 403, 4001 => 429, 4040 => 404, >= 5000 => 503, _ => 0 });
            var kind = json.RootElement.GetProperty("data").ValueKind;
            if (kind != JsonValueKind.Object && (legacy || kind != JsonValueKind.Array)) throw new HithinkFinanceException("同花顺响应数据无效。");
            return bytes;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new HithinkFinanceException("同花顺请求超时。", 503); }
        catch (IOException error) when (error is not HithinkFinanceException) { throw new HithinkFinanceException("同花顺响应中断。", 503); }
        catch (HttpRequestException) { throw new HithinkFinanceException("同花顺连接失败。", 503); }
        catch (WorkAdmissionException) { throw new HithinkFinanceException("同花顺请求繁忙。", 429); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new HithinkFinanceException("同花顺响应格式无效。"); }
    }
}
