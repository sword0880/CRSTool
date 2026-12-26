using CRS.Worker.Ipc;
using CRS.Common.Net;

namespace CRS.Worker.Service;

public sealed record FinancialDataCredential(FinancialDataSettings Settings, string Key)
{
    public override string ToString() => Settings.ToString();
}

public interface IFinancialDataSettingsStore
{
    FutuCredential ReadFutu();
    FutuSettings SaveFutu(FutuEdit edit);
    void RecordFutu(long revision, string status, DateTimeOffset? success);
    FinancialDataCredential ReadFinancialData();
    FinancialDataSettings SaveFinancialData(FinancialDataEdit edit);
    void RecordFinancialData(long revision, string status, DateTimeOffset? success);
}

/// <summary>Worker owns the provider key and shares its request budget across callers.</summary>
public sealed partial class FinancialDataService(IFinancialDataSettingsStore store, SourceBudgetRegistry sources, HithinkHttpClient? client = null, FutuQuoteClient? futu = null)
{
    public FinancialDataSettings Read() => store.ReadFinancialData().Settings;
    public FinancialDataSettings Save(FinancialDataEdit edit) => store.SaveFinancialData(edit);

    public async Task<FinancialDataReply> FetchAsync(string caller, FinancialDataRequest request, CancellationToken token)
    {
        var path = PathFor(request);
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
                if (bytes.Length > 80000)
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
                var status = error.Status switch { 401 or 403 => "AuthorizationFailed", 429 => "RateLimited", _ => "Unavailable" };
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
