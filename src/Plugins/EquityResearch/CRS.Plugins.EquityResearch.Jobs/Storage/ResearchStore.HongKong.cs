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
        if (LatestPortfolio(true) is not null || ReadHongKong()?.Run is not { RuleVersion: "hk-value-v1" or "hk-value-v2" or HongKongRuleVersion,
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

    internal const string HongKongRuleVersion = "hk-value-v3";

    // ---- 港股年报与分红缓存 ----

    public void SaveHongKongFacts(string code, HongKongFacts facts) =>
        Execute("""
            INSERT INTO hk_fundamental(code,retrieved_utc,facts) VALUES($code,$time,$facts)
            ON CONFLICT(code) DO UPDATE SET retrieved_utc=excluded.retrieved_utc, facts=excluded.facts
            """, null, ("$code", code), ("$time", Text(facts.Retrieved)), ("$facts", JsonSerializer.Serialize(facts)));

    public Dictionary<string, HongKongFacts> ReadHongKongFacts()
    {
        using var command = Command("SELECT code,facts FROM hk_fundamental");
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, HongKongFacts>(StringComparer.Ordinal);
        while (reader.Read()) result[reader.GetString(0)] = JsonSerializer.Deserialize<HongKongFacts>(reader.GetString(1))!;
        return result;
    }

    /// <summary>年报变化慢，30 天内取过的不重复请求。按代码排序，中断后从未完成处继续。</summary>
    public string[] HongKongFactsDue(IEnumerable<string> codes, DateTimeOffset now)
    {
        var fresh = Strings("SELECT code FROM hk_fundamental WHERE retrieved_utc>=$since", ("$since", Text(now.AddDays(-30))))
            .ToHashSet(StringComparer.Ordinal);
        return codes.Where(c => !fresh.Contains(c)).Order(StringComparer.Ordinal).ToArray();
    }

    internal sealed record HongKongInput(DateOnly Day, Dictionary<string, string> Stocks, Dictionary<string, HongKongQuote> Quotes);

    /// <summary>最近一次有行情的港股批次输入，供财报同步后按同一报价复筛。</summary>
    public HongKongInput? LatestHongKongInput()
    {
        if (Scalar("""
            SELECT input FROM screening_run WHERE run_id LIKE 'HK-%' AND rule_version!='hk-directory'
            ORDER BY created_utc DESC LIMIT 1
            """) is not byte[] blob) return null;
        using var source = new System.IO.Compression.GZipStream(new MemoryStream(blob), System.IO.Compression.CompressionMode.Decompress);
        return JsonSerializer.Deserialize<HongKongInput>(source, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }

    public RunSummary SaveHongKong(Dictionary<string, string> stocks, Dictionary<string, HongKongQuote> quotes,
        DateOnly day, DateTimeOffset now, bool catalog)
    {
        // 财报事实随批次冻结；只取本批次目录内的证券。
        var facts = catalog ? [] : ReadHongKongFacts().Where(p => stocks.ContainsKey(p.Key)).ToDictionary(p => p.Key, p => p.Value);
        var raw = Compress(new { day, stocks, quotes, facts });
        var hash = Convert.ToHexString(SHA256.HashData(raw));
        var id = $"HK-{now.UtcDateTime:yyyyMMddTHHmmssfffffff}-{hash[..8]}";
        var rows = stocks.Select(pair => HongKongScreen.Evaluate(id, day, pair.Key, pair.Value,
            quotes.GetValueOrDefault(pair.Key), now, facts.GetValueOrDefault(pair.Key))).OrderByDescending(x => x.Stock.Eligible)
            .ThenByDescending(x => x.Stock.DividendYield).ThenBy(x => x.Stock.Code, StringComparer.Ordinal).ToArray();
        var counts = rows.SelectMany(x => x.Card.Rules).GroupBy(f => f.RuleId)
            .Select(g => new RuleCount(g.Key, g.Count(r => r.Outcome == Outcome.Fail), g.Count(r => r.Outcome == Outcome.Missing),
                g.Count(r => r.Outcome == Outcome.NotCollected))).ToArray();
        // 汇总的数据缺失只统计影响入选的行情规则；财报缺口按规则分别列在 counts 中。
        var run = new RunSummary(id, day, catalog ? "hk-directory" : HongKongRuleVersion, rows.Length,
            rows.Count(x => x.Stock.Eligible),
            rows.Count(x => x.Card.Rules.Any(r => HongKongScreen.QuoteRules.Contains(r.RuleId) && r.Outcome == Outcome.Missing)),
            false, counts, [], new()
            {
                ["MinHkdCap"] = HongKongScreen.MinCap, ["MaxPe"] = HongKongScreen.MaxPe,
                ["MinYield"] = HongKongScreen.MinYield, ["MinPayout"] = HongKongRules.MinPayout,
                ["MinPayoutFinancial"] = HongKongRules.MinPayoutFinancial, ["MaxReceivableGap"] = HongKongRules.MaxReceivableGap,
                ["TroughYieldFlag"] = HongKongRules.TroughYieldFlag, ["PortfolioSize"] = HongKongParameters.PortfolioSize,
                ["MinPortfolioSize"] = HongKongParameters.MinPortfolioSize
            }, catalog ? "仅有港交所目录，尚无可用快照。未进行筛选。" : null);
        // 同一时刻、同一输入的批次已存在时直接返回，重复运行不新增批次。
        if (ReadRun(id) is { } existing) return existing;
        var previous = catalog ? null : ReadPortfolio(hongKong: true);
        using var tx = Begin();
        Execute("""
            INSERT INTO screening_run VALUES($id,$date,$version,$time,$hash,0,$preview,$summary,$input)
            """, tx, ("$id", id), ("$date", Text(day)), ("$version", run.RuleVersion), ("$time", Text(now)),
            ("$hash", hash), ("$preview", run.PreviewReason), ("$summary", JsonSerializer.Serialize(run, ScreeningProtocol.Json)), ("$input", raw));
        using var cmd = Command("INSERT INTO screening_row VALUES($id,$code,$rank,$ok,$cycle,$failed,0,$row,$card)", tx);
        int rank = 0;
        foreach (var (stock, card) in rows)
        {
            var ranked = stock.Eligible ? stock with { Rank = ++rank } : stock;
            var failed = card.Rules.Where(r => r.Outcome is Outcome.Fail or Outcome.Missing).Select(r => r.RuleId);
            Bind(cmd, ("$id", id), ("$code", stock.Code), ("$rank", ranked.Rank), ("$ok", stock.Eligible ? 1 : 0), ("$cycle", stock.CycleReview ? 1 : 0),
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
