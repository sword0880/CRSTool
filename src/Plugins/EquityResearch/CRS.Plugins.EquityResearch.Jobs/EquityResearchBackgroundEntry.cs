using System.Security.Cryptography;
using System.Text.Json;
using CRS.Plugins.EquityResearch.Jobs.Sources;
using CRS.Plugins.EquityResearch.Jobs.Storage;
using CRS.Plugins.EquityResearch.Jobs.Sync;
using CRS.Worker.Abstractions;

namespace CRS.Plugins.EquityResearch.Jobs;

/// <summary>价值红利选股后台入口。数据只经 Worker 数据网关取得，插件不直接联网。</summary>
public sealed class EquityResearchBackgroundEntry : IContextualBackgroundPluginEntry
{
    internal const string UniverseJob = "sync-universe";
    internal const string DumpsJob = "sync-dumps";
    internal const string FullDumpJob = "sync-dumps-full";
    internal const string FinancialsJob = "sync-financials";
    internal const string HongKongJob = "screen-hk";
    internal const string HongKongFundamentalsJob = "sync-hk-fundamentals";
    internal const string ScreeningJob = "run-screening";
    private const string Zone = "China Standard Time";
    /// <summary>与 Worker 管道 128 KiB 帧保持余量，同雪球插件。</summary>
    internal const int MaximumReply = 120 * 1024;

    public IBackgroundPluginSession CreateSession() => throw new InvalidOperationException("价值红利选股需要独立存储上下文。");

    public IBackgroundPluginSession CreateSession(IBackgroundHostContext context) => new Session(context, TimeProvider.System);

    internal static IBackgroundPluginSession CreateSession(IBackgroundHostContext context, TimeProvider clock) => new Session(context, clock);

    private sealed class Session(IBackgroundHostContext context, TimeProvider clock)
        : IBackgroundPluginSession, IBackgroundQuerySession, IBackgroundPrivateDataSession, IGroupedBackgroundSession, IProgressBackgroundSession
    {
        // 同步任务与查询共用一个库连接。SQLite 连接不能并发使用，所有访问经同一把锁。
        private readonly SemaphoreSlim gate = new(1);
        private ResearchStore? store;

        public int MaximumConcurrentExecutions => 1;
        public BackgroundExecutionGroup ExecutionGroup(string jobId) => new("research", 1);

        // 计划默认关闭，由管理员在任务中心创建。首次全量日线只手动触发。
        public IReadOnlyList<BackgroundJobDescriptor> DescribeJobs() =>
        [
            new(UniverseJob, "同步证券表与估值", "0 30 20 ? * MON-FRI", Zone, false) { RequiresPlanCreation = true },
            new(DumpsJob, "同步日线增量与分红送配", "0 0 21 ? * MON-FRI", Zone, false) { RequiresPlanCreation = true },
            new(FullDumpJob, "下载 10 年日线全量", "0 0 0 1 1 ? 2099", Zone, false, ManualOnly: true),
            new(FinancialsJob, "同步候选股年报与扣非 ROE", "0 0/30 21-23,0-7 * * ?", Zone, false) { RequiresPlanCreation = true },
            new(HongKongJob, "同步港交所目录与富途港股筛选", "0 30 17 ? * MON-FRI", Zone, false) { RequiresPlanCreation = true },
            new(HongKongFundamentalsJob, "同步港股年报与分红并复筛", "0 0 18 ? * MON-FRI", Zone, false) { RequiresPlanCreation = true },
            new(ScreeningJob, "运行价值红利筛选", "0 0 22 1-7 5 ?", Zone, false) { RequiresPlanCreation = true },
            new("verify-filings", "核实 A 股与港股年报及公告", "0 15 19 ? * MON-FRI", Zone, false) { RequiresPlanCreation = true, QuietAfterSeconds = 120 }
        ];

        public ValueTask StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = context.OpenDataKey();
            try { store = new ResearchStore(context.DataDirectory, key); }
            finally { CryptographicOperations.ZeroMemory(key); }
            return ValueTask.CompletedTask;
        }

        public Task<BackgroundJobResult> ExecuteAsync(string jobId, CancellationToken cancellationToken) =>
            ExecuteWithProgressAsync(jobId,null,_=>Task.CompletedTask,cancellationToken);

