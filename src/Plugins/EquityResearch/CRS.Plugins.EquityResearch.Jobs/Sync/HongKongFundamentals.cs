using System.Globalization;
using System.Text.Json;

namespace CRS.Plugins.EquityResearch.Jobs.Sync;

/// <summary>Worker 投影后的富途年报：字段名为供应商英文名，金额为报告币种原值，Percent 表示已乘 100 的百分数。</summary>
internal sealed record FutuReport(int? Year, long? Date, string? Currency, string? Standards, string? Auditor,
    string? Structure, FutuItem[] Items);
internal sealed record FutuItem(int Id, string? Name, bool Percent, decimal Value);
internal sealed record FutuDividend(string? Year, string? Process, string? Statement, decimal? PerShare,
    string? Currency, string? ExDate, string? PayDate, string? Published);

/// <summary>单只港股的年度财务事实。缺失保持 null，不能当 0。</summary>
internal sealed record HongKongYear(int Year, string? Currency, string? Auditor, bool Financial,
    decimal? Revenue, decimal? ParentProfit, decimal? Eps, decimal? Roe, decimal? OperatingCashFlow, decimal? Capex,
    decimal? DividendsPaid, decimal? Cash, decimal? Receivables, decimal? Inventory, decimal? Goodwill, decimal? Equity,
    decimal? Borrowings);

/// <summary>
/// 把富途年报和分红记录归并为按财年的事实。字段按英文名候选表匹配，名称变化只需改表；
/// 同一财年只接受一个币种，跨报表币种不一致时整年记为缺失。
/// </summary>
internal static class HongKongFundamentals
{
    // 名称比较忽略大小写、空格和标点。候选按优先级排列，先匹配到的为准。
    internal static readonly Dictionary<string, string[]> Fields = new()
    {
        ["Revenue"] = ["Total Revenue", "Operating Revenue", "Revenue"],
        ["ParentProfit"] = ["Net Income Attributable to Shareholders", "Profit Attributable to Shareholders",
            "Net Profit Attributable to Owners of the Parent", "Net Income Attributable to Parent", "Net Income to Common Shareholders",
            "Attributable to Owners of the Company", "Net Income"],
        ["Eps"] = ["Basic EPS", "Basic Earnings per Share", "EPS Basic", "Basic Earnings Per Share Common"],
        ["Roe"] = ["ROE", "Return on Equity", "ROE Weighted", "Return on Average Equity", "ROAE"],
        ["OperatingCashFlow"] = ["Net Cash from Operating Activities", "Cash Flow from Operating Activities",
            "Net Cash Flow from Operating Activities", "Operating Cash Flow", "Net Cash Provided by Operating Activities"],
        ["Capex"] = ["Purchase of Property Plant and Equipment", "Capital Expenditure", "Purchases of Property Plant and Equipment",
            "Payments for Property Plant and Equipment", "Purchase of Fixed Assets"],
        ["DividendsPaid"] = ["Dividends Paid", "Cash Dividends Paid", "Dividend Paid", "Payment of Dividends", "Dividends Paid to Shareholders"],
        ["Cash"] = ["Cash and Cash Equivalents", "Cash and Bank Balances", "Cash and Short Term Investments", "Cash & Equivalents"],
        ["Receivables"] = ["Accounts Receivable", "Trade Receivables", "Trade and Other Receivables", "Accounts and Notes Receivable"],
        ["Inventory"] = ["Inventories", "Inventory"],
        ["Goodwill"] = ["Goodwill"],
        ["Equity"] = ["Equity Attributable to Shareholders", "Total Equity Attributable to Owners of the Parent",
            "Shareholders Equity", "Equity Attributable to Owners of the Company", "Total Shareholders Equity"],
        ["Borrowings"] = ["Total Borrowings", "Total Debt", "Borrowings", "Interest Bearing Liabilities"]
    };

    private static string Key(string? name) => string.Concat((name ?? "").Where(char.IsLetterOrDigit)).ToUpperInvariant();
    private static readonly Dictionary<string, string[]> Keys = Fields.ToDictionary(p => p.Key, p => p.Value.Select(Key).ToArray());

