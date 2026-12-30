using System.Diagnostics;
using System.Globalization;
using CRS.Common.Net;
using CRS.Plugins.EquityResearch.Core;
using CRS.Plugins.EquityResearch.Jobs.Import;
using CRS.Plugins.EquityResearch.Jobs.Sources;
using CRS.Plugins.EquityResearch.Jobs.Storage;
using CRS.Worker.Abstractions;

namespace CRS.Plugins.EquityResearch.Jobs.Sync;

/// <summary>
/// 后台同步任务。每次执行在 <see cref="Budget"/> 内主动结束，给 Worker 15 分钟超时留余量；
/// 未完成的部分靠 fetch_attempt 和已入库事实在下次执行时续跑，不重复请求。
/// </summary>
internal sealed class ResearchSync(ResearchStore store, IBackgroundFinancialDatasetContext context, string dataDirectory, TimeProvider? clock = null)
{
    internal static readonly TimeSpan Budget = TimeSpan.FromMinutes(12);
    /// <summary>P0 实测：证券表 300 行约 63KB，低于 80KB 回复上限。</summary>
    internal const int TickerPage = 300;
    internal const int ValuationBatch = 100;
    internal const int StatementBatch = 10;
    internal const int StatementYears = 5;

    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly ResearchGateway gateway = new(context);
    private DateTimeOffset Now => time.GetUtcNow();
    private DateOnly Today => DateOnly.FromDateTime(CRS.Timing.BeijingClock.Read(time).DateTime);

    // ---- 证券、估值、金融股 ----

    public async Task<string> SyncUniverseAsync(bool industries, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var securities = new List<DatasetParser.Security>();
        for (var offset = 0; offset < 20_000; offset += TickerPage)
        {
            var body = await gateway.FetchAsync(new(FinancialDatasetRequest.CurrentVersion, "tickers", [], Limit: TickerPage, Offset: offset), token);
            if (body is null) break;
            var (rows, raw) = DatasetParser.Securities(body);
            securities.AddRange(rows);
            if (raw < TickerPage) break;
        }
        // 证券表是后续所有步骤的分母。取得的数量明显偏少时不覆盖，避免半页结果被当作全市场。
        if (securities.Count < 3000) throw new GatewayStopException("UniverseIncomplete");
        store.UpsertSecurities(securities.DistinctBy(s => s.Code).Select(s => (s.Code, s.Name, s.ListDate)).ToArray(), Now);
        store.RecordBatch("tickers", Now, "Ok", securities.Count);

        var codes = store.SecurityCodes();
        var valuations = new List<(string, decimal?, decimal?)>();
        foreach (var chunk in codes.Chunk(ValuationBatch))
        {
            token.ThrowIfCancellationRequested();
            if (await gateway.FetchAsync(new(FinancialDatasetRequest.CurrentVersion, "valuations", chunk), token) is { } body)
                valuations.AddRange(DatasetParser.Valuations(body).Select(v => (v.Code, v.Pe, v.Pb)));
        }
        store.UpsertValuations(valuations, Today);
        store.RecordBatch("valuations", Now, "Ok", valuations.Count);

        var financial = industries ? await SyncFinancialAsync(token) : -1;
        return string.Create(CultureInfo.InvariantCulture,
            $"证券 {securities.Count}，估值 {valuations.Count}，金融股 {(financial < 0 ? "未刷新" : financial.ToString(CultureInfo.InvariantCulture))}，请求 {gateway.Requests}，{watch.Elapsed.TotalSeconds:0} 秒");
    }

