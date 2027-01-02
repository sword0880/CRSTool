using System.Globalization;
using System.IO;
using System.Text.Json;
using CRS.Application.Abstractions;
using CRS.ExchangeRates;
using CRS.Infrastructure;
using CRS.Worker.Ipc;

/// <summary>真实样本验收只从 Worker SQLCipher 读取汇率，不再接受桌面 JSON 配置目录。</summary>
internal static class WorkerExchangeRateLoader
{
    private static readonly BackgroundPipeClient Client = new();

    // 仅通过下方只读加载器核对技术取值。外汇局工作簿行号、单位及来源见 REAL_SAMPLE_PROGRESS.md。
    internal static void CheckYearEndEvidence()
    {
        var matches = true;
        foreach (var (date, usd, hkd) in new[]
        {
            (new DateOnly(2022, 12, 30), 6.9646m, 0.89327m),
            (new DateOnly(2023, 12, 29), 7.0827m, 0.90622m)
        })
        {
            var provider = Load(date.Year);
            foreach (var (currency, expected) in new[] { ("USD", usd), ("HKD", hkd) })
            {
                var rate = provider.Get(date.Year, currency);
                var sameDate = rate.Start == date && rate.End == date;
                var sameQuote = rate.Value == expected;
                var source = rate.SourceConfirmed && rate.Url == SafeCentralParityFeed.Url;
                matches &= sameDate && sameQuote && source && rate.Provisional;
                Console.WriteLine($"{date.Year} {currency} 日期匹配={sameDate} 单位报价匹配={sameQuote} 官方来源标记={source} 暂定={rate.Provisional}");
            }
        }
        if (!matches) throw new InvalidDataException("年末报价证据与只读汇率不完全相符，保留原值，待核对。");
        Console.WriteLine("四项符合末次报价暂估规则。未核验历史任务快照或签认税务适用性。");
    }

    internal static IExchangeRateProvider Load(int year) => Load(year, (request, token) => Client.SendAsync(request, token));

    internal static IExchangeRateProvider Load(int year, Func<BackgroundRequest, CancellationToken, Task<BackgroundResponse>> read)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var provider = new OfficialAnnualExchangeRates(
            (value, token) => ReadSnapshotAsync(read, WorkerProtocol.GetAnnualExchangeRates, value, token),
            // 缺失时只允许回退至 Worker 已存历史记录，禁止验收过程中刷新、迁移或归档用户缓存。
            (_, _) => Task.FromResult<CentralParitySnapshot?>(null),
            (value, token) => ReadSnapshotAsync(read, WorkerProtocol.GetLegacyAnnualExchangeRateSnapshot, value, token),
            (value, token) => ReadLegacyAsync(read, value, token),
            (_, _) => Task.FromResult(false),
            legacyCacheDirectory: Path.Combine(Path.GetTempPath(), "CRS-NoLegacy-" + Guid.NewGuid().ToString("N")));
        return provider.LoadAsync(year, deadline.Token).GetAwaiter().GetResult();
    }

    private static async Task<CentralParitySnapshot?> ReadSnapshotAsync(
        Func<BackgroundRequest, CancellationToken, Task<BackgroundResponse>> read, string command, int year, CancellationToken token)
    {
        try
        {
            var reply = await read(new(WorkerProtocol.Version, Guid.NewGuid(), command,
                Payload: year.ToString(CultureInfo.InvariantCulture)), token).ConfigureAwait(false);
            if (reply.Code == "NotAvailable") return null;
            if (reply.Code != "Ok" || reply.Payload is not { } payload)
                throw new IOException("Worker 未能读取年度汇率数据库。");
            return JsonSerializer.Deserialize<CentralParitySnapshot>(payload)
                ?? throw new InvalidDataException("Worker 返回的年度汇率快照无效。");
        }
        catch (BackgroundServiceException error)
        {
            throw new IOException("无法连接 Worker 汇率数据库，请确认后台服务已启动。", error);
        }
    }

    private static async Task<LegacyAnnualExchangeRateRecord[]> ReadLegacyAsync(
        Func<BackgroundRequest, CancellationToken, Task<BackgroundResponse>> read, int year, CancellationToken token)
    {
        try
        {
            var reply = await read(new(WorkerProtocol.Version, Guid.NewGuid(),
                WorkerProtocol.GetLegacyAnnualExchangeRates, Payload: year.ToString(CultureInfo.InvariantCulture)), token)
                .ConfigureAwait(false);
            if (reply.Code == "NotAvailable") return [];
            if (reply.Code != "Ok" || reply.Payload is not { } payload)
                throw new IOException("Worker 未能读取历史年度汇率记录。");
            return JsonSerializer.Deserialize<LegacyAnnualExchangeRateRecord[]>(payload) ?? [];
        }
        catch (BackgroundServiceException error)
        {
            throw new IOException("无法连接 Worker 历史汇率数据库，请确认后台服务已启动。", error);
        }
    }
}
