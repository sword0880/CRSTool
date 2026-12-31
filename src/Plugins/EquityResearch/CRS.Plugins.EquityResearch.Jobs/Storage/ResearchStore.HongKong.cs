using System.Security.Cryptography;
using System.Text.Json;
using CRS.Plugins.EquityResearch.Jobs.Sync;

namespace CRS.Plugins.EquityResearch.Jobs.Storage;

internal sealed partial class ResearchStore
{
    public void SetHongKongState(HongKongStatus status) =>
        Execute("INSERT OR REPLACE INTO hk_status(id,state) VALUES(1,$state)", null,
            ("$state", JsonSerializer.Serialize(status, ScreeningProtocol.Json)));

    public HongKongStatus? ReadHongKong()
    {
        if (Scalar("SELECT state FROM hk_status WHERE id=1") is not string json) return null;
        var status = JsonSerializer.Deserialize<HongKongStatus>(json, ScreeningProtocol.Json)!;
        var id = Scalar("SELECT run_id FROM screening_run WHERE run_id LIKE 'HK-%' ORDER BY created_utc DESC LIMIT 1") as string;
        return status with { Run = id is null ? null : ReadRun(id) };
    }

    // 升级时仅为最近一次有效港股初筛补建组合。保留原始输入、证据、人工结论和批次编号。
    private void InitializeHongKongPortfolio()
    {
        if (LatestPortfolio(true) is not null || ReadHongKong()?.Run is not { RuleVersion: "hk-value-v1",
            PortfolioBuilt: false, PreviewReason: null } run) return;
        var ranked = ReadRows(run.RunId, new(RowScope.Eligible), 0, HongKongParameters.PortfolioSize);
        if (ranked.Total != run.Eligible || ranked.Rows.Where((row, index) => row.Rank != index + 1 ||
            !row.Code.StartsWith("HK.", StringComparison.Ordinal)).Any()) return;
        using var tx = Begin();
        BuildHongKongPortfolio(run, null, ranked.Rows.Select(r => r.Code).ToArray(), tx);
        tx.Commit();
    }

    private static readonly Core.ScreeningParameters HongKongParameters = new();

    private RunSummary BuildHongKongPortfolio(RunSummary run, ShadowPortfolio? previous, string[] ranked,
        Microsoft.Data.Sqlite.SqliteTransaction tx)
    {
        if (ranked.Length < HongKongParameters.MinPortfolioSize ||
            previous is not null && !Screening.CanRebalance(previous.AsOf, run.AsOf)) return run;
        var held = previous?.Holdings.Where(h => h.Exit is null).Select(h => h.Stock.Code)
            .ToHashSet(StringComparer.Ordinal) ?? [];
        var changes = ranked.Select((code, i) => new Change(code, held.Contains(code) ? "Keep" : "Add",
            $"港股初筛第 {i + 1} 名，按 TTM 股息率排序"))
            .Concat(held.Except(ranked).Order(StringComparer.Ordinal)
                .Select(code => new Change(code, "Remove", "年度调仓，未进入本期港股组合"))).ToArray();
        var built = run with { PortfolioBuilt = true, Changes = changes };
        Execute("UPDATE screening_run SET portfolio_built=1, summary=$summary WHERE run_id=$id", tx,
            ("$summary", JsonSerializer.Serialize(built, ScreeningProtocol.Json)), ("$id", run.RunId));
        Execute("UPDATE screening_row SET in_portfolio=1 WHERE run_id=$id AND eligible=1 AND rank BETWEEN 1 AND $limit",
            tx, ("$id", run.RunId), ("$limit", ranked.Length));
        return built;
    }

    public RunSummary SaveHongKong(Dictionary<string, string> stocks, Dictionary<string, HongKongQuote> quotes,
        DateOnly day, DateTimeOffset now, bool catalog)
    {
        var raw = Compress(new { day, stocks, quotes });
        var hash = Convert.ToHexString(SHA256.HashData(raw));
        var id = $"HK-{now.UtcDateTime:yyyyMMddTHHmmssfffffff}-{hash[..8]}";
        var rows = stocks.Select(pair => HongKongScreen.Evaluate(id, day, pair.Key, pair.Value,
            quotes.GetValueOrDefault(pair.Key), now)).OrderByDescending(x => x.Stock.Eligible)
            .ThenByDescending(x => x.Stock.DividendYield).ThenBy(x => x.Stock.Code, StringComparer.Ordinal).ToArray();
        var counts = rows.SelectMany(x => x.Card.Rules).GroupBy(f => f.RuleId)
            .Select(g => new RuleCount(g.Key, g.Count(r => r.Outcome == Outcome.Fail), g.Count(r => r.Outcome == Outcome.Missing))).ToArray();
        var run = new RunSummary(id, day, catalog ? "hk-directory" : "hk-value-v1", rows.Length,
            rows.Count(x => x.Stock.Eligible), rows.Count(x => x.Card.Rules.Any(r => r.Outcome == Outcome.Missing)),
            false, counts, [], new()
            {
                ["MinHkdCap"] = HongKongScreen.MinCap, ["MaxPe"] = HongKongScreen.MaxPe,
                ["MinYield"] = HongKongScreen.MinYield, ["PortfolioSize"] = HongKongParameters.PortfolioSize,
                ["MinPortfolioSize"] = HongKongParameters.MinPortfolioSize
            }, catalog ? "仅有港交所目录，尚无可用快照。未进行筛选。" : null);
        var previous = catalog ? null : ReadPortfolio(hongKong: true);
        using var tx = Begin();
        Execute("""
            INSERT INTO screening_run VALUES($id,$date,$version,$time,$hash,0,$preview,$summary,$input)
            """, tx, ("$id", id), ("$date", Text(day)), ("$version", run.RuleVersion), ("$time", Text(now)),
            ("$hash", hash), ("$preview", run.PreviewReason), ("$summary", JsonSerializer.Serialize(run, ScreeningProtocol.Json)), ("$input", raw));
        using var cmd = Command("INSERT INTO screening_row VALUES($id,$code,$rank,$ok,0,$failed,0,$row,$card)", tx);
        int rank = 0;
        foreach (var (stock, card) in rows)
        {
            var ranked = stock.Eligible ? stock with { Rank = ++rank } : stock;
            var failed = card.Rules.Where(r => r.Outcome is Outcome.Fail or Outcome.Missing).Select(r => r.RuleId);
            Bind(cmd, ("$id", id), ("$code", stock.Code), ("$rank", ranked.Rank), ("$ok", stock.Eligible ? 1 : 0),
                ("$failed", "," + string.Join(',', failed) + ","), ("$row", JsonSerializer.Serialize(ranked, ScreeningProtocol.Json)),
                ("$card", JsonSerializer.Serialize(card, ScreeningProtocol.Json)));
            cmd.ExecuteNonQuery();
        }
        if (!catalog)
            run = BuildHongKongPortfolio(run, previous, rows.Where(x => x.Stock.Eligible)
                .Take(HongKongParameters.PortfolioSize).Select(x => x.Stock.Code).ToArray(), tx);
        tx.Commit();
        return run;
    }
}
