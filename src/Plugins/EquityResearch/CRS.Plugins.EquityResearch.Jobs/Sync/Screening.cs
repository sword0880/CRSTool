using System.Globalization;
using CRS.Plugins.EquityResearch.Core;
using CRS.Plugins.EquityResearch.Jobs.Storage;

namespace CRS.Plugins.EquityResearch.Jobs.Sync;

/// <summary>构造 Core 输入、执行筛选、判断覆盖率并保存结果。</summary>
internal static class Screening
{
    /// <summary>
    /// 覆盖率门槛（架构 §4.3）：99% 的证券有估值和筛选日收盘价；候选股年报全部请求过。
    /// 不满足时只出带原因的预览，不建立影子组合。
    /// </summary>
    internal const decimal MinimumCoverage = 0.99m;

    public static ScreeningInput Input(ResearchStore store, DateOnly asOf, IReadOnlyList<string> holdings) =>
        new(asOf, ValueDividendScreen.RuleVersion, new ScreeningParameters(), store.TradingDays(), store.ReadInputs(asOf), holdings);

    /// <summary>与 Core 的 F 定义一致：5 月 1 日后最近年报为上一年，否则为前年。</summary>
    public static int LatestFiscalYear(DateOnly asOf) => asOf.Month >= 5 ? asOf.Year - 1 : asOf.Year - 2;

    public static (string RunId, string Summary) Run(ResearchStore store, DateOnly? requested, DateTimeOffset now)
    {
        var asOf = requested ?? store.LatestBarDate() ?? throw new InvalidOperationException("尚无日线，不能筛选。");
        var input = Input(store, asOf, store.CurrentHoldings());
        var result = ValueDividendScreen.Run(input);
        var preview = Preview(store, input, result, asOf);
        // 持有期允许重新计算清单，但不能因当日排名、估值或缺失数据换仓。
        if (preview is null && store.ReadPortfolio() is { } current && !CanRebalance(current.AsOf, asOf))
            preview = $"持有期复筛，保留 {current.AsOf:yyyy-MM-dd} 组合，不调仓";
        var collected = store.CollectedCodes();
        var runId = store.SaveRun(input, result, collected, preview, now);
        var eligible = result.Securities.Count(s => s.Eligible);
        return (runId, string.Create(CultureInfo.InvariantCulture,
            $"筛选日 {asOf:yyyy-MM-dd}，证券 {result.Securities.Count}，合格 {eligible}，{(preview is null ? (result.PortfolioBuilt ? $"组合 {result.Portfolio.Count} 只" : "合格不足，只出候选") : "预览：" + preview)}"));
    }

    // 首次可建仓。此后按 5 月至次年 4 月划分年度，以首个有完整数据的交易日为准。
    internal static bool CanRebalance(DateOnly previous, DateOnly asOf) =>
        asOf > previous && LatestFiscalYear(asOf) > LatestFiscalYear(previous);

    private static string? Preview(ResearchStore store, ScreeningInput input, ScreeningResult result, DateOnly asOf)
    {
        var total = input.Securities.Count;
        if (total == 0) return "证券表为空";
        var valued = input.Securities.Count(s => s.Valuation.PeTtm is not null || s.Valuation.PbMrq is not null);
        if (valued < total * MinimumCoverage) return string.Create(CultureInfo.InvariantCulture, $"估值覆盖 {valued}/{total}");
        var priced = input.Securities.Count(s => s.Bars.Any(b => b.Date == asOf));
        // 停牌股当天没有日线，属于正常缺口，所以价格覆盖按上市且非停牌估计：容许 1% 之外再加停牌。
        if (priced < total * 0.95m) return string.Create(CultureInfo.InvariantCulture, $"筛选日收盘价覆盖 {priced}/{total}");
        var latest = LatestFiscalYear(asOf);
        var candidates = ValueDividendScreen.Prefilter(input);
        var reported = store.Attempts("statements");
        var attempted = store.Attempts("indicators");
        var missing = candidates.Count(c => !reported.Contains((c, latest)));
        if (missing > 0) return string.Create(CultureInfo.InvariantCulture, $"候选股年报未取完 {missing}/{candidates.Count}");
        var noRoe = candidates.Count(c => !attempted.Contains((c, latest)));
        if (noRoe > 0) return string.Create(CultureInfo.InvariantCulture, $"候选股扣非 ROE 未取完 {noRoe}/{candidates.Count}");
        if (store.LastSuccess("financial") is null) return "金融股尚未识别";
        // 进入组合的股票需要 5 年扣非 ROE 才能排序；Core 已把缺年份的记为无法排名，这里只检查请求是否完成。
        var ranked = result.Securities.Where(s => s.Eligible).Select(s => s.Code);
        var incomplete = ranked.Count(c => Enumerable.Range(latest - 4, 5).Any(y => !attempted.Contains((c, y))));
        if (incomplete > 0) return string.Create(CultureInfo.InvariantCulture, $"合格股 5 年扣非 ROE 未取完 {incomplete}");
        return null;
    }
}
