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

    // 复用冻结行和逐项人工结论，港股不写 A 股的建仓标志，也不参与 A 股最新批次查询。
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
                ["MinYield"] = HongKongScreen.MinYield
            }, catalog ? "仅有港交所目录，尚无可用快照。未进行筛选。" : null);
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
        tx.Commit();
        return run;
    }
}