        public async Task<BackgroundJobResult> ExecuteWithProgressAsync(string jobId, string? payload,
            Func<BackgroundProgress,Task> report, CancellationToken cancellationToken, Guid? commandId=null)
        {
            if (!string.IsNullOrEmpty(payload)) return new("Failed","不支持任务参数。");
            if (context is not IBackgroundFinancialDatasetContext data) return new("Failed", "宿主不支持研究数据集，请升级 Worker。");
            if (jobId is HongKongJob or HongKongFundamentalsJob or "verify-filings")
            {
                // 网络等待不占用库连接，港股采集期间允许读取 A 股和上次完成的批次。
                WorkProgress? latest = null;
                Task Track(BackgroundProgress progress)
                {
                    latest = progress.Work;
                    return report(progress);
                }
                async Task Save(Action<ResearchStore> write)
                {
                    if (!gate.Wait(0))
                    {
                        if (latest != null && !cancellationToken.IsCancellationRequested)
                            await FilingSync.NotifyAsync(report,new("SourceStarted") { Work=latest with {Phase=WorkPhase.WaitForStorage} },CancellationToken.None);
                        await gate.WaitAsync(CancellationToken.None);
                    }
                    try { write(store ?? throw new InvalidOperationException("研究库未启动。")); }
                    finally { gate.Release(); }
                }
                if (jobId == "verify-filings")
                    return await FilingSync.RunAsync(new ResearchGateway(data),clock,Save,cancellationToken,Track);
                if (jobId == HongKongFundamentalsJob)
                    return await HongKongFundamentalSync.RunAsync(new ResearchGateway(data), clock, Save, cancellationToken);
                return await HongKongScreen.RunAsync(data, clock, Save, cancellationToken);
            }
            await gate.WaitAsync(cancellationToken);
            try
            {
                var current = store ?? throw new InvalidOperationException("价值红利选股尚未启动。");
                var sync = new ResearchSync(current, data, context.DataDirectory, clock, report);
                switch (jobId)
                {
                    case UniverseJob:
                        // 行业成分每周一刷新一次，其余交易日只更新证券表和估值。
                        var monday = CRS.Timing.BeijingClock.Read(clock).DayOfWeek == DayOfWeek.Monday || current.LastSuccess("financial") is null;
                        return BackgroundJobResult.Success(await sync.SyncUniverseAsync(monday, cancellationToken));
                    case DumpsJob:
                        return BackgroundJobResult.Success(await sync.SyncDumpsAsync(false, cancellationToken));
                    case FullDumpJob:
                        return BackgroundJobResult.Success(await sync.SyncDumpsAsync(true, cancellationToken));
                    case FinancialsJob:
                        var (summary, _) = await sync.SyncFinancialsAsync(cancellationToken);
                        return BackgroundJobResult.Success(summary);
                    case ScreeningJob:
                        await report(new("SourceStarted") {Work=new(WorkPhase.Screening,0,null,null)});
                        return BackgroundJobResult.Success(Screening.Run(current, null, clock.GetUtcNow()).Summary);
                    default:
                        throw new InvalidOperationException("未知的价值红利选股任务。");
                }
            }
            catch (GatewayStopException error) { return Result(error.Status); }
            catch (Import.DumpFormatException) { return new("SourceSchemaChanged", "全市场文件的列、复权方式、币种或长度校验失败。"); }
            catch (InvalidOperationException) when (jobId == ScreeningJob && store?.LatestBarDate() is null)
            { return Result("NoBars"); }
            finally { gate.Release(); }
        }