    internal static decimal? Pick(FutuReport report, string field, bool percent = false)
    {
        foreach (var candidate in Keys[field])
            foreach (var item in report.Items)
                if (Key(item.Name) == candidate && item.Percent == percent) return item.Value;
        return null;
    }

    /// <summary>四张表按财年合并。银行、保险结构标为金融，不套用应收、存货和资本开支口径。</summary>
    public static HongKongYear[] Merge(FutuReport[] income, FutuReport[] balance, FutuReport[] cashflow, FutuReport[] indicators)
    {
        var years = income.Concat(balance).Concat(cashflow).Concat(indicators)
            .Where(r => r.Year is > 1990 and < 2100).Select(r => r.Year!.Value).Distinct().OrderByDescending(y => y).Take(6);
        var result = new List<HongKongYear>();
        foreach (var year in years)
        {
            FutuReport? Of(FutuReport[] set) => set.Where(r => r.Year == year).OrderByDescending(r => r.Date).FirstOrDefault();
            var i = Of(income); var b = Of(balance); var c = Of(cashflow); var k = Of(indicators);
            var currencies = new[] { i, b, c }.Where(r => r?.Currency is { Length: > 0 }).Select(r => r!.Currency).Distinct().ToArray();
            if (currencies.Length > 1) { result.Add(new(year, null, null, false, null, null, null, null, null, null, null, null, null, null, null, null, null)); continue; }
            var structure = string.Join(" ", new[] { i, b, c }.Select(r => r?.Structure ?? ""));
            var financial = structure.Contains("BANK", StringComparison.Ordinal) || structure.Contains("INSURANCE", StringComparison.Ordinal);
            decimal? Get(FutuReport? r, string f, bool p = false) => r is null ? null : Pick(r, f, p);
            var capex = Get(c, "Capex");
            var paid = Get(c, "DividendsPaid");
            result.Add(new(year, currencies.FirstOrDefault(), i?.Auditor ?? b?.Auditor ?? c?.Auditor, financial,
                Get(i, "Revenue"), Get(i, "ParentProfit"), Get(i, "Eps") ?? Get(k, "Eps"),
                Get(k, "Roe", true) ?? Get(i, "Roe", true), Get(c, "OperatingCashFlow"),
                capex is null ? null : Math.Abs(capex.Value), paid is null ? null : Math.Abs(paid.Value),
                Get(b, "Cash"), Get(b, "Receivables"), Get(b, "Inventory"), Get(b, "Goodwill"), Get(b, "Equity"), Get(b, "Borrowings")));
        }
        return result.ToArray();
    }

    /// <summary>富途日期为 yyyy/MM/dd，缺数据为空串或 "--"。</summary>
    internal static DateOnly? Date(string? text) =>
        DateOnly.TryParseExact(text, "yyyy/MM/dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>港股有结构化金额。只计已实施、港币或报告币种明确的现金分红；预案和日期缺失的不参与。</summary>
    public static (DateOnly Ex, decimal Cash, string Currency)[] Paid(FutuDividend[] rows, DateOnly asOf) =>
        rows.Where(r => r.Process is null or "" or "Implementation" && r.PerShare is > 0 && r.Currency is { Length: > 0 })
            .Select(r => (Ex: Date(r.ExDate), Cash: r.PerShare!.Value, Currency: r.Currency!))
            .Where(r => r.Ex is { } ex && ex <= asOf).Select(r => (r.Ex!.Value, r.Cash, r.Currency))
            .DistinctBy(r => (r.Item1, r.Cash, r.Currency)).OrderByDescending(r => r.Item1).ToArray();

    internal static FutuReport[] Reports(byte[]? json) => json is null ? [] : JsonSerializer.Deserialize<FutuReport[]>(json) ?? [];
    internal static FutuDividend[] Dividends(byte[]? json) => json is null ? [] : JsonSerializer.Deserialize<FutuDividend[]>(json) ?? [];
}
