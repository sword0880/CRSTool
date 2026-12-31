using CRS.Plugins.EquityResearch.Jobs.Sources;
using CRS.Plugins.EquityResearch.Jobs.Storage;
using CRS.Worker.Abstractions;

namespace CRS.Plugins.EquityResearch.Jobs.Sync;

/// <summary>
/// 为最近一次港股行情初筛通过的证券取富途年报和分红，每只 5 个请求，按代码顺序。
/// 满 10 分钟在证券之间让出任务槽，已取得的证券 30 天内不重复请求。全部取得后用同一份行情重新生成批次。
/// </summary>
internal static class HongKongFundamentalSync
{
    internal static readonly string[] Kinds = ["income", "balance", "cashflow", "indicators", "dividends"];

    public static async Task<BackgroundJobResult> RunAsync(ResearchGateway gateway, TimeProvider clock,
        Func<Action<ResearchStore>, Task> save, CancellationToken token)
    {
        var started = clock.GetTimestamp();
        ResearchStore.HongKongInput? input = null;
        string[] due = [];
        int candidates = 0;
        await save(db =>
        {
            input = db.LatestHongKongInput();
            if (input is null) return;
            var now = clock.GetUtcNow();
            // 只对行情规则全部通过的证券取财报，财报规则本身不参与这一步。
            var passed = input.Stocks.Keys.Where(code =>
            {
                var (_, card) = HongKongScreen.Evaluate("", input.Day, code, input.Stocks[code], input.Quotes.GetValueOrDefault(code), now);
                return card.Rules.Where(r => HongKongScreen.QuoteRules.Contains(r.RuleId)).All(r => r.Outcome == Outcome.Pass);
            }).ToArray();
            candidates = passed.Length;
            due = db.HongKongFactsDue(passed, now);
        });
        if (input is null) return new("Failed", "尚无港股行情批次，请先运行“同步港交所目录与富途港股筛选”。");
        var done = 0;
        foreach (var code in due)
        {
            token.ThrowIfCancellationRequested();
            if (clock.GetElapsedTime(started) >= TimeSpan.FromMinutes(10))
                return new("RetryDeferred", $"港股财报 {candidates} 只候选，本轮取得 {done} 只，剩余 {due.Length - done} 只待续跑。", TimeSpan.FromSeconds(15));
            var parts = new Dictionary<string, byte[]?>();
            try
            {
                foreach (var kind in Kinds)
                    parts[kind] = await gateway.FetchAsync(new(1, "hk-fundamentals", [code], Tag: kind), token);
            }
            catch (GatewayStopException e) when (e.Status == "RateLimited")
            {
                return new("RetryDeferred", $"港股财报在 {code} 处限流，已取得 {done} 只，待冷却后续跑。", TimeSpan.FromMinutes(30));
            }
            catch (GatewayStopException e) when (e.Status is "AuthorizationFailed" or "PermissionDenied" or "NotConfigured")
            {
                return new("AccessBlocked", $"富途财报无权限（{e.Status}），已取得 {done} 只。请核对 quote:read 授权。");
            }
            catch (GatewayStopException e) when (e.Status is "InvalidRequest" or "UnsupportedVersion")
            {
                return new("Rejected", "当前 Worker 不支持港股年报数据集，请升级 Worker 后重试。");
            }
            catch (GatewayStopException e)
            {
                return new("Failed", $"港股财报在 {code} 处中止（{e.Status}），已取得 {done} 只，下次从未完成处继续。");
            }
            catch (PayloadTooLargeException) { parts.Clear(); }
            // 任一报表返回不可用时整只跳过，留待下次，不写入半套数据。
            if (parts.Count != Kinds.Length || parts.Values.Any(v => v is null)) continue;
            var years = HongKongFundamentals.Merge(HongKongFundamentals.Reports(parts["income"]), HongKongFundamentals.Reports(parts["balance"]),
                HongKongFundamentals.Reports(parts["cashflow"]), HongKongFundamentals.Reports(parts["indicators"]));
            var facts = new HongKongFacts(years, HongKongFundamentals.Dividends(parts["dividends"]), clock.GetUtcNow());
            await save(db => db.SaveHongKongFacts(code, facts));
            done++;
        }
        RunSummary? run = null;
        await save(db => run = db.SaveHongKong(input.Stocks, input.Quotes, input.Day, clock.GetUtcNow(), false));
        var failed = run!.Counts.Where(c => HongKongRules.Ids.Contains(c.RuleId)).Sum(c => c.Failed);
        return BackgroundJobResult.Success($"港股财报：候选 {candidates} 只，本轮取得 {done} 只。按 {input.Day:yyyy-MM-dd} 报价复筛，入选 {run.Eligible} 只，财报规则淘汰 {failed} 项。");
    }
}
