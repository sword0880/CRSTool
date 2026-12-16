using System.Text.Json;
using CRS.Common.Concurrency;

namespace CRS.Common.Net;

public sealed class HithinkFinanceException(string message, int status = 0) : IOException(message)
{
    public int Status { get; } = status;
}

/// <summary>Authenticated read-only financial data requests. Credentials are never included in results.</summary>
public sealed class HithinkFinanceClient(HttpClient? transport = null)
{
    public const string Host = "fuyao.aicubes.cn";
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10), MaxConnectionsPerServer = 2
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly BoundedWorkAdmission Admission = new(2, 4, TimeSpan.FromSeconds(3));
    public async Task<byte[]> GetAsync(string path, string? key, CancellationToken token)
    {
        if (!path.StartsWith("/api/fund/holders/top?", StringComparison.Ordinal) &&
            !path.StartsWith("/api/a-share-index/prices/historical?", StringComparison.Ordinal))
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
            if (response.Content.Headers.ContentLength > limit) throw new HithinkFinanceException("同花顺响应超限。");
            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var output = new MemoryStream();
            var buffer = new byte[16384];
            int count;
            while ((count = await input.ReadAsync(buffer, deadline.Token)) > 0)
            {
                if (output.Length + count > limit) throw new HithinkFinanceException("同花顺响应超限。");
                output.Write(buffer, 0, count);
            }
            var bytes = output.ToArray();
            using var json = JsonDocument.Parse(bytes);
            var code = json.RootElement.GetProperty("code").GetInt32();
            if (code != 0) throw new HithinkFinanceException($"同花顺业务错误 {code}。", code switch { 2001 => 401, 2003 or 2004 => 403, 4001 => 429, >= 5000 => 503, _ => 0 });
            if (json.RootElement.GetProperty("data").ValueKind != JsonValueKind.Object) throw new HithinkFinanceException("同花顺响应数据无效。");
            return bytes;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new HithinkFinanceException("同花顺请求超时。", 503); }
        catch (HttpRequestException) { throw new HithinkFinanceException("同花顺连接失败。", 503); }
        catch (WorkAdmissionException) { throw new HithinkFinanceException("同花顺请求繁忙。", 429); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new HithinkFinanceException("同花顺响应格式无效。"); }
    }

    public static DateOnly BeijingDate(long unixMilliseconds) => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).ToOffset(TimeSpan.FromHours(8)).DateTime);
    public static long BeijingMilliseconds(DateOnly date) => new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
}
