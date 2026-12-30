using System.Globalization;
using System.Text.Json;
using CRS.Plugins.EquityResearch.Jobs.Storage;

namespace CRS.Plugins.EquityResearch.Jobs.Sources;

/// <summary>
/// 把同花顺数据集 JSON 解析成存储行。字段名和结构来自 2026-12-30 P0 实测：
/// 单接口为 data.item[]，批量报表为 data.item[].item[]，财务指标为 data.abilities[].indicators[]。
/// 缺字段或类型不符时记为 null，不当作 0。
/// </summary>
internal static class DatasetParser
{
    public sealed record Security(string Code, string Name, DateOnly? ListDate);
    public sealed record Valuation(string Code, decimal? Pe, decimal? Pb);
    public sealed record Statement(string Code, int Year, DateOnly? Disclosed, Dictionary<string, decimal?> Values);
    public sealed record IndexEntry(string Code, string Name);

    // 同花顺字段 → 存储列。现金流的资本开支取“购建固定资产、无形资产和其他长期资产支付的现金”。
    private static readonly Dictionary<StatementPart, (string Source, string Column)[]> StatementFields = new()
    {
        [StatementPart.Income] = [("parent_holder_net_profit", "parent_net_profit"), ("basic_eps", "basic_eps"), ("operating_income", "operating_income")],
        [StatementPart.Balance] = [("accounts_receivable", "accounts_receivable"), ("cash", "cash"), ("total_debt", "total_debt")],
        [StatementPart.CashFlow] = [("act_cash_flow_net", "operating_cash_flow"), ("pay_fixed_assets_etc_cash", "capital_expenditure"),
            ("pay_dividends_profits_interest_cash", "dividend_interest_cash")]
    };

    public static (IReadOnlyList<Security> Rows, int Raw) Securities(byte[] body)
    {
        var rows = new List<Security>();
        var raw = 0;
        foreach (var item in Items(body))
        {
            raw++;
            if (Text(item, "thscode") is not { } code || !Stock(code) || Text(item, "name") is not { Length: > 0 } name) continue;
            if (Text(item, "asset_type") is { } type && type != "a-share") continue;
            DateOnly? listed = Text(item, "list_date") is { } text && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
            rows.Add(new(code, name.Trim(), listed));
        }
        return (rows, raw);
    }

    public static IReadOnlyList<Valuation> Valuations(byte[] body) =>
        Items(body).Where(x => Text(x, "thscode") is { } c && Stock(c))
            .Select(x => new Valuation(Text(x, "thscode")!, Number(x, "pe_ttm"), Number(x, "pb_mrq"))).ToArray();

    public static IReadOnlyList<Statement> Statements(byte[] body, StatementPart part)
    {
        var rows = new List<Statement>();
        foreach (var group in Items(body))
        {
            if (Text(group, "thscode") is not { } code || !Stock(code)) continue;
            if (!group.TryGetProperty("item", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in items.EnumerateArray())
            {
                // 只接受人民币年报。fiscal_period 为 FY，period 为 annual。
                if (Text(item, "period") is { } p && p != "annual" || Text(item, "fiscal_period") is { } f && f != "FY") continue;
                if (Text(item, "currency") is { } currency && currency != "CNY") continue;
                if (Number(item, "fiscal_year") is not { } year || year != decimal.Truncate(year) || year is < 1990 or > 2100) continue;
                DateOnly? disclosed = Number(item, "report_date_ms") is { } ms ? Import.DumpReader.Day(ms) : null;
                rows.Add(new(code, (int)year, disclosed, StatementFields[part].ToDictionary(x => x.Column, x => Number(item, x.Source))));
            }
        }
        return rows;
    }

    /// <summary>扣非加权 ROE 是百分数字符串，例如 "15.2" 表示 15.2%。</summary>
    public static decimal? DeductedRoe(byte[] body)
    {
        using var json = JsonDocument.Parse(body);
        if (!json.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("abilities", out var abilities) ||
            abilities.ValueKind != JsonValueKind.Array) return null;
        foreach (var ability in abilities.EnumerateArray())
        {
            if (!ability.TryGetProperty("indicators", out var indicators) || indicators.ValueKind != JsonValueKind.Array) continue;
            foreach (var indicator in indicators.EnumerateArray())
                if (Text(indicator, "index_id") == "index_deduct_weighted_avg_roe") return Number(indicator, "value");
        }
        return null;
    }

    public static IReadOnlyList<IndexEntry> Indices(byte[] body) =>
        Items(body).Where(x => Text(x, "thscode") is { Length: > 0 } && Text(x, "name") is { Length: > 0 })
            .Select(x => new IndexEntry(Text(x, "thscode")!, Text(x, "name")!)).ToArray();

    public static IReadOnlyList<string> Members(byte[] body) =>
        Items(body).Select(x => Text(x, "thscode")).OfType<string>().Where(Stock).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// 金融行业指数。按名称识别同花顺一级或二级行业里的银行、保险、证券、多元金融。
    /// 名称含这些词的概念指数不在 tag=industry 范围内，所以不会混入。
    /// </summary>
    public static bool Financial(string indexName) =>
        indexName.Contains("银行", StringComparison.Ordinal) || indexName.Contains("保险", StringComparison.Ordinal) ||
        indexName.Contains("证券", StringComparison.Ordinal) || indexName.Contains("多元金融", StringComparison.Ordinal) ||
        indexName.Contains("非银金融", StringComparison.Ordinal);

    /// <summary>同花顺二级行业指数代码以 881 开头，三级行业以 884 开头。</summary>
    public static bool SecondLevel(string indexCode) => indexCode.StartsWith("881", StringComparison.Ordinal) && indexCode.EndsWith(".TI", StringComparison.Ordinal);

    internal static bool Stock(string code) =>
        code.Length == 9 && code.AsSpan(0, 6).ContainsAnyExceptInRange('0', '9') == false && code[6..] is ".SH" or ".SZ";

    private static IEnumerable<JsonElement> Items(byte[] body)
    {
        using var json = JsonDocument.Parse(body);
        if (!json.RootElement.TryGetProperty("data", out var data)) yield break;
        var items = data.ValueKind == JsonValueKind.Array ? data
            : data.ValueKind == JsonValueKind.Object && data.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Array ? item
            : default;
        if (items.ValueKind != JsonValueKind.Array) yield break;
        // 克隆元素，JsonDocument 释放后仍可读取。
        foreach (var element in items.EnumerateArray()) if (element.ValueKind == JsonValueKind.Object) yield return element.Clone();
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static decimal? Number(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }
}
