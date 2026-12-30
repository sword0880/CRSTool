namespace CRS.Plugins.EquityResearch.Core;

internal static class PortfolioBuilder
{
    internal static (string[] Portfolio, List<PortfolioChange> Changes) Build(
        ScreeningInput input, SecurityResult[] rows, SecurityResult[] ranked)
    {
        var p = input.Parameters;
        var all = rows.ToDictionary(s => s.Code, StringComparer.Ordinal);
        var industries = input.Securities.Select(s => s.Security).ToDictionary(s => s.Code,
            s => string.IsNullOrEmpty(s.Industry) ? (s.IsFinancial ? "金融" : null) : s.Industry,
            StringComparer.Ordinal);
        var held = new Dictionary<string, SecurityResult>(StringComparer.Ordinal);
        var changes = new List<PortfolioChange>();

        bool HasRoom(string code, string? outgoing = null)
        {
            var industry = industries[code];
            return industry is null || held.Keys.Count(k => k != outgoing && industries[k] == industry) < p.MaxPerIndustry;
        }

        // 旧持仓按代码处理。已有的行业超限不触发主动剔除。
        foreach (var code in input.CurrentHoldings)
        {
            if (!all.TryGetValue(code, out var stock))
                changes.Add(new(code, "Remove", "不在本次证券范围"));
            else if (!stock.Eligible)
            {
                var first = stock.Rules.First(r => r.Outcome is RuleOutcome.Fail or RuleOutcome.Missing);
                changes.Add(new(code, "Remove", $"不再满足规则：{first.RuleId}"));
            }
            else if (stock.Rank is null)
                changes.Add(new(code, "Remove", "无法排名"));
            else if (stock.Rank > p.KeepRank)
                changes.Add(new(code, "Remove", FormattableString.Invariant($"排名低于 {p.KeepRank}")));
            else
            {
                held.Add(code, stock);
                changes.Add(new(code, "Keep", ""));
            }
        }

        foreach (var stock in ranked)
        {
            if (held.Count >= p.PortfolioSize) break;
            if (held.ContainsKey(stock.Code) || !HasRoom(stock.Code)) continue;
            held.Add(stock.Code, stock);
            changes.Add(new(stock.Code, "Add", "补入"));
        }

        // 补位完成时冻结候选集合，避免刚换出的持仓在同一轮再次参选。
        var candidates = ranked.Where(s => !held.ContainsKey(s.Code)).ToArray();
        foreach (var candidate in candidates)
        {
            if (held.Count == 0) break;
            var lowest = held.Values.OrderBy(s => s.Discount).ThenByDescending(s => s.Rank)
                .ThenByDescending(s => s.Code, StringComparer.Ordinal).First();
            if (candidate.Discount - lowest.Discount < p.SwapGap || !HasRoom(candidate.Code, lowest.Code))
                continue;
            held.Remove(lowest.Code);
            held.Add(candidate.Code, candidate);
            var reason = FormattableString.Invariant(
                $"折价 {lowest.Discount:0.00%} → {candidate.Discount:0.00%}，提高 {(candidate.Discount - lowest.Discount) * 100:0.00} 个百分点，达到换股门槛 {p.SwapGap * 100:0.##} 个百分点");
            changes.Add(new(candidate.Code, "Add", $"替换 {lowest.Code}，{reason}"));
            changes.Add(new(lowest.Code, "Replace", $"被 {candidate.Code} 替换，{reason}"));
        }

        return (held.Values.OrderBy(s => s.Rank).Select(s => s.Code).ToArray(), changes);
    }
}
