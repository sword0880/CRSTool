using System.IO.Compression;
using System.Text.Json;
using CRS.Common.Net;
using CRS.Plugins.EquityResearch.Jobs.Sources;
using CRS.Plugins.EquityResearch.Jobs.Storage;
using CRS.Worker.Abstractions;

namespace CRS.Plugins.EquityResearch.Jobs.Sync;

internal sealed record HongKongQuote(string Code, string Status, decimal? Price, DateTimeOffset? Updated,
    DateTimeOffset? Listed, decimal? Pe, decimal? Pb, decimal? Yield, decimal? MarketCap, decimal? Turnover);

internal static class HongKongScreen
{
    private const int Batch = 80;
    internal const decimal MinCap = 5_000_000_000m, MaxPe = 15m, MinYield = 0.04m;
    internal static DateOnly LocalDate(DateTimeOffset time) => DateOnly.FromDateTime(time.ToOffset(TimeSpan.FromHours(8)).Date);

    public static async Task<BackgroundJobResult> RunAsync(IBackgroundFinancialDatasetContext data, TimeProvider clock,
        Func<Action<ResearchStore>, Task> save, CancellationToken token)
    {
        var started = clock.GetUtcNow();
        var stocks = new Dictionary<string, string>();
        var quotes = new Dictionary<string, HongKongQuote>();
        var processed = 0;
        HongKongStatus State(string status) => new(status, stocks.Count, processed, started);
        var directoryReady = false;
        async Task<BackgroundJobResult> Fail(string status)
        {
            await save(db =>
            {
                // 首次没有权限时只展示目录，不能用空报价覆盖已有结果或把缺失当淘汰。
                if (directoryReady && db.ReadHongKong()?.Run is null)
                    db.SaveHongKong(stocks, [], LocalDate(started), started, true);
                db.SetHongKongState(State(status));
            });
            var detail = status switch
            {
                "AuthorizationFailed" or "PermissionDenied" or "NotConfigured" => "请检查富途行情的公钥、AppKey 和 quote:read 权限。",
                "RateLimited" => "来源处于限流冷却期。",
                _ => "未生成新清单，保留此前的完整结果。"
            };
            var result = status switch
            {
                "AuthorizationFailed" or "PermissionDenied" or "NotConfigured" => "AccessBlocked",
                "RateLimited" => "RetryDeferred", _ => "Failed"
            };
            return new(result, $"港股目录 {stocks.Count} 只，已处理 {processed} 只。{status}。{detail}",
                status == "RateLimited" ? TimeSpan.FromMinutes(30) : null);
        }

        await save(db => db.SetHongKongState(State("Running")));
        try
        {
            var gateway = new ResearchGateway(data);
            var raw = await gateway.FetchAsync(new(1, "hk-tickers", []), token);
            if (raw is null) return await Fail("DirectoryUnavailable");
            using (var zip = new GZipStream(new MemoryStream(raw), CompressionMode.Decompress))
            {
                stocks = JsonSerializer.Deserialize<Dictionary<string, string>>(zip) ?? throw new InvalidDataException();
            }
            if (stocks.Count is < 1500 or > 6000 || stocks.Any(p => p.Key.Length != 8 || !p.Key.StartsWith("HK.", StringComparison.Ordinal)
                || !p.Key[3..].All(char.IsAsciiDigit) || string.IsNullOrWhiteSpace(p.Value))) throw new InvalidDataException();
            directoryReady = true;
            foreach (var group in stocks.Keys.Order(StringComparer.Ordinal).Chunk(Batch))
            {
                token.ThrowIfCancellationRequested();
                await save(db => db.SetHongKongState(State("Running")));
                var response = await gateway.FetchAsync(new(1, "hk-snapshots", group), token);
                if (response is null) return await Fail("InvalidResponse");
                var batch = JsonSerializer.Deserialize<HongKongQuote[]>(response) ?? throw new InvalidDataException();
                foreach (var row in batch)
                    if (row is null || !group.Contains(row.Code) || !quotes.TryAdd(row.Code, row)) throw new InvalidDataException();
                processed += group.Length;
            }

            // 取覆盖最多的香港市场报价日，异日、未来和过旧快照不参与排名。
            var now = clock.GetUtcNow();
            var day = quotes.Values.Where(q => q.Status == "NORMAL" && q.Updated is { } t && t <= now.AddMinutes(1) && q.Price > 0)
                .GroupBy(q => LocalDate(q.Updated!.Value)).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).FirstOrDefault();
            if (day is null || day.Count() < stocks.Count * 0.80m || day.Key < LocalDate(now).AddDays(-7)
                || day.Key > LocalDate(now)) return await Fail("InsufficientCoverage");
            if (day.Count(q => q.Pe.HasValue && q.Yield.HasValue && q.MarketCap > 0) < day.Count() * 0.80m)
                return await Fail("MissingFields");

            token.ThrowIfCancellationRequested();
            RunSummary? run = null;
            await save(db =>
            {
                run = db.SaveHongKong(stocks, quotes, day.Key, now, false);
                db.SetHongKongState(State("Succeeded"));
            });
            return BackgroundJobResult.Success($"港股 {day.Key:yyyy-MM-dd}，目录 {stocks.Count}，快照 {quotes.Count}，初筛 {run!.Eligible}，待人工排雷。");
        }
        catch (GatewayStopException ex) { return await Fail(ex.Status); }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or PayloadTooLargeException)
        { return await Fail("InvalidResponse"); }
        catch (OperationCanceledException) { await save(db => db.SetHongKongState(State("Cancelled"))); throw; }
    }

    internal static readonly string[] QuoteRules = ["H1", "H2", "H3", "H4", "H5"];

    internal static (StockRow Stock, Evidence Card) Evaluate(string id, DateOnly date, string code, string name,
        HongKongQuote? q, DateTimeOffset now, HongKongFacts? facts = null)
    {
        var listed = q?.Listed is { } l ? LocalDate(l) : (DateOnly?)null;
        var valid = q is { Status: "NORMAL", Price: > 0, Updated: { } u } && u <= now.AddMinutes(1) && LocalDate(u) == date;
        static Outcome Test(bool? value) => value switch { null => Outcome.Missing, true => Outcome.Pass, false => Outcome.Fail };
        RuleFact[] quoteRules =
        [
            new("H1", !valid && q?.Status is "SUSPENDED" or "DELISTED" ? Outcome.Fail : valid ? Outcome.Pass : Outcome.Missing,
                q?.Price, q?.Status switch { "SUSPENDED" => "停牌", "DELISTED" => "已退市", _ => valid ? "同日报价（港元）" : "无同日有效报价" }),
            new("H2", Test(listed is null ? null : listed <= date.AddYears(-3)), null, "上市满 3 年"),
            new("H3", Test(q?.MarketCap is not > 0 ? null : q.MarketCap >= MinCap), q?.MarketCap, "总市值至少 50 亿港元"),
            new("H4", Test(q?.Pe is null ? null : q.Pe > 0 && q.Pe <= MaxPe), q?.Pe, "市盈率 TTM 大于 0 且不超过 15"),
            new("H5", Test(q?.Yield is null ? null : q.Yield >= MinYield), q?.Yield, "富途税前股息率 TTM 至少 4%"),
            new("H6", Outcome.NotApplicable, q?.Pb, "市净率列示，人工核实行业与资产质量"),
            new("H7", Outcome.NotApplicable, q?.Turnover, "当日成交额（港元），20 日流动性另核")
        ];
        var quoteFail = quoteRules.FirstOrDefault(r => r.Outcome is Outcome.Fail or Outcome.Missing);
        // 财报规则只对行情初筛通过的证券取数。未同步时标为未采集，不当作缺失或通过。
        var report = quoteFail is null && facts is not null ? HongKongRules.Evaluate(facts, date, q?.Yield)
            : HongKongRules.NotCollected(quoteFail is null ? "港股年报与分红尚未同步" : "行情初筛未通过，未请求财报");
        RuleFact[] rules = [.. quoteRules, .. report.Rules];
        // 财报规则的“不通过”自动淘汰；缺数据只保留在人工检查中，避免字段缺口误删证券。
        var first = quoteFail ?? report.Rules.FirstOrDefault(r => r.Outcome == Outcome.Fail);
        var gaps = report.Rules.Count(r => r.Outcome == Outcome.Missing);
        var reason = first is not null
            ? (first.Outcome == Outcome.Missing ? "缺数据 · " : "未通过 · ") + (first.RuleId.Length > 2 || first.RuleId[1] > '5' ? first.RuleId + " " : "") + first.Reason
            : report.Collected ? gaps == 0 ? "财报规则通过，余项待人工" : $"财报缺 {gaps} 项，待人工排雷" : "待人工排雷";
        var stock = new StockRow(code, name, report.Financial, first is null, report.Cycle, DividendYield: q?.Yield, PeTtm: q?.Pe, PbMrq: q?.Pb,
            Payout: report.Payout, TroughYield: report.Trough, Reason: reason, MarketCap: q?.MarketCap, Turnover: q?.Turnover,
            Updated: q?.Updated, Automated: report.Automated.Length == 0 ? null : report.Automated);
        return (stock, new(id, code, rules, [], [], [], q?.Price, listed));
    }
}
