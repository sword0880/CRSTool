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
internal sealed class ResearchSync(ResearchStore store, IBackgroundFinancialDatasetContext context, string dataDirectory, TimeProvider? clock = null,
    Func<BackgroundProgress,Task>? report = null)
{
    private WorkPhase? lastPhase;
    private long lastReported;

    // 同一阶段最多每三秒一次，不按股票或行情行写日志。
    private Task ReportAsync(WorkPhase phase, int processed=0)
    {
        if (report == null || lastPhase==phase && Stopwatch.GetElapsedTime(lastReported)<TimeSpan.FromSeconds(3))
            return Task.CompletedTask;
        lastPhase=phase;
        lastReported=Stopwatch.GetTimestamp();
        return report(new("SourceStarted") {Work=new(phase,processed,null,null)});
    }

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
            await ReportAsync(WorkPhase.Securities,securities.Count);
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
            await ReportAsync(WorkPhase.Valuations,valuations.Count);
            token.ThrowIfCancellationRequested();
            if (await gateway.FetchAsync(new(FinancialDatasetRequest.CurrentVersion, "valuations", chunk), token) is { } body)
                valuations.AddRange(DatasetParser.Valuations(body).Select(v => (v.Code, v.Pe, v.Pb)));
        }
        store.UpsertValuations(valuations, Today);
        store.RecordBatch("valuations", Now, "Ok", valuations.Count);

        var industry = industries ? await SyncIndustriesAsync(codes.Count, token) : null;
        return string.Create(CultureInfo.InvariantCulture,
            $"证券 {securities.Count}，估值 {valuations.Count}，行业 {industry ?? "未刷新"}，请求 {gateway.Requests}，{watch.Elapsed.TotalSeconds:0} 秒");
    }

    /// <summary>覆盖率低于此值时不替换行业，避免部分成分请求失败把多数股票改成“行业未知”。</summary>
    internal const decimal MinimumIndustryCoverage = 0.8m;

    /// <summary>
    /// 同花顺行业指数分两级：881xxx 为二级行业，884xxx 为三级行业（2026-12-30 P0 样本：881101 种植业与林业，
    /// 884001 种子生产）。每只股票只属于一个二级行业，所以行业上限和金融股识别都按二级行业。
    /// 约 66 个二级行业，每周一刷新一次，约 3 分钟。
    /// </summary>
    private async Task<string> SyncIndustriesAsync(int universe, CancellationToken token)
    {
        var catalog = await gateway.FetchAsync(new(FinancialDatasetRequest.CurrentVersion, "index-catalog", [], Tag: "industry"), token);
        var indices = catalog is null ? [] : DatasetParser.Indices(catalog).Where(i => DatasetParser.SecondLevel(i.Code)).ToArray();
        if (indices.Length == 0) { store.RecordBatch("financial", Now, "NotFound", 0); return "目录为空"; }
        var members = new Dictionary<string, (string, bool)>(StringComparer.Ordinal);
        foreach (var index in indices.OrderBy(i => i.Code, StringComparer.Ordinal))
        {
            if (await gateway.FetchAsync(new(FinancialDatasetRequest.CurrentVersion, "index-members", [index.Code]), token) is not { } body) continue;
            // 正常情况下一只股票只出现在一个二级行业；万一重复，按指数代码取第一个，结果稳定。
            foreach (var code in DatasetParser.Members(body)) members.TryAdd(code, (index.Name, DatasetParser.Financial(index.Name)));
        }
        var financial = members.Values.Count(v => v.Item2);
        if (members.Count < universe * MinimumIndustryCoverage || financial == 0)
        {
            store.RecordBatch("financial", Now, "Incomplete", members.Count);
            return string.Create(CultureInfo.InvariantCulture, $"覆盖 {members.Count}/{universe}，不足，保留原分类");
        }
        store.ReplaceIndustries(members);
        store.RecordBatch("financial", Now, "Ok", members.Count);
        return string.Create(CultureInfo.InvariantCulture, $"{indices.Length} 个，覆盖 {members.Count}，金融股 {financial}");
    }

    // ---- 全市场文件 ----

    /// <summary>full=true 时下载 10 年日线全量；否则只下载近 10 日增量。公司行动每次都整体替换。</summary>
    public async Task<string> SyncDumpsAsync(bool full, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var keepFrom = Today.AddDays(-ResearchStore.BarRetentionDays);
        // 本地日线落后超过 7 个交易日时，按同花顺文档改用全量文件。
        if (!full && (store.LatestBarDate() is not { } latest || latest < Today.AddDays(-10))) full = true;

        await ReportAsync(WorkPhase.Bars);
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
                    await ReportAsync(WorkPhase.Bars,count);
                }
                store.InsertBars(batch); count += batch.Count;
                return count;
            }, token);
            store.PruneBars(keepFrom);
            store.RecordBatch(full ? "daily-k" : "daily-k-10d", Now, "Ok", bars, barFile.Sha256);
        }

        await ReportAsync(WorkPhase.Actions);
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
        var candidateSet = candidates.ToHashSet(StringComparer.Ordinal);
        var latest = Screening.LatestFiscalYear(asOf);
        var allYears = Enumerable.Range(latest - StatementYears + 1, StatementYears).Reverse().ToArray();

        // 年报：按 10 只一批请求近 5 年，三张表各一次。每批的写入和请求记录在同一批次内提交。
        var reported = store.Attempts("statements");
        var statements = 0;
        foreach (var chunk in candidates.Where(c => !reported.Contains((c, latest))).Chunk(StatementBatch))
        {
            if (watch.Elapsed > Budget) break;
            await ReportAsync(WorkPhase.Statements,statements);
            foreach (var part in new[] { StatementPart.Income, StatementPart.Balance, StatementPart.CashFlow })
                statements += await FetchStatementsAsync(chunk, part, token);
            store.RecordAttempts(chunk, "statements", [latest], Now);
            foreach (var code in chunk) reported.Add((code, latest));
        }

        // 扣非 ROE：先查最新年度（R9），通过其余年报规则的再补齐 5 年（折价排序）。
        var withReports = Screening.Input(store, asOf, []);
        var rules = ValueDividendScreen.Run(withReports with { Securities = withReports.Securities.Where(s => candidateSet.Contains(s.Security.Code)).ToArray() });
        var needsAll = rules.Securities.Where(s => s.Rules.Where(r => r.RuleId != "R9" && r.RuleId != "R15")
            .All(r => r.Outcome is RuleOutcome.Pass or RuleOutcome.NotApplicable)).Select(s => s.Code).ToHashSet(StringComparer.Ordinal);
        var attempted = store.Attempts("indicators");
        var indicators = 0;
        foreach (var code in candidates)
        {
            if (watch.Elapsed > Budget) break;
            var years = (needsAll.Contains(code) ? allYears : [latest]).Where(y => !attempted.Contains((code, y))).ToArray();
            if (years.Length == 0) continue;
            await ReportAsync(WorkPhase.Indicators,indicators);
            var results = new List<(int, decimal?, bool)>();
            foreach (var year in years)
            {
                var body = await gateway.FetchAsync(new(FinancialDatasetRequest.CurrentVersion, "indicators", [code],
                    Report: year.ToString(CultureInfo.InvariantCulture) + "-4"), token);
                results.Add((year, body is null ? null : DatasetParser.DeductedRoe(body), body is not null));
                if (body is not null) indicators++;
            }
            store.SaveIndicators(code, results, Now);
            foreach (var year in years) attempted.Add((code, year));
        }

        var remaining = candidates.Count(c => !reported.Contains((c, latest))) +
            candidates.Sum(c => (needsAll.Contains(c) ? allYears : [latest]).Count(y => !attempted.Contains((c, y))));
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
            store.SaveStatements(part, rows.Select(r => (r.Code, r.Year, r.Disclosed, (IReadOnlyDictionary<string, decimal?>)r.Values)).ToArray());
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
