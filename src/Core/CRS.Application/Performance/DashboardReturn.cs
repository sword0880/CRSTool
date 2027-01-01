using CRS.Domain;
using CRS.Domain.Performance;

namespace CRS.Application.Performance;

// 与绩效页共用正式计算器。只读原始工作区，不写绩效历史，不用展示用估值或税务汇率补齐。
public sealed record DashboardReturn(string Period, decimal? Rate, string Problem)
{
    public static DashboardReturn Read(PerformanceData data, DateOnly today, CancellationToken token)
    {
        var accounts = data.Accounts.Where(a=>a.Included).ToArray();
        if (accounts.Length == 0) return new("", null, "暂无纳入绩效的账户");
        var from = new DateOnly(today.Year - 1, 12, 31);
        var ids = accounts.Select(a=>a.Id).ToHashSet(StringComparer.Ordinal);
        var through = data.Valuations.Where(v=>v.Moment==ValuationMoment.EndOfDay && v.Date>from &&
                v.Date<=today && ids.Contains(v.AccountId))
            .GroupBy(v=>v.Date).Where(g=>g.Select(v=>v.AccountId).Distinct().Count()==ids.Count)
            .Select(g=>(DateOnly?)g.Key).Max();
        if (through is not { } end) return new("", null, "缺少本年共同日末估值");
        var currencies = accounts.Select(a=>a.BaseCurrency).Distinct().ToArray();
        var currency = currencies.Length==1 ? currencies[0] : "CNY";
        var period = $"{from:yyyy-MM-dd} 至 {end:yyyy-MM-dd} · {currency} · {ids.Count} 个账户";
        if (accounts.Any(a=>!a.BaseCurrencyConfirmed)) return new(period,null,"账户基准币种待确认");
        if (data.Valuations.Where(v=>v.Date==from && v.Moment==ValuationMoment.EndOfDay &&
            ids.Contains(v.AccountId)).Select(v=>v.AccountId).Distinct().Count()!=ids.Count)
            return new(period,null,"缺少上年末估值");
        try
        {
            var result = PerformanceCalculator.Calculate(data,new(ids.ToArray(),from,end,currency),token);
            return FromResult(result,period,today);
        }
        catch (Exception error) when (error is CrsException or ArgumentException or InvalidOperationException)
        { return new(period,null,"绩效资料待核，请检查账户与估值"); }
    }

    public static DashboardReturn FromResult(PerformanceResult result,string period,DateOnly today)
    {
        var request=result.Request;
        var rate=result.Metrics.SingleOrDefault(m=>m.Id=="Twr");
        if (result.Issues.Any(i=>i.Code.StartsWith("FX_",StringComparison.Ordinal)))
            return new(period,null,"缺失或冲突的估值汇率");
        if (request.Method!=ReturnMethod.Exact || request.From!=new DateOnly(today.Year-1,12,31) ||
            result.EffectiveFrom!=request.From || request.To<=request.From || request.To>today ||
            result.Issues.Any(i=>i.BlocksReturns) ||
            rate is not { Quality:PerformanceQuality.Verified, Value: { } value, Annualized:false })
            return new(period,null,"正式收益率待核，请检查覆盖与现金流");
        return new(period,value,request.To<today.AddDays(-7) ? "最近共同估值距今超过 7 天" : "");
    }
}
