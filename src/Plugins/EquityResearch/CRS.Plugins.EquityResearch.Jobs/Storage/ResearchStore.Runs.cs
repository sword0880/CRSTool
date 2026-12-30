using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Core = CRS.Plugins.EquityResearch.Core;

namespace CRS.Plugins.EquityResearch.Jobs.Storage;

/// <summary>筛选运行的写入和查询。行、证据和摘要都以协议 DTO 的 JSON 保存，查询时原样返回。</summary>
internal sealed partial class ResearchStore
{
    private static readonly string[] AutomaticRules = ["R1", "R2", "R3", "R4", "R5", "R6", "R7", "R8", "R9", "R10", "R12", "R14"];

    /// <summary>上一次已建立影子组合的运行中入选的股票。没有时为空，Core 按首次建仓处理。</summary>
    public IReadOnlyList<string> CurrentHoldings() =>
        ReadPortfolio()?.Holdings.Where(h => h.Exit is null).Select(h => h.Stock.Code).Order(StringComparer.Ordinal).ToArray() ?? [];

    /// <summary>一次事务写入整次运行。preview 不为空时不建立影子组合，下次运行不会把它当作持仓。</summary>
    public string SaveRun(Core.ScreeningInput input, Core.ScreeningResult result, IReadOnlySet<string> collected,
        string? preview, DateTimeOffset now)
    {
        var runId = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfffffff", CultureInfo.InvariantCulture) + "-" + result.InputSha256[..8].ToLowerInvariant();
        var built = result.PortfolioBuilt && preview is null;
        var portfolio = built ? result.Portfolio.ToHashSet(StringComparer.Ordinal) : [];
        var facts = input.Securities.ToDictionary(x => x.Security.Code, StringComparer.Ordinal);
        var extras = ReportExtras();
        var rows = result.Securities.Select(s => Project(s, facts[s.Code], collected.Contains(s.Code), portfolio.Contains(s.Code),
            extras.GetValueOrDefault(s.Code) ?? [])).ToArray();

        var counts = AutomaticRules.Append("R15").Select(rule => new RuleCount(rule,
            rows.Count(r => Rule(r.Rules, rule) == Outcome.Fail),
            rows.Count(r => Rule(r.Rules, rule) == Outcome.Missing),
            rows.Count(r => Rule(r.Rules, rule) == Outcome.NotCollected))).ToArray();
        var summary = new RunSummary(runId, result.AsOf, result.RuleVersion, rows.Length,
            result.Securities.Count(s => s.Eligible),
            rows.Count(r => r.Rules.Any(x => x.Outcome == Outcome.Missing)),
            built, counts, built ? result.Changes.Select(c => new Change(c.Code, c.Action, c.Reason)).ToArray() : [],
            Parameters(input.Parameters), preview);

        using var transaction = Begin();
        Execute("""
            INSERT INTO screening_run VALUES($id,$asOf,$rule,$now,$sha,$built,$preview,$summary,$input)
            """, transaction, ("$id", runId), ("$asOf", Text(result.AsOf)), ("$rule", result.RuleVersion), ("$now", Text(now)),
            ("$sha", result.InputSha256), ("$built", built ? 1 : 0), ("$preview", preview),
            ("$summary", JsonSerializer.Serialize(summary, ScreeningProtocol.Json)), ("$input", Compress(input)));
        using (var command = Command("INSERT INTO screening_row VALUES($run,$code,$rank,$eligible,$cycle,$failed,$portfolio,$row,$evidence)", transaction))
            foreach (var row in rows)
            {
                Bind(command, ("$run", runId), ("$code", row.Stock.Code), ("$rank", row.Stock.Rank), ("$eligible", row.Stock.Eligible ? 1 : 0),
                    ("$cycle", row.Stock.CycleReview ? 1 : 0), ("$failed", "," + string.Join(',', row.Failed) + ","),
                    ("$portfolio", row.InPortfolio ? 1 : 0), ("$row", JsonSerializer.Serialize(row.Stock, ScreeningProtocol.Json)),
                    ("$evidence", JsonSerializer.Serialize(row.Evidence with { RunId = runId }, ScreeningProtocol.Json)));
                command.ExecuteNonQuery();
            }
        transaction.Commit();
        return runId;
    }

    public RunSummary? ReadRun(string? runId)
    {
        var json = runId is null
            ? Scalar("SELECT summary FROM screening_run WHERE run_id NOT LIKE 'HK-%' ORDER BY created_utc DESC LIMIT 1") as string
            : Scalar("SELECT summary FROM screening_run WHERE run_id=$id", null, ("$id", runId)) as string;
        return json is null ? null : JsonSerializer.Deserialize<RunSummary>(json, ScreeningProtocol.Json);
    }

