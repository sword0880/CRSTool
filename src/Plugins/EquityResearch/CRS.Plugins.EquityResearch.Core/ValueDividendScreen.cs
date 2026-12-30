using System.Security.Cryptography;
using System.Text.Json;

namespace CRS.Plugins.EquityResearch.Core;

public static class ValueDividendScreen
{
    public const string RuleVersion = "value-dividend-cn-v1";

    public static bool HasRiskWarning(string name) =>
        name.StartsWith("ST", StringComparison.Ordinal) || name.StartsWith("*ST", StringComparison.Ordinal) ||
        name.StartsWith("S*ST", StringComparison.Ordinal) || name.StartsWith("SST", StringComparison.Ordinal) ||
        name.Contains('退');

    public static IReadOnlyList<string> Prefilter(ScreeningInput input)
    {
        var days = RecentDays(input);
        return input.Securities
            .Where(s => new SecurityRules(input, s, days).PassesPrefilter())
            .Select(s => s.Security.Code).Order(StringComparer.Ordinal).ToArray();
    }

    public static ScreeningResult Run(ScreeningInput input)
    {
        var snapshot = Normalize(input);
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot)));
        var days = RecentDays(snapshot);
        var rows = snapshot.Securities.Select(s => new SecurityRules(snapshot, s, days).Evaluate()).ToArray();
        var indices = Enumerable.Range(0, rows.Length)
            .Where(i => rows[i].Eligible && rows[i].Discount.HasValue)
            .OrderByDescending(i => rows[i].Discount)
            .ThenByDescending(i => rows[i].DividendYield)
            .ThenBy(i => rows[i].Code, StringComparer.Ordinal).ToArray();
        for (var i = 0; i < indices.Length; i++)
        {
            var index = indices[i];
            rows[index] = rows[index] with { Rank = i + 1 };
        }

        if (indices.Length < snapshot.Parameters.MinPortfolioSize)
            return new(snapshot.AsOf, snapshot.RuleVersion, hash, rows, snapshot.CurrentHoldings, [], false);

        var ranked = indices.Select(i => rows[i]).ToArray();
        var (portfolio, changes) = PortfolioBuilder.Build(snapshot, rows, ranked);
        // 行业上限可能使实际可建仓数少于最低要求。
        if (portfolio.Length < snapshot.Parameters.MinPortfolioSize)
            return new(snapshot.AsOf, snapshot.RuleVersion, hash, rows, snapshot.CurrentHoldings, [], false);
        return new(snapshot.AsOf, snapshot.RuleVersion, hash, rows, portfolio, changes, true);
    }

    private static HashSet<DateOnly> RecentDays(ScreeningInput input) =>
        input.TradingDays.Where(d => d <= input.AsOf).TakeLast(20).ToHashSet();

    private static ScreeningInput Normalize(ScreeningInput input) => input with
    {
        Securities = input.Securities.OrderBy(s => s.Security.Code, StringComparer.Ordinal).Select(s => s with
        {
            Bars = s.Bars.OrderBy(b => b.Date).ToArray(),
            Events = s.Events.OrderBy(e => e.ExDate).ThenBy(e => e.DividendPerShare).ThenBy(e => e.BonusPerShare).ToArray(),
            Reports = s.Reports.OrderBy(r => r.FiscalYear).ToArray()
        }).ToArray(),
        CurrentHoldings = input.CurrentHoldings.Order(StringComparer.Ordinal).ToArray()
    };
}
