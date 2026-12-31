using System.Globalization;
using System.Text.RegularExpressions;
using CRS.Common.Net;

namespace CRS.Worker.Service;

/// <summary>
/// 研究插件的同花顺数据集。路径和参数都在这里按白名单生成，调用方只能选数据集名称和受限参数。
/// 授权按插件 ID 在 <see cref="WorkerPluginContext"/> 判断。
/// </summary>
public sealed partial class FinancialDataService
{
    internal const string ResearchPluginId = "crs.equity-research";

    private static readonly Regex StockCode = new(@"\A[0-9]{6}\.(SH|SZ)\z", RegexOptions.CultureInvariant);
    private static readonly Regex IndexCode = new(@"\A[0-9]{6}\.TI\z", RegexOptions.CultureInvariant);
    private static readonly Regex ReportPeriod = new(@"\A[0-9]{4}-[1-4]\z", RegexOptions.CultureInvariant);

    public async Task<FinancialDataReply> FetchDatasetAsync(string caller, FinancialDatasetRequest request, CancellationToken token)
    {
        if (request.Version != FinancialDatasetRequest.CurrentVersion) return new("UnsupportedVersion");
        if (request.Dataset == "filing-pages")
            return caller == ResearchPluginId ? await FilingPagesAsync(request, token) : new("Forbidden");
        if (request.Dataset == "filings")
            return caller == ResearchPluginId ? await FilingIndexAsync(request, token) : new("Forbidden");
        if (request.Dataset == "hk-tickers")
        {
            if (caller != ResearchPluginId) return new("Forbidden");
            if (request.Codes is not { Count: 0 } || request.Report is not null || request.Period is not null ||
                request.Limit is not null || request.Offset is not null || request.Tag is not null) return new("InvalidRequest");
            return await HongKongDirectoryAsync(token);
        }
        if (request.Dataset == "hk-snapshots")
            return caller == ResearchPluginId ? await HongKongSnapshotsAsync(request, token) : new("Forbidden");
        if (request.Dataset == "hk-fundamentals")
            return caller == ResearchPluginId ? await HongKongFundamentalsAsync(request, token) : new("Forbidden");
        var path = DatasetPath(request);
        return path is null ? new("InvalidRequest") : await FetchPathAsync(caller, path, token);
    }

    /// <summary>参数不合法时返回 null。代码去重后计数，与同花顺按原始个数计数的上限一致或更严。</summary>
    internal static string? DatasetPath(FinancialDatasetRequest request)
    {
        var codes = request.Codes ?? [];
        if (codes.Count > 100) return null;
        var distinct = codes.Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length != codes.Count) return null;
        bool Stocks(int min, int max) => distinct.Length >= min && distinct.Length <= max && distinct.All(StockCode.IsMatch);
        bool None() => distinct.Length == 0;
        bool NoExtras(bool report = false, bool period = false, bool limit = false, bool offset = false, bool tag = false) =>
            (report || request.Report is null) && (period || request.Period is null) && (limit || request.Limit is null) &&
            (offset || request.Offset is null) && (tag || request.Tag is null);
        // 代码已按正则限定为数字、点和大写字母，逗号按官方示例原样传递。
        string Join() => string.Join(',', distinct);
        static string Int(int value) => value.ToString(CultureInfo.InvariantCulture);

        switch (request.Dataset)
        {
            case "tickers":
                if (!None() || !NoExtras(limit: true, offset: true)) return null;
                var limit = request.Limit ?? 1000;
                var offset = request.Offset ?? 0;
                if (limit is < 1 or > 1000 || offset is < 0 or > 100_000) return null;
                return $"/api/meta/tickers/list?asset_type=a-share&limit={Int(limit)}&offset={Int(offset)}";
            case "valuations":
                if (!Stocks(1, 100) || !NoExtras()) return null;
                return $"/api/a-share/valuations/snapshot?thscodes={Join()}";
            case "income" or "balance" or "cashflow":
                if (!Stocks(1, 10) || !NoExtras(period: true, limit: true) || request.Period != "annual" || request.Limit is not (>= 1 and <= 5))
                    return null;
                var statement = request.Dataset switch { "income" => "income-statements", "balance" => "balance-sheets", _ => "cash-flow-statements" };
                return $"/api/a-share/financials/{statement}-batch?thscodes={Join()}&period=annual&limit={Int(request.Limit.Value)}";
            case "indicators":
                if (!Stocks(1, 1) || !NoExtras(report: true) || request.Report is null || !ReportPeriod.IsMatch(request.Report)) return null;
                return $"/api/a-share/financials/indicators?thscode={Join()}&report={request.Report}";
            case "index-catalog":
                if (!None() || !NoExtras(tag: true) || request.Tag != "industry") return null;
                return "/api/a-share-index/catalog/ths-index-list?tag=industry";
            case "index-members":
                if (distinct.Length != 1 || !IndexCode.IsMatch(distinct[0]) || !NoExtras()) return null;
                return $"/api/a-share-index/constituents/ths-stock-list?thscode={Join()}";
            default:
                return null;
        }
    }
}