    public bool RunExists(string runId) => Scalar("SELECT 1 FROM screening_run WHERE run_id=$id", null, ("$id", runId)) is not null;

    /// <summary>
    /// 排序：有名次的按名次，没有名次的按代码排在后面。范围和规则过滤按 README 的约定。
    /// limit 由调用方根据回复大小再缩小。
    /// </summary>
    public RowPage ReadRows(string runId, RowFilter filter, int offset, int limit)
    {
        var where = filter.Scope switch
        {
            RowScope.Eligible => "eligible=1",
            RowScope.Excluded => "eligible=0",
            _ => "1=1"
        };
        if (filter.CycleReviewOnly) where += " AND cycle_review=1";
        var parameters = new List<(string, object?)> { ("$run", runId), ("$offset", offset), ("$limit", limit) };
        if (filter.FailedRule is { } rule) { where += " AND instr(failed,$rule)>0"; parameters.Add(("$rule", "," + rule + ",")); }
        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            where += " AND (instr(code,$search)>0 OR instr(upper(json_extract(row,'$.name')),$search)>0)";
            parameters.Add(("$search", filter.Search.Trim().ToUpperInvariant()));
        }
        var total = Convert.ToInt32(Scalar($"SELECT count(*) FROM screening_row WHERE run_id=$run AND {where}", null, [.. parameters]), CultureInfo.InvariantCulture);
        using var command = Command($"""
            SELECT row,
                (SELECT count(*) FROM manual_check m WHERE m.run_id=s.run_id AND m.code=s.code),
                (SELECT count(*) FROM manual_check m WHERE m.run_id=s.run_id AND m.code=s.code AND decision!='Pass')
            FROM screening_row s WHERE run_id=$run AND {where}
            ORDER BY rank IS NULL, rank, code LIMIT $limit OFFSET $offset
            """, null, [.. parameters]);
        using var reader = command.ExecuteReader();
        var rows = new List<StockRow>();
        while (reader.Read())
        {
            var stock = JsonSerializer.Deserialize<StockRow>(reader.GetString(0), ScreeningProtocol.Json)!;
            rows.Add(stock with { Reviewed = reader.GetInt32(1), Concerns = reader.GetInt32(2) });
        }
        return new(runId, offset, total, rows.ToArray());
    }

    public Evidence? ReadEvidence(string runId, string code)
    {
        if (Scalar("SELECT evidence FROM screening_row WHERE run_id=$run AND code=$code", null, ("$run", runId), ("$code", code)) is not string json)
            return null;
        var evidence = JsonSerializer.Deserialize<Evidence>(json, ScreeningProtocol.Json)!;
        using var command = Command("SELECT item,decision,note,checked_utc FROM manual_check WHERE run_id=$run AND code=$code ORDER BY item", null,
            ("$run", runId), ("$code", code));
        using var reader = command.ExecuteReader();
        var checks = new List<ManualCheck>();
        while (reader.Read())
            checks.Add(new(Enum.Parse<CheckItem>(reader.GetString(0)), Enum.Parse<Decision>(reader.GetString(1)), reader.GetString(2),
                DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        return evidence with { Checks = checks.ToArray() };
    }

    public SavedCheck? SaveCheck(string runId, string code, CheckInput input, DateTimeOffset now)
    {
        if (Scalar("SELECT 1 FROM screening_row WHERE run_id=$run AND code=$code", null, ("$run", runId), ("$code", code)) is null) return null;
        Execute("""
            INSERT INTO manual_check VALUES($run,$code,$item,$decision,$note,$now)
            ON CONFLICT(run_id,code,item) DO UPDATE SET decision=excluded.decision, note=excluded.note, checked_utc=excluded.checked_utc
            """, null, ("$run", runId), ("$code", code), ("$item", input.Item.ToString()), ("$decision", input.Decision.ToString()),
            ("$note", input.Note), ("$now", Text(now)));
        return new(runId, code, new(input.Item, input.Decision, input.Note, now));
    }

    /// <summary>复现用：取回某次运行的完整输入。</summary>
    public Core.ScreeningInput? ReadInput(string runId)
    {
        if (runId.StartsWith("HK-", StringComparison.Ordinal)) return null;
        if (Scalar("SELECT input FROM screening_run WHERE run_id=$id", null, ("$id", runId)) is not byte[] blob) return null;
        using var source = new GZipStream(new MemoryStream(blob), CompressionMode.Decompress);
        return JsonSerializer.Deserialize<Core.ScreeningInput>(source);
    }

    // ---- 投影 ----

    private sealed record Projected(StockRow Stock, RuleFact[] Rules, Evidence Evidence, string[] Failed, bool InPortfolio);

    private static Projected Project(Core.SecurityResult result, Core.SecurityInput input, bool collected, bool inPortfolio,
        Dictionary<int, decimal?> extras)
    {
        var rules = result.Rules.Select(r => new RuleFact(r.RuleId, Map(r, collected), r.Value, Map(r, collected) == Outcome.NotCollected ? "未请求年报" : r.Reason)).ToArray();
        var failed = rules.Where(r => AutomaticRules.Contains(r.RuleId) && r.Outcome is Outcome.Fail or Outcome.Missing or Outcome.NotCollected)
            .Select(r => r.RuleId).ToArray();
        decimal? Value(string id) => rules.FirstOrDefault(r => r.RuleId == id)?.Value;
        string? reason = null;
        if (failed.Length > 0)
        {
            var first = rules.First(r => r.RuleId == failed[0]);
            reason = first.Reason is { Length: > 0 } text ? $"{first.RuleId} {text}" : first.RuleId;
        }
        var stock = new StockRow(result.Code, input.Security.Name, input.Security.IsFinancial, result.Eligible, result.CycleReview,
            input.Security.Industry, result.Rank, result.Discount, result.DividendYield, input.Valuation.PeTtm, input.Valuation.PbMrq,
            Value("R14"), Value("R15"), reason);
        var reports = input.Reports.OrderByDescending(r => r.FiscalYear).Select(r => new Report(r.FiscalYear, r.ParentNetProfit, r.BasicEps,
            r.OperatingIncome, r.AccountsReceivable, r.OperatingCashFlow, r.CapitalExpenditure, r.Cash, r.TotalDebt, r.DeductedRoePercent,
            extras.GetValueOrDefault(r.FiscalYear))).ToArray();
        // 证据卡只带最近 30 次公司行动，控制单条回复大小。规则最多用到近 4 年。
        var events = input.Events.OrderByDescending(e => e.ExDate).Take(30)
            .Select(e => new CashEvent(e.ExDate, e.DividendPerShare, e.BonusPerShare)).ToArray();
        var close = input.Bars.OrderByDescending(b => b.Date).FirstOrDefault()?.Close;
        var evidence = new Evidence("", result.Code, rules, events, reports, [], close, input.Security.ListDate);
        return new(stock, rules, evidence, failed, inPortfolio);
    }

    /// <summary>预筛已排除、没有请求年报的股票，依赖年报的规则显示为 NotCollected，与“已请求但缺失”分开。只影响展示。</summary>
    private static Outcome Map(Core.RuleResult rule, bool collected) => rule.Outcome switch
    {
        Core.RuleOutcome.Missing when !collected && rule.RuleId is "R3" or "R9" or "R10" or "R12" or "R14" or "R15" => Outcome.NotCollected,
        Core.RuleOutcome.Pass => Outcome.Pass,
        Core.RuleOutcome.Fail => Outcome.Fail,
        Core.RuleOutcome.Missing => Outcome.Missing,
        Core.RuleOutcome.Flag => Outcome.Flag,
        _ => Outcome.NotApplicable
    };

    private static Outcome? Rule(RuleFact[] rules, string id) => rules.FirstOrDefault(r => r.RuleId == id)?.Outcome;

    private static Dictionary<string, decimal> Parameters(Core.ScreeningParameters p) => new()
    {
        ["minMarketCap"] = p.MinMarketCap, ["minTurnover"] = p.MinTurnover, ["maxPe"] = p.MaxPe, ["maxPb"] = p.MaxPb,
        ["minYield"] = p.MinYield, ["minPayout"] = p.MinPayout, ["minPayoutFinancial"] = p.MinPayoutFinancial,
        ["maxReceivableGap"] = p.MaxReceivableGap, ["troughYieldFlag"] = p.TroughYieldFlag, ["roeCap"] = p.RoeCap,
        ["portfolioSize"] = p.PortfolioSize, ["minPortfolioSize"] = p.MinPortfolioSize, ["maxPerIndustry"] = p.MaxPerIndustry,
        ["keepRank"] = p.KeepRank, ["swapGap"] = p.SwapGap
    };

    private static byte[] Compress<T>(T input)
    {
        using var memory = new MemoryStream();
        using (var zip = new GZipStream(memory, CompressionLevel.Optimal, leaveOpen: true)) JsonSerializer.Serialize(zip, input);
        return memory.ToArray();
    }
}
