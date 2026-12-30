using CRS.Worker.Ipc;
using CRS.Common.Net;

namespace CRS.Worker.Service;

/// <summary>Worker owns the provider key and shares its request budget across callers.</summary>
public sealed partial class FinancialDataService(IFinancialDataSettingsStore store, SourceBudgetRegistry sources, HithinkHttpClient? client = null, FutuQuoteClient? futu = null, FutuTradeClient? futuTrade = null, HithinkDumpClient? dumps = null, string? dataRoot = null, HttpClient? exchangeClient = null)
{
    // 只用于管理员 P0 探测把文件暂存到研究插件目录；插件调用使用自己的上下文目录。
    private readonly string? dataRoot = dataRoot;
    private readonly IFinancialDataSettingsStore store = store;
    private readonly SourceBudgetRegistry sources = sources;
    private readonly FutuTradeClient? futuTrade = futuTrade;
    private readonly HithinkDumpClient dumps = dumps ?? new HithinkDumpClient();
    public FinancialDataSettings Read() => store.ReadFinancialData().Settings;
    public FinancialDataSettings Save(FinancialDataEdit edit) => store.SaveFinancialData(edit);

    public Task<FinancialDataReply> FetchAsync(string caller, FinancialDataRequest request, CancellationToken token) =>
        FetchPathAsync(caller, PathFor(request), token);

    /// <summary>
    /// 路径必须由本类按白名单生成。HithinkHttpClient 会再按路由表校验一次。
    /// 80,000 字节上限保证经 Runner 通道回传时不超帧；只在 Worker 内汇总的诊断可放宽。
    /// </summary>
    private async Task<FinancialDataReply> FetchPathAsync(string caller, string path, CancellationToken token, int maxBytes = 80000)
    {
        var configuration = store.ReadFinancialData();
        if (!configuration.Settings.Enabled || !configuration.Settings.HasKey) return new("NotConfigured");
        var revision = configuration.Settings.Revision;
        try
        {
            using var lease = await sources.AcquireAsync(caller, HithinkHttpClient.Host, new(DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0), token);
            // Recheck after waiting so a rotated or disabled secret is never used by a queued request.
            configuration = store.ReadFinancialData();
            if (!configuration.Settings.Enabled || !configuration.Settings.HasKey) return new("NotConfigured");
            revision = configuration.Settings.Revision;
            try
            {
                var bytes = await (client ?? new HithinkHttpClient()).GetAsync(path, configuration.Key, token);
                if (bytes.Length > maxBytes)
                {
                    lease.Complete(200);
                    store.RecordFinancialData(revision,"PayloadTooLarge",null);
                    return new("PayloadTooLarge");
                }
                if (store.ReadFinancialData().Settings.Revision!=revision) return new("ConfigurationChanged");
                lease.Complete(200);
                store.RecordFinancialData(revision,"Connected",CRS.Timing.BeijingClock.Now);
                return new("Ok", bytes);
            }
            catch (HithinkFinanceException error)
            {
                lease.Complete(error.Status is 401 or 403 ? 401 : error.Status);
                var status = error.Status switch { 401 or 403 => "AuthorizationFailed", 429 => "RateLimited", 404 => "NotReady", _ => "Unavailable" };
                store.RecordFinancialData(revision,status,null);
                return new(status);
            }
        }
        catch (CRS.Worker.Abstractions.SourceBudgetUnavailableException) { store.RecordFinancialData(revision,"RateLimited",null); return new("RateLimited"); }
    }

    private static string PathFor(FinancialDataRequest request)
    {
        if (request.Kind == "holders" && request.From is null && request.To is null && ValidEtfCode(request.Code))
            return $"/api/fund/holders/top?thscode={request.Code}&limit=10";
        if (request.Kind == "index" && (request.Code is "000001.SH" or "000300.SH") && request.From is {} from && request.To is {} to && to >= from && to.DayNumber-from.DayNumber<=366)
            return $"/api/a-share-index/prices/historical?thscode={request.Code}&interval=1d&start={CRS.Timing.BeijingClock.At(from, TimeOnly.MinValue).ToUnixTimeMilliseconds()}&end={CRS.Timing.BeijingClock.At(to, TimeOnly.MaxValue).ToUnixTimeMilliseconds()}";
        throw new InvalidDataException("Invalid financial data request.");
    }

    private static bool ValidEtfCode(string code) => code is { Length: 9 } && code[..6].All(char.IsAsciiDigit) && code[6..] is ".SH" or ".SZ";
}
