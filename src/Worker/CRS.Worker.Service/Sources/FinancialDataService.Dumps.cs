using System.Globalization;
using System.Text.Json;
using CRS.Common.Net;
using CRS.Worker.Abstractions;

namespace CRS.Worker.Service;

/// <summary>
/// 同花顺全市场文件：先经 HITHINK 预算取预签名链接，再经 HITHINK-DUMP 预算下载到调用插件的 datasets 目录。
/// 插件只得到文件名、摘要和字节数，解析在插件内完成。
/// </summary>
public sealed partial class FinancialDataService
{
    internal const string DumpDirectory = "datasets";
    internal static readonly TimeSpan DumpRetention = TimeSpan.FromHours(48);

    private static readonly Dictionary<string, string> DumpRoutes = new(StringComparer.Ordinal)
    {
        ["daily-k"] = "/api/dump/market-dumps/daily-k/download-url",
        ["daily-k-10d"] = "/api/dump/market-dumps/daily-k-10d/download-url",
        ["adjustment-factors"] = "/api/dump/market-dumps/adjustment-factors/download-url"
    };

    public async Task<FinancialDumpReply> StageDumpAsync(string caller, string pluginDataDirectory, FinancialDumpRequest request, CancellationToken token)
    {
        if (request.Version != FinancialDumpRequest.CurrentVersion) return new("UnsupportedVersion");
        if (request.Dump?.StartsWith("filing-", StringComparison.Ordinal) == true)
            return caller == ResearchPluginId ? await StageFilingAsync(pluginDataDirectory, request.Dump, token) : new("Forbidden");
        if (!DumpRoutes.TryGetValue(request.Dump ?? "", out var route)) return new("InvalidRequest");
        var directory = Path.Combine(pluginDataDirectory, DumpDirectory);
        HithinkDumpClient.Sweep(directory, DateTimeOffset.UtcNow, DumpRetention);
        // 链接约 5 分钟过期。过期或 S3 拒绝时只重新取一次链接，不循环。
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var link = await FetchPathAsync(caller, route, token);
            if (link.Status != "Ok") return new(link.Status);
            if (!TryReadLink(link.Response!, out var url, out var expires)) return new("InvalidResponse");
            if (dumps.Reject(url, expires) is { } rejected)
            {
                if (rejected == "Expired" && attempt == 0) continue;
                return new(rejected);
            }
            var retrieved = CRS.Timing.BeijingClock.Now;
            try
            {
                using var lease = await sources.AcquireAsync(caller, HithinkDumpClient.BudgetHost, new(DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0), token);
                try
                {
                    var file = await dumps.DownloadAsync(url!, directory, token);
                    lease.Complete(200);
                    return new("Ok", file.FileName, file.Sha256, file.Length, retrieved);
                }
                catch (HithinkFinanceException error) when (error.Status == 410 && attempt == 0)
                {
                    // 预签名链接被 S3 拒绝通常是刚好过期，不计入来源冷却。
                    lease.Complete(200);
                }
                catch (HithinkFinanceException error)
                {
                    lease.Complete(error.Status switch { 507 or 413 or 410 => 200, var s => s });
                    return new(error.Status switch { 507 => "DiskFull", 413 => "PayloadTooLarge", 410 => "Expired", 429 => "RateLimited", _ => "Unavailable" });
                }
            }
            catch (SourceBudgetUnavailableException) { return new("RateLimited"); }
        }
        return new("Expired");
    }

    private static bool TryReadLink(byte[] body, out Uri? url, out DateTimeOffset? expires)
    {
        url = null; expires = null;
        try
        {
            using var json = JsonDocument.Parse(body);
            var data = json.RootElement.GetProperty("data");
            if (data.ValueKind != JsonValueKind.Object) return false;
            if (data.GetProperty("presigned_url").GetString() is not { Length: > 0 and <= 4096 } text || !Uri.TryCreate(text, UriKind.Absolute, out url)) return false;
            if (data.GetProperty("presigned_url_expires_at").GetString() is not { } at ||
                !DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                return false;
            expires = parsed;
            return true;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException) { return false; }
    }
}