    /// <summary>
    /// 按同花顺行业指数名称识别金融股。没找到任何金融行业指数时不改动已有标记，并报告失败。
    /// 行业上限分组暂不使用同花顺行业：一只股票可能属于多个行业指数，P0 尚未确认取哪一级。
    /// </summary>
    private async Task<int> SyncFinancialAsync(CancellationToken token)
    {
        var catalog = await gateway.FetchAsync(new(FinancialDatasetRequest.CurrentVersion, "index-catalog", [], Tag: "industry"), token);
        var indices = catalog is null ? [] : DatasetParser.Indices(catalog).Where(i => DatasetParser.Financial(i.Name)).ToArray();
        if (indices.Length == 0) { store.RecordBatch("financial", Now, "NotFound", 0); return -1; }
        var members = new HashSet<string>(StringComparer.Ordinal);
        foreach (var index in indices)
            if (await gateway.FetchAsync(new(FinancialDatasetRequest.CurrentVersion, "index-members", [index.Code]), token) is { } body)
                members.UnionWith(DatasetParser.Members(body));
        if (members.Count == 0) { store.RecordBatch("financial", Now, "Empty", 0); return -1; }
        store.ReplaceFinancial(members);
        store.RecordBatch("financial", Now, "Ok", members.Count);
        return members.Count;
    }

    // ---- 全市场文件 ----

    /// <summary>full=true 时下载 10 年日线全量；否则只下载近 10 日增量。公司行动每次都整体替换。</summary>
    public async Task<string> SyncDumpsAsync(bool full, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var keepFrom = Today.AddDays(-ResearchStore.BarRetentionDays);
        // 本地日线落后超过 7 个交易日时，按同花顺文档改用全量文件。
        if (!full && (store.LatestBarDate() is not { } latest || latest < Today.AddDays(-10))) full = true;

        var bars = 0;
        var barFile = await gateway.StageAsync(full ? "daily-k" : "daily-k-10d", token);
        if (barFile is not null)
        {
            bars = await ImportAsync(barFile, async (stream, t) =>
            {
                var count = 0;
                var batch = new List<DumpBar>(50_000);
                await foreach (var bar in DumpReader.ReadBarsAsync(stream, keepFrom, t))
                {
                    batch.Add(bar);
                    if (batch.Count < 50_000) continue;
                    store.InsertBars(batch); count += batch.Count; batch.Clear();
                }
                store.InsertBars(batch); count += batch.Count;
                return count;
            }, token);
            store.PruneBars(keepFrom);
            store.RecordBatch(full ? "daily-k" : "daily-k-10d", Now, "Ok", bars, barFile.Sha256);
        }

        var actions = 0;
        var actionFile = await gateway.StageAsync("adjustment-factors", token);
        if (actionFile is not null)
        {
            actions = await ImportAsync(actionFile, async (stream, t) =>
            {
                var list = new List<DumpAction>();
                await foreach (var action in DumpReader.ReadActionsAsync(stream, t)) list.Add(action);
                return store.ReplaceActions(list);
            }, token);
            store.RecordBatch("adjustment-factors", Now, "Ok", actions, actionFile.Sha256);
        }
        return string.Create(CultureInfo.InvariantCulture,
            $"日线 {(barFile is null ? "未就绪" : bars + " 行")}{(full ? "（全量）" : "")}，公司行动 {(actionFile is null ? "未就绪" : actions + " 条")}，{watch.Elapsed.TotalSeconds:0} 秒");
    }

