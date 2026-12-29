using System.Text.RegularExpressions;
using CRS.Domain;
using Microsoft.Extensions.Logging;

namespace CRS.Infrastructure;

/// <summary>
/// 通过调用方提供的 HttpClient 建立可取消的 IBKR Flex 下载服务。只调用固定的 SendRequest 与 GetStatement，
/// 按官方错误码区分“稍后重试”“令牌失效”“配置错误”，并遵守单令牌每秒 1 次、每分钟 10 次的限额。
/// </summary>
public sealed class FlexClient(HttpClient client, ILogger<FlexClient>? log = null, FlexPacing? pacing = null)
{
    private const string BaseUrl = "https://ndcdyn.interactivebrokers.com/AccountManagement/FlexWebService/";
    // 官方错误码表：生成中、数据未就绪或服务端负载高，可对同一引用码稍后重试。
    private static readonly HashSet<string> NotReady = ["1001", "1004", "1005", "1006", "1007", "1008", "1009", "1019", "1021"];
    private readonly FlexPacing pacing = pacing ?? FlexPacing.Shared;

    /// <summary>发送生成请求并有限轮询获取 XML；令牌仅驻留调用期间，不写入日志。</summary>
    public async Task<byte[]> DownloadAsync(string queryId, string token, DateOnly from, DateOnly to, CancellationToken cancellation)
    {
        queryId = queryId.Trim(); token = token.Trim();
        if (!Regex.IsMatch(queryId, "^[0-9]+$") || token.Length == 0) throw new CrsException("请填写数字查询 ID 和服务令牌。");
        if (from > to) throw new CrsException("开始日期不能晚于结束日期。");
        var reply = XmlFields.ReadXml(await RequestAsync("SendRequest", token, new() { ["q"] = queryId, ["t"] = token, ["v"] = "3", ["fd"] = from.ToString("yyyyMMdd"), ["td"] = to.ToString("yyyyMMdd") }, cancellation));
        var root = reply.Root;
        if (root?.Name != "FlexStatementResponse" || root.Element("Status")?.Value != "Success") throw Error(root?.Element("ErrorCode")?.Value, "报告生成请求未被接受");
        var reference = root.Element("ReferenceCode")?.Value.Trim() ?? "";
        if (!Regex.IsMatch(reference, "^[A-Za-z0-9_-]{1,128}$")) throw new CrsException("IBKR 报告引用码无效。");
        // 忽略服务返回的 URL，始终向固定 HTTPS 域名发送令牌；只对同一引用码轮询，不重复提交生成请求。
        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(Math.Min(2 * attempt, 8)), cancellation);
            var bytes = await RequestAsync("GetStatement", token, new() { ["q"] = reference, ["t"] = token, ["v"] = "3" }, cancellation);
            var document = XmlFields.ReadXml(bytes);
            if (document.Root?.Name == "FlexQueryResponse" && XmlFields.Optional(document.Root, "type", "AF") == "AF") return bytes;
            var code = document.Root?.Element("ErrorCode")?.Value;
            if (code is null || !NotReady.Contains(code)) throw Error(code, "无法获取 Activity Flex XML");
        }
        throw new FlexException(FlexFailure.NotReady, null, "报告尚未生成，请稍后重试。");
    }

    /// <summary>对固定官方端点限量读取响应，网络错误转换为不含令牌的说明。</summary>
    private async Task<byte[]> RequestAsync(string endpoint, string token, Dictionary<string, string> parameters, CancellationToken cancellation)
    {
        await pacing.WaitAsync(token, cancellation);
        try
        {
            using var response = await client.GetAsync(BaseUrl + endpoint + "?" + string.Join('&', parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value))), HttpCompletionOption.ResponseHeadersRead, cancellation);
            if (!response.IsSuccessStatusCode) throw new FlexException(FlexFailure.Unavailable, null, $"IBKR 返回 HTTP {(int)response.StatusCode}，请检查网络或访问限制。");
            using var stream = await response.Content.ReadAsStreamAsync(cancellation); using var buffer = new MemoryStream(); var chunk = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(chunk, cancellation)) > 0)
            {
                if (buffer.Length + count > XmlFields.MaxBytes) throw new CrsException("IBKR 报告超过 25 MB，请缩短查询期间。");
                buffer.Write(chunk, 0, count);
            }
            return buffer.ToArray();
        }
        catch (HttpRequestException) { log?.LogWarning("Flex 网络请求失败"); throw new FlexException(FlexFailure.Unavailable, null, "无法连接 IBKR，请检查代理、证书及网络设置。"); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new FlexException(FlexFailure.Unavailable, null, "IBKR 连接超时，请稍后重试。"); }
    }

    /// <summary>只展示经过验证的数字错误码，丢弃服务返回的任意描述与 URL。</summary>
    private FlexException Error(string? code, string stage)
    {
        code = code is not null && Regex.IsMatch(code, "^[0-9]{1,6}$") ? code : null;
        var kind = code switch
        {
            "1012" or "1015" => FlexFailure.TokenInvalid,
            "1013" => FlexFailure.IpRestricted,
            "1018" => FlexFailure.RateLimited,
            "1014" or "1016" or "1017" => FlexFailure.Configuration,
            not null when NotReady.Contains(code) => FlexFailure.NotReady,
            _ => FlexFailure.Rejected
        };
        if (kind == FlexFailure.RateLimited) pacing.Cooldown(TimeSpan.FromMinutes(1));
        var advice = kind switch
        {
            FlexFailure.TokenInvalid => "服务令牌已过期或无效，请在 IBKR 门户重新生成并在设置中替换",
            FlexFailure.IpRestricted => "令牌绑定的 IP 与当前出口不一致，请在 IBKR 门户调整或取消 IP 限制",
            FlexFailure.RateLimited => "请求过于频繁，请一分钟后重试",
            FlexFailure.Configuration => "请检查查询 ID 与查询模板",
            FlexFailure.NotReady => "报告尚未生成，请稍后重试",
            _ => "请检查令牌及查询模板"
        };
        return new(kind, code, $"IBKR {stage}{(code is null ? "" : $"（错误码 {code}）")}，{advice}。");
    }
}