        /// <summary>按架构 §3.1 映射：授权和配置问题拒绝，限流延后重试，其余失败。</summary>
        private static BackgroundJobResult Result(string status) => status switch
        {
            "RateLimited" => new("RetryDeferred", "同花顺限流，稍后重试。", TimeSpan.FromMinutes(30)),
            "NotConfigured" => new("AccessBlocked", "同花顺数据源未启用。"),
            "AuthorizationFailed" or "Forbidden" => new("AccessBlocked", "同花顺授权失败或插件无权使用研究数据集。"),
            "UnsupportedVersion" => new("Rejected", "Worker 不支持此版本的数据集请求，请升级 Worker。"),
            "HostNotAllowed" or "InvalidUrl" => new("SourceSchemaChanged", "全市场文件下载地址变化，需要更新 Worker 白名单。"),
            "DiskFull" => new("Failed", "磁盘空间不足，无法下载全市场文件。"),
            "UniverseIncomplete" => new("Failed", "证券表数量异常偏少，未覆盖已有数据。"),
            "NoBars" => new("Failed", "尚无日线，请先运行“同步日线增量与分红送配”，首次自动获取全量。"),
            _ => new("Failed", "数据网关返回 " + status)
        };

        public async Task<string> QueryAsync(string payload, CancellationToken token)
        {
            await gate.WaitAsync(token);
            try { return ScreeningQueries.Handle(store, payload, write: false, clock); }
            finally { gate.Release(); }
        }

        public async Task<string> AccessPrivateDataAsync(string payload, CancellationToken token)
        {
            await gate.WaitAsync(token);
            try { return ScreeningQueries.Handle(store, payload, write: true, clock); }
            finally { gate.Release(); }
        }

        public async ValueTask StopAsync(CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            try { store?.Dispose(); store = null; }
            finally { gate.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync(CancellationToken.None);
            gate.Dispose();
        }
    }
}

/// <summary>协议分派。读写分通道：普通查询拒绝写入，私有通道只接受写入。</summary>
internal static class ScreeningQueries
{
    public static string Handle(ResearchStore? store, string payload, bool write, TimeProvider clock)
    {
        ScreeningRequest request;
        try { request = JsonSerializer.Deserialize<ScreeningRequest>(payload, ScreeningProtocol.Json) ?? throw new JsonException(); }
        catch (JsonException) { return Error("InvalidRequest"); }
        if (request.Version != ScreeningProtocol.Version) return Error("UnsupportedVersion");
        if (write != (request.Operation is Operation.SaveManualCheck or Operation.RemoveHolding or Operation.QueueFilings)) return Error("InvalidRequest");
        if ((request.Operation == Operation.RemoveHolding) != (request.Removal is not null) ||
            (request.Operation == Operation.SaveManualCheck) != (request.Check is not null)) return Error("InvalidRequest");
        if (store is null) return Error("NotStarted");
        return request.Operation switch
        {
            Operation.QueueFilings => request.RunId is { } target && store.QueueFilings(target,request.Code) is { } queue
                ? Encode(queue) : Error("RunNotFound"),
            Operation.GetFilings => request.RunId is { } key && request.Code is { } symbol && store.FilingResults(key,symbol) is { } review
                ? FilingPage(review,request.Offset) : Error("RunNotFound"),
            Operation.GetHongKong => Encode(store.ReadHongKong()),
            Operation.GetPortfolio => Portfolio(store, request.RunId, false),
            Operation.GetHongKongPortfolio => Portfolio(store, request.RunId, true),
            Operation.RemoveHolding => Remove(store, request, clock),
            Operation.GetCoverage => Encode(Coverage(store)),
            // 未指定运行且尚无记录时 data 为 null，这是正常状态；指定的运行不存在才报错。
            Operation.GetRun => store.ReadRun(request.RunId) is { } run ? Encode(run)
                : request.RunId is null ? Encode<RunSummary?>(null) : Error("RunNotFound"),
            Operation.GetRows => Rows(store, request),
            Operation.GetSecurity => request.RunId is { } id && request.Code is { } code && store.ReadEvidence(id, code) is { } evidence
                ? Encode(evidence) : Error("RunNotFound"),
            Operation.SaveManualCheck => Save(store, request, clock),
            _ => Error("InvalidRequest")
        };
    }

    private static string FilingPage(FilingReview review,int offset)
    {
        if (offset<0 || offset>review.Facts.Length) return Error("InvalidRequest");
        return Encode(review with { Facts=review.Facts.Skip(offset).Take(12).ToArray() });
    }