    /// <summary>只打开 Worker 写入本插件目录、名称由 Worker 生成的文件。导入后删除。</summary>
    private async Task<int> ImportAsync(FinancialDumpReply file, Func<Stream, CancellationToken, Task<int>> import, CancellationToken token)
    {
        if (file.FileName is not { Length: 40 } name || !Guid.TryParseExact(name[..32], "N", out _) || !name.EndsWith(".parquet", StringComparison.Ordinal))
            throw new GatewayStopException("InvalidResponse");
        var path = Path.Combine(dataDirectory, "datasets", name);
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != file.Length) throw new DumpFormatException("文件长度与 Worker 回执不符。");
            return await import(stream, token);
        }
        finally { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    // ---- 候选股年报与指标 ----

    /// <summary>
    /// 先用 Core 预筛出候选，只为候选拉年报和扣非 ROE。已请求过的年度不重复请求。
    /// 达到时间预算时停止，返回剩余数量；剩余为 0 表示候选已全部取得。
    /// </summary>
    public async Task<(string Summary, int Remaining)> SyncFinancialsAsync(CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var asOf = store.LatestBarDate() ?? throw new GatewayStopException("NoBars");
        var input = Screening.Input(store, asOf, []);
        var candidates = ValueDividendScreen.Prefilter(input);
        var latest = Screening.LatestFiscalYear(asOf);

        // 年报：按 10 只一批请求近 5 年，三张表各一次。
        var pending = candidates.Where(c => !store.Attempted(c, "statements", latest)).ToArray();
        var statements = 0;
        foreach (var chunk in pending.Chunk(StatementBatch))
        {
            if (watch.Elapsed > Budget) break;
            foreach (var part in new[] { StatementPart.Income, StatementPart.Balance, StatementPart.CashFlow })
                statements += await FetchStatementsAsync(chunk, part, token);
            foreach (var code in chunk) store.RecordAttempt(code, "statements", latest, Now);
        }

        // 扣非 ROE：先查最新年度（R9），通过全部年报规则的再补齐其余 4 年（折价排序）。
        var withReports = Screening.Input(store, asOf, []);
        var rules = ValueDividendScreen.Run(withReports with { Securities = withReports.Securities.Where(s => candidates.Contains(s.Security.Code)).ToArray() });
        var needsAll = rules.Securities.Where(s => s.Rules.Where(r => r.RuleId != "R9" && r.RuleId != "R15")
            .All(r => r.Outcome is RuleOutcome.Pass or RuleOutcome.NotApplicable)).Select(s => s.Code).ToHashSet(StringComparer.Ordinal);
        var indicators = 0;
        foreach (var code in candidates)
        {
            var years = needsAll.Contains(code) ? Enumerable.Range(latest - StatementYears + 1, StatementYears).Reverse() : [latest];
            foreach (var year in years)
            {
                if (watch.Elapsed > Budget) goto done;
                if (store.Attempted(code, "indicators", year)) continue;
                var body = await gateway.FetchAsync(new(FinancialDatasetRequest.CurrentVersion, "indicators", [code],
                    Report: year.ToString(CultureInfo.InvariantCulture) + "-4"), token);
                if (body is not null) { store.UpsertIndicator(code, year, DatasetParser.DeductedRoe(body)); indicators++; }
                store.RecordAttempt(code, "indicators", year, Now);
            }
        }
        done:
        var remaining = candidates.Count(c => !store.Attempted(c, "statements", latest)) +
            candidates.Count(c => !store.Attempted(c, "indicators", latest)) +
            needsAll.Sum(c => Enumerable.Range(latest - StatementYears + 1, StatementYears).Count(y => !store.Attempted(c, "indicators", y)));
        store.RecordBatch("financials", Now, remaining == 0 ? "Ok" : "Partial", statements + indicators);
        return (string.Create(CultureInfo.InvariantCulture,
            $"候选 {candidates.Count}，年报 {statements} 行，扣非 ROE {indicators} 期，剩余 {remaining}，请求 {gateway.Requests}，{watch.Elapsed.TotalSeconds:0} 秒"), remaining);
    }

    /// <summary>回复超过 80KB 时批次减半重试，减到 1 只仍超限就跳过并记录。</summary>
    private async Task<int> FetchStatementsAsync(string[] codes, StatementPart part, CancellationToken token)
    {
        var dataset = part switch { StatementPart.Income => "income", StatementPart.Balance => "balance", _ => "cashflow" };
        try
        {
            var body = await gateway.FetchAsync(new(FinancialDatasetRequest.CurrentVersion, dataset, codes, Period: "annual", Limit: StatementYears), token);
            if (body is null) return 0;
            var rows = DatasetParser.Statements(body, part);
            foreach (var row in rows) store.UpsertReport(row.Code, row.Year, row.Disclosed, part, row.Values);
            return rows.Count;
        }
        catch (PayloadTooLargeException) when (codes.Length > 1)
        {
            var half = codes.Length / 2;
            return await FetchStatementsAsync(codes[..half], part, token) + await FetchStatementsAsync(codes[half..], part, token);
        }
        catch (PayloadTooLargeException)
        {
            store.RecordBatch(dataset, Now, "PayloadTooLarge", 0);
            return 0;
        }
    }
}