public enum FlexFailure { Unavailable, NotReady, RateLimited, TokenInvalid, IpRestricted, Configuration, Rejected }

/// <summary>Flex 失败的固定分类。消息只含数字错误码和固定建议，不含令牌、引用码或上游正文。</summary>
public sealed class FlexException(FlexFailure kind, string? code, string message) : CrsException(message)
{
    public FlexFailure Kind { get; } = kind;
    public string? Code { get; } = code;
    /// <summary>令牌失效或 IP 受限时，自动更新须停用，等待用户在门户处理。</summary>
    public bool RequiresUserAction => Kind is FlexFailure.TokenInvalid or FlexFailure.IpRestricted or FlexFailure.Configuration;
}

/// <summary>
/// 单令牌节流：官方限额为每秒 1 次、每分钟 10 次（每个令牌）。SendRequest 与 GetStatement 共用预算；
/// 收到 1018 后整体冷却。按令牌摘要分桶，进程内共享，不保存令牌本身。
/// </summary>
public sealed class FlexPacing(TimeProvider? clock = null)
{
    public static FlexPacing Shared { get; } = new();
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, Queue<DateTimeOffset>> sent = new(StringComparer.Ordinal);
    private DateTimeOffset blockedUntil;

    public async Task WaitAsync(string token, CancellationToken cancellation)
    {
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));
        await gate.WaitAsync(cancellation);
        try
        {
            while (true)
            {
                var now = clock.GetUtcNow();
                if (blockedUntil > now) throw new FlexException(FlexFailure.RateLimited, "1018", "IBKR 请求过于频繁，请一分钟后重试。");
                if (!sent.TryGetValue(key, out var history)) sent[key] = history = new();
                while (history.Count > 0 && now - history.Peek() >= TimeSpan.FromMinutes(1)) history.Dequeue();
                var wait = TimeSpan.Zero;
                if (history.Count >= 10) wait = history.Peek() + TimeSpan.FromMinutes(1) - now;
                else if (history.Count > 0 && now - history.Last() < TimeSpan.FromMilliseconds(1100)) wait = history.Last() + TimeSpan.FromMilliseconds(1100) - now;
                if (wait <= TimeSpan.Zero) { history.Enqueue(now); return; }
                // 超过 20 秒的等待不阻塞界面，直接提示稍后重试。
                if (wait > TimeSpan.FromSeconds(20)) throw new FlexException(FlexFailure.RateLimited, null, "IBKR 请求次数已达每分钟上限，请稍后重试。");
                await Task.Delay(wait, clock, cancellation);
            }
        }
        finally { gate.Release(); }
    }

    public void Cooldown(TimeSpan duration)
    {
        var until = clock.GetUtcNow() + duration;
        if (until > blockedUntil) blockedUntil = until;
    }
}