    private static Coverage[] Coverage(ResearchStore store) =>
    [
        new("tickers", store.Count("security"), LastSuccess: store.LastSuccess("tickers")),
        new("valuations", store.Count("valuation"), LastSuccess: store.LastSuccess("valuations")),
        new("daily-bars", store.Count("daily_bar"), LastSuccess: store.LastSuccess("daily-k-10d") ?? store.LastSuccess("daily-k")),
        new("cash-events", store.Count("cash_event"), LastSuccess: store.LastSuccess("adjustment-factors")),
        new("annual-reports", store.Count("annual_report"), LastSuccess: store.LastSuccess("financials")),
        new("indicators", store.Count("indicator"), LastSuccess: store.LastSuccess("financials")),
        new("financial", store.FinancialCount(), LastSuccess: store.LastSuccess("financial"))
    ];

    private static string Portfolio(ResearchStore store, string? runId, bool hongKong)
    {
        var portfolio = store.ReadPortfolio(runId, hongKong);
        if (portfolio is null && runId is not null) return Error("RunNotFound");
        var reply = Encode(portfolio);
        if (portfolio is null || Fits(reply)) return reply;
        // 极长依据只缩短列表摘要，研究库保留原文。
        return Encode(portfolio with { Holdings = portfolio.Holdings.Select(h =>
            h.Exit is { Evidence.Length: > 120 } exit
                ? h with { Exit = exit with { Evidence = exit.Evidence[..120] + "…" } } : h).ToArray() });
    }

    private static string Remove(ResearchStore store, ScreeningRequest request, TimeProvider clock)
    {
        if (request.RunId is not { } id || request.Code is not { } code || request.Removal is not { } removal ||
            removal.Reason == ExitReason.RiskWarning || !Enum.IsDefined(removal.Reason) || !Enum.IsDefined(removal.Item))
            return Error("InvalidRequest");
        return store.RemoveHolding(id, code, removal, clock.GetUtcNow()) is { } exit ? Encode(exit) : Error("ExitConflict");
    }

    private static string Rows(ResearchStore store, ScreeningRequest request)
    {
        if (request.RunId is not { } runId || !store.RunExists(runId)) return Error("RunNotFound");
        if (request.Offset < 0 || request.Limit is < 1 or > ScreeningProtocol.PageSize) return Error("InvalidRequest");
        var filter = request.Filter ?? new(RowScope.All);
        if (filter.Search is { Length: > 48 } || filter.Search?.Any(char.IsControl) == true) return Error("InvalidRequest");
        if (filter.FailedRule is { } rule && !System.Text.RegularExpressions.Regex.IsMatch(rule, @"\A[RH](1[0-5]|[1-9])\z")) return Error("InvalidRequest");
        // 按回复大小缩页，至少返回 1 行，保证 offset 能前进。
        for (var limit = request.Limit; ; limit = Math.Max(1, limit / 2))
        {
            var encoded = Encode(store.ReadRows(runId, filter, request.Offset, limit));
            if (Fits(encoded) || limit == 1) return encoded;
        }
    }

    private static string Save(ResearchStore store, ScreeningRequest request, TimeProvider clock)
    {
        if (request.RunId is not { } runId || request.Code is not { } code || request.Check is not { } check) return Error("InvalidRequest");
        if (string.IsNullOrWhiteSpace(check.Note) || check.Note.Length > 1000 || !Enum.IsDefined(check.Item) || !Enum.IsDefined(check.Decision))
            return Error("InvalidRequest");
        return store.SaveCheck(runId, code, check with { Note = check.Note.Trim() }, clock.GetUtcNow()) is { } saved ? Encode(saved) : Error("RunNotFound");
    }

    private static string Encode<T>(T data, string? error = null) =>
        JsonSerializer.Serialize(new Reply<T>(ScreeningProtocol.Version, data, error), ScreeningProtocol.Json);

    private static string Error(string code) => Encode<object?>(null, code);

    /// <summary>回复要作为字符串嵌入 Worker 的 JSON 信封，按转义后的 UTF-8 长度计算，与雪球插件相同。</summary>
    internal static bool Fits(string payload) =>
        JsonEncodedText.Encode(payload).EncodedUtf8Bytes.Length <= EquityResearchBackgroundEntry.MaximumReply;
}
