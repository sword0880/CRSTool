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
