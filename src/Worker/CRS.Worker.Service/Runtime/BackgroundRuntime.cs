using System.Collections.Specialized;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;
using CRS.Worker.PluginHost;
using System.Data.Common;
using Quartz;
using CRS.Common.Concurrency;

namespace CRS.Worker.Service;

/// <summary>加密仓储是唯一权威；内存触发器、命令恢复和开始执行按同一门闩排序。</summary>
public sealed partial class BackgroundRuntime(ITaskRepository repository, BackgroundPluginCatalog catalog,
    Action<string, string, string>? diagnostics = null, Action? onUnresponsive = null,
    TimeSpan? executionTimeout = null, WorkerExecutionSettings? executionSettings = null,IWorkerNotificationGateway? notifications=null,SourceBudgetRegistry? sources=null,WorkerDataCleanup? cleanup=null,WorkerDocumentInbox? documentInbox=null,
    WorkerAnnualExchangeRates? annualRates=null, FinancialDataService? financialData=null) : IBackgroundControl, IAsyncDisposable
{
    private readonly WorkerExecutionSettings settings = (executionSettings ?? new()).Validate();
    internal IWorkerVpn? Vpn { get; init; }
    internal WorkerPluginUpdateMonitor? PluginUpdateMonitor { get; init; }
    private readonly HostedBackgroundJob? annualRatesJob = annualRates is null ? null
        : new(WorkerAnnualExchangeRates.ServiceId, WorkerAnnualExchangeRates.Descriptor, annualRates);
    private IEnumerable<HostedBackgroundJob> Jobs => annualRatesJob is null ? catalog.Jobs : catalog.Jobs.Append(annualRatesJob);
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationTokenSource queryStopping = new();
    private readonly HashSet<TaskCompletionSource> activeQueries = [];
    private readonly Dictionary<JobKey, ExecutionCancellation> running = [];
    private readonly Dictionary<JobKey, string> queued = [];
    private readonly Dictionary<string, SemaphoreSlim> pluginWriters = [];
    private IScheduler? scheduler;
    private bool maintenance;
    private string? fault;
    private readonly DateTimeOffset started = CRS.Timing.BeijingClock.Now;
    private static JobKey Key(TaskDefinition plan) => new(plan.JobId, plan.PluginId);
    private static TriggerKey TriggerKey(JobKey key, string kind) => new(key.Name + "." + kind, key.Group);
    private static bool StorageError(Exception error) => error is DbException or IOException or UnauthorizedAccessException or ObjectDisposedException;
    private static void Validate(string cron, string zone)
    {
        if (cron.Length > 120) throw new ArgumentException("Cron 不合法。");
        try { _ = new CronExpression(cron); } catch (FormatException) { throw new ArgumentException("Cron 不合法。"); }
        TimeZoneInfo.FindSystemTimeZoneById(zone);
    }
    private bool IsAnnualRates(TaskDefinition plan) => annualRatesJob is not null && plan.PluginId == annualRatesJob.PluginId;
    private bool HasHandler(TaskDefinition plan) => (IsAnnualRates(plan) || catalog.CanDispatch(plan.PluginId))
        && Jobs.Any(x => x.PluginId == plan.PluginId && x.Descriptor.JobId == plan.JobId);
    private async Task TripFaultAsync(string state)
    {
        fault ??= state;
        foreach (var source in running.Values) source.Cancel();
        if (scheduler is not null) await scheduler.Standby(CancellationToken.None);
        diagnostics?.Invoke("HostFault", "service", state);
    }
    public async Task StartAsync(CancellationToken token)
    {
        scheduler = await QuartzSchedulerBuilder.Create().UseProperties(new NameValueCollection
            { { "quartz.scheduler.instanceName", "CRS.Worker." + Guid.NewGuid().ToString("N") }, { "quartz.threadPool.maxConcurrency", settings.EffectiveMaxConcurrency.ToString(System.Globalization.CultureInfo.InvariantCulture) } }).BuildScheduler(token);
        scheduler.Context.Add("crs.worker.runtime", this);
        if (annualRatesJob is not null && catalog.Jobs.Any(x => x.PluginId == annualRatesJob.PluginId))
            catalog.Quarantine(annualRatesJob.PluginId, "ReservedHostId");
        foreach (var group in Jobs.GroupBy(x => x.PluginId).Select(x => x.ToArray()).ToArray())
        {
            try { foreach (var job in group) Validate(job.Descriptor.DefaultCron, job.Descriptor.TimeZoneId); }
            catch (Exception error) when (error is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException)
            { catalog.Quarantine(group[0].PluginId, "InvalidSchedule"); continue; }
            foreach (var job in group)
            {
            if (!WaitsForPlanCreation(job)) repository.RegisterDefault(job.PluginId, job.Descriptor);
            if(job.Descriptor.Diagnostic)
            {
                var diagnosticPlan=repository.Plans().Single(x=>x.PluginId==job.PluginId&&x.JobId==job.Descriptor.JobId);
                if(diagnosticPlan.Enabled)repository.Save(diagnosticPlan with{Enabled=false},diagnosticPlan.Revision);
            }
            if (!pluginWriters.ContainsKey(job.PluginId))
            {
                var limit = Math.Min(job.MaximumConcurrency, Math.Max(1, settings.EffectiveMaxConcurrency / 2));
                pluginWriters.Add(job.PluginId, new(limit, limit));
                pluginLimits.Add(job.PluginId, limit);
                waitingOrder.Add(job.PluginId, new());
            }
            if(job.ExecutionGroup is {} executionGroup)
            {
                var id=(job.PluginId,executionGroup.Id);
                if(!groupWriters.TryGetValue(id,out var groupWriter))
                {
                    var groupLimit=Math.Min(executionGroup.MaximumConcurrency,pluginLimits[job.PluginId]);
                    groupWriters.Add(id,groupWriter=new(groupLimit,groupLimit));
                }
                executionGroups.Add(new(job.Descriptor.JobId,job.PluginId),groupWriter);
            }
            await scheduler.AddJob(JobBuilder.Create<PluginJobDispatcher>().WithIdentity(job.Descriptor.JobId, job.PluginId).StoreDurably().Build(), cancellationToken: token);
            }
        }
        foreach (var plan in repository.Plans().Where(HasHandler))
        {
            await ApplyAsync(plan, token);
            var descriptor = Jobs.Single(x => x.PluginId == plan.PluginId && x.Descriptor.JobId == plan.JobId).Descriptor;
            // 年度更新只在计划时间已过、该年报价仍待更新时补跑。
            if (plan.Enabled && descriptor.RunOnStartup && plan.NotBefore is null
                && (!IsAnnualRates(plan) || annualRates!.NeedsCatchUp(plan)))
                await scheduler.ScheduleJob(AutomaticTrigger(plan, "startup").StartAt(CRS.Timing.BeijingClock.Now.AddSeconds(2)).Build(), cancellationToken: token);
        }
        await RestorePendingAsync(token);
        await ScheduleCleanupAsync(token);
        QueueCleanupRecovery(token);
        QueueFailureNotifications();
        await scheduler.Start(token);
    }
    private static TriggerBuilder<PluginJobDispatcher> AutomaticTrigger(TaskDefinition plan, string kind) => TriggerBuilder.Create<PluginJobDispatcher>()
        .WithIdentity(TriggerKey(Key(plan), kind)).ForJob(Key(plan))
        .UsingJobData("revision", plan.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private async Task ApplyAsync(TaskDefinition plan, CancellationToken token)
    {
        Validate(plan.Cron, plan.TimeZoneId);
        foreach (var kind in new[] { "cron", "startup", "retry" }) await scheduler!.UnscheduleJob(TriggerKey(Key(plan), kind), token);
        if (plan.Enabled)
        {
            await scheduler!.ScheduleJob(AutomaticTrigger(plan, "cron")
                .WithCronSchedule(plan.Cron, x => x.InTimeZone(TimeZoneInfo.FindSystemTimeZoneById(plan.TimeZoneId))
                    .WithMisfireInstruction(IsAnnualRates(plan) ? CronTriggerMisfireInstruction.FireAndProceed : CronTriggerMisfireInstruction.DoNothing)).Build(), cancellationToken: token);
            await ScheduleRetryAsync(plan, token);
        }
        repository.Reconciled(plan);
    }
    private async Task ScheduleRetryAsync(TaskDefinition plan, CancellationToken token)
    {
        await scheduler!.UnscheduleJob(TriggerKey(Key(plan), "retry"), token);
        if(repository.PendingRuns().Any(x=>x.PluginId==plan.PluginId && x.JobId==plan.JobId))return;
        if (plan.Enabled && plan.NotBefore is { } retry)
            await scheduler.ScheduleJob(AutomaticTrigger(plan, "retry").StartAt(retry > CRS.Timing.BeijingClock.Now ? retry : CRS.Timing.BeijingClock.Now).Build(), cancellationToken: token);
    }
    private async Task RestorePendingAsync(CancellationToken token)
    {
        foreach (var pending in repository.PendingRuns())
        {
            var plan = repository.Plans().SingleOrDefault(x => x.PluginId == pending.PluginId && x.JobId == pending.JobId);
            if (plan is null || !HasHandler(plan) || running.ContainsKey(Key(plan)) || queued.ContainsKey(Key(plan))) continue;
            var key = Key(plan); var nonce = Guid.NewGuid().ToString("N"); queued.Add(key, nonce);
            try
            {
                await scheduler!.UnscheduleJob(TriggerKey(key, "manual"), token);
                await scheduler.ScheduleJob(TriggerBuilder.Create().WithIdentity(TriggerKey(key, "manual")).ForJob(key)
                    .UsingJobData("manual", nonce).UsingJobData("request", pending.RequestId.ToString("N"))
                    .StartAt(ManualNotBefore(pending.RequestId,plan) is {} deadline && deadline>CRS.Timing.BeijingClock.Now?deadline:CRS.Timing.BeijingClock.Now).Build(), cancellationToken: token);
            }
            catch { queued.Remove(key); throw; }
        }
    }
    public async Task ReconcileAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (maintenance || automaticPluginAdmission.Reserved || fault is not null) return;
            foreach (var plan in repository.Plans().Where(x => x.NeedsReconcile && HasHandler(x))) await ApplyAsync(plan, token);
            await RestorePendingAsync(token);
            foreach (var plugin in pluginWriters.Keys) await WakeWaitingAsync(plugin, token);
            QueueCleanupRecovery(token);
            QueueFailureNotifications();
        }
        catch (Exception error) when (StorageError(error)) { await TripFaultAsync("StorageFault"); }
        finally { gate.Release(); }
    }
    private async Task<BackgroundResponse> HandleRequestAsync(BackgroundRequest request, BackgroundCaller caller, CancellationToken token)
    {
        // 路由按 WorkerCommands 登记。未登记的命令（含管道层转写的 AuditDenied 和 Linux 专用命令）进入核心处理。
        switch (WorkerCommands.Find(request.Command)?.Route)
        {
            case WorkerCommandRoute.FinancialData: return await HandleFinancialDataAsync(request, caller, token);
            case WorkerCommandRoute.AnnualRates: return await HandleAnnualRatesAsync(request, caller, token);
            case WorkerCommandRoute.LogSettings: return await HandleLogSettingsAsync(request, caller, token);
            case WorkerCommandRoute.Vpn: return await HandleVpnAsync(request, caller, token);
            case WorkerCommandRoute.PluginQuery: return await QueryPluginAsync(request, caller, token);
            case WorkerCommandRoute.Documents: return await HandleDocumentsAsync(request, caller, token);
            case WorkerCommandRoute.Cleanup: return await HandleCleanupAsync(request, caller, token);
            case WorkerCommandRoute.Notifications: return await HandleEmailAsync(request, caller, token);
        }
        await gate.WaitAsync(token);
        try
        {
            var response = await HandleCoreAsync(request, caller, token);
            // 只读查询不写审计；管理命令、拒绝审计和未登记命令照旧写入。
            if (fault is null && !WorkerCommands.IsQuery(request.Command))
                repository.Audit(caller.Sid, request.RequestId, request.Command, response.Code);
            return response;
        }
        catch (Exception error) when (StorageError(error))
        {
            await TripFaultAsync("StorageFault");
            return new(WorkerProtocol.Version, request.RequestId, "StorageFault");
        }
        finally { gate.Release(); }
    }
    private async Task<BackgroundResponse> HandleAnnualRatesAsync(BackgroundRequest request, BackgroundCaller caller, CancellationToken token)
    {
        if (annualRates is null) return new(WorkerProtocol.Version, request.RequestId, "UnknownCommand");
        return request.Command switch
        {
            WorkerProtocol.GetValuationExchangeRate => await annualRates.ValuationQueryAsync(request, caller.Sid, token),
            WorkerProtocol.GetAnnualExchangeRates => annualRates.Query(request, token),
            WorkerProtocol.RefreshAnnualExchangeRates => await annualRates.RefreshQueryAsync(request, token),
            WorkerProtocol.GetLegacyAnnualExchangeRates => annualRates.LegacyQuery(request, token),
            WorkerProtocol.GetLegacyAnnualExchangeRateSnapshot => annualRates.LegacySnapshotQuery(request, caller.Sid, token),
            WorkerProtocol.ImportAnnualExchangeRateSnapshot => annualRates.ImportDesktopSnapshot(request, caller.Sid, token),
            _ => new(WorkerProtocol.Version, request.RequestId, "UnknownCommand")
        };
    }
    /// <summary>来源存储失效时保留宿主健康诊断；缺失的来源快照不能当作Ready或空额度。</summary>
    private async Task<IReadOnlyList<SourceBudgetHealth>?> SourceHealthAsync()
    {
        try{return sources?.Snapshot();}
        catch(Exception error) when(StorageError(error)||error is InvalidDataException or FormatException)
        {
            await TripFaultAsync("StorageFault");
            return null;
        }
    }
    private async Task<BackgroundResponse> HandleCoreAsync(BackgroundRequest request, BackgroundCaller caller, CancellationToken token)
    {
        BackgroundResponse Reply(string code, CommandReceipt? receipt = null) => new(WorkerProtocol.Version, request.RequestId, code, Receipt: receipt);
        if (request.Command == "GetHealth")
        {
            var sourceHealth=fault=="StorageFault"?null:await SourceHealthAsync();
            BackgroundScheduling? scheduling=null;
            var degraded=catalog.Statuses.Any(x=>x.State=="Failed");
            if(fault!="StorageFault")
            {
                try
                {
                    degraded|=repository.Plans().Any(x=>x.NeedsReconcile||!HasHandler(x));
                    scheduling=SchedulingSnapshot();
                }
                catch(Exception error) when(StorageError(error)){await TripFaultAsync("StorageFault");}
            }
            var state = fault ?? (catalog.RequiresProcessRestart ? "PluginUnresponsive" : (maintenance || automaticPluginAdmission.Reserved) ? "Maintenance" : degraded ? "Degraded" : "Running");
            return new(WorkerProtocol.Version, request.RequestId, "Ok", new(state, started, CRS.Timing.BeijingClock.Now, Environment.ProcessId,
                scheduling,sourceHealth)
                {
                    WorkerBuild = WorkerProtocol.BuildIdentity,
                    WorkerVersion = typeof(BackgroundRuntime).Assembly.GetName().Version!.ToString(3),
                    PluginUpdates = PluginUpdateMonitor?.Snapshot,
                    PluginActivation = PluginActivation?.Snapshot
                }, Plugins: catalog.Statuses.ToArray());
        }
        if(request.Command=="GetTaskActivity")return TaskActivityPage(request,caller);
        if (fault is not null) return Reply(fault);
        if (catalog.RequiresProcessRestart) return Reply("PluginUnresponsive");
        if (request.PageSize < 1 || request.PageSize > (WorkerCommands.Find(request.Command)?.MaxPageSize ?? WorkerCommand.DefaultMaxPageSize)) return Reply("InvalidRequest");
        if (request.Command == WorkerProtocol.GetPluginPlanOptions) return ReadPluginPlanOptions(request);
        if (request.Command is "GetJobs" or "GetDiagnosticJobs" or "GetHistoryJobs")
        {
            var matching = repository.Plans().Where(x => request.Command switch
                {
                    "GetDiagnosticJobs" => Jobs.Any(job=>job.PluginId==x.PluginId&&job.Descriptor.JobId==x.JobId&&job.Descriptor.Diagnostic),
                    "GetJobs" => !Jobs.Any(job=>job.PluginId==x.PluginId&&job.Descriptor.JobId==x.JobId&&(job.Descriptor.ManualOnly||job.Descriptor.Diagnostic)),
                    _ => true
                });
            // 筛选清单的顺序须与游标一致，即使一个插件编号是另一编号的前缀。
            if (request.Command is "GetHistoryJobs" or "GetJobs")
                matching = matching.OrderBy(x => x.PluginId + ":" + x.JobId, StringComparer.Ordinal);
            var plans = matching.Where(x => request.Cursor is null || string.CompareOrdinal(x.PluginId + ":" + x.JobId, request.Cursor) > 0)
                .Take(request.PageSize + 1).ToArray();
            var page = plans.Take(request.PageSize).ToArray();
            if (request.Command == "GetJobs")
                for (var i = 0; i < page.Length; i++) page[i] = await DescribePlanAsync(page[i],token);
            return new(WorkerProtocol.Version, request.RequestId, "Ok", Jobs: page, NextCursor: plans.Length > page.Length ? page[^1].PluginId + ":" + page[^1].JobId : null);
        }
        // 新查询命令让旧服务明确返回不支持，避免忽略任务筛选后展示混合结果。
        if (request.Command is "GetHistory" or "GetFilteredHistory" or "GetHistoryByDate")
        {
            try
            {
                DateOnly? date=null;
                if(request.Command=="GetHistoryByDate")
                {
                    if(!DateOnly.TryParseExact(request.Payload,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None,out var parsed))return Reply("InvalidRequest");
                    date=parsed;
                }
                var size=request.PageSize;
                var page = repository.HistoryPage(request.Cursor,size,request.PluginId,request.JobId,request.ResultFilter,date);
                var deadlines=repository.Plans().ToDictionary(x=>(x.PluginId,x.JobId),x=>x.NotBefore);
                var pending=repository.PendingRuns().Where(x=>(request.PluginId is null || x.PluginId==request.PluginId) && (request.JobId is null || x.JobId==request.JobId))
                    .Take(10).Select(x=>new BackgroundPendingRequest(x.RequestId,x.PluginId,x.JobId,
                        repository.ReadCommandState(x.RequestId)?.Code=="RetryDeferred"?deadlines.GetValueOrDefault((x.PluginId,x.JobId)):null)).ToArray();
                BackgroundResponse Result()=>new(WorkerProtocol.Version, request.RequestId, "Ok", History: page.Rows, NextCursor: page.NextCursor,
                    AppliedResultFilter: request.ResultFilter,PendingRequests:pending,Payload:date?.ToString("yyyy-MM-dd"));
                // 较长检查点按实际消息大小缩小内部批次，保持128KiB帧限制。
                while(date is not null&&page.Rows.Count>1&&System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Result()).Length>110000)
                    page=repository.HistoryPage(request.Cursor,size=Math.Max(1,size/2),request.PluginId,request.JobId,request.ResultFilter,date);
                return Result();
            }
            catch (ArgumentException) { return Reply("InvalidRequest"); }
        }
        if(request.Command=="GetExecution")
        {
            if(!Guid.TryParseExact(request.ExecutionId,"N",out var id))return Reply("InvalidRequest");
            var record=repository.FindExecution(id.ToString("N"));
            if (record is { EndedUtc:null } && latestWork.TryGetValue(record.ExecutionId,out var live)
                && live.At>live.Persisted)
                record=record with { LiveAt=live.At,LiveWork=live.Detail.Work };
            return new(WorkerProtocol.Version,request.RequestId,record is null?"UnknownExecution":"Ok",Execution:record);
        }
        if (request.Command == "GetCommand")
        {
            var receipt = request.RelatedRequestId is { } related ? repository.FindCommand(related, caller.Sid) : null;
            return Reply(receipt is null ? "UnknownRequest" : "Ok", receipt);
        }
        if (request.Command == "AuditDenied" || !caller.CanManage) return Reply("Forbidden");
        if (maintenance) return Reply("Maintenance");
        if (request.Command == WorkerProtocol.AddPluginPlan) return await AddPluginPlanAsync(request, caller, token);
        if (request.Command is not ("RunNow" or "Pause" or "Resume" or "ChangeSchedule" or "CancelRun")) return Reply("UnknownCommand");
        var plan = repository.Plans().SingleOrDefault(x => x.PluginId == request.PluginId && x.JobId == request.JobId);
        if (plan is null || !HasHandler(plan)) return Reply("JobUnavailable");
        var descriptor = Jobs.Single(x => x.PluginId == plan.PluginId && x.Descriptor.JobId == plan.JobId).Descriptor;
        if (!IsAllowedVpnSelection(descriptor, request.VpnNode)) return Reply("InvalidVpnNode");
        if(request.Command is "Resume" or "ChangeSchedule" && descriptor.Diagnostic)
            return Reply("DiagnosticOnly");
        if(request.Command is "Resume" or "ChangeSchedule" && descriptor.ManualOnly)
            return Reply("ManualOnly");
        if(request.Command=="RunNow" && request.Payload is null && descriptor.ManualOnly)
            return Reply("ParametersRequired");
        // 跟进请求合并到尚未开始的同一任务，适用于无调用参数的采集任务。
        if (request.QueueIfRunning && (request.Command != "RunNow" || request.Payload is not null))
            return Reply("InvalidRequest");
        var accepted = false;
        try
        {
            var replayedRun=request.Command=="RunNow"&&repository.FindCommand(request.RequestId,caller.Sid) is not null;
            if (request.Command == "RunNow" && !replayedRun
                && (request.QueueIfRunning || !running.ContainsKey(Key(plan))))
            {
                var pending = repository.PendingRuns().Where(x => x.PluginId == plan.PluginId).ToArray();
                if (pending.Length >= settings.MaxPendingPerPlugin &&
                    !(request.QueueIfRunning && pending.Any(x => x.JobId == plan.JobId)))
                    return Reply("PluginBusy");
            }
            var receipt = repository.AcceptCommand(request, caller.Sid); accepted = true;
            if (receipt.State != "Pending") return Reply(receipt.Code, receipt);
            // AcceptCommand先校验相同ID的调用者和原始参数；运行中的同一命令重放只返回原受理状态。
            if(replayedRun)return Reply("Accepted",receipt);
            var code = "Ok";
            switch (request.Command)
            {
                case "RunNow":
                    if (!request.QueueIfRunning && running.ContainsKey(Key(plan)))
                    { code = "AlreadyRunning"; repository.CompleteCommand(request.RequestId, code); break; }
                    // 返回已接受之前已经提交加密待执行项；Quartz 应用失败由恢复循环继续处理。
                    try { await RestorePendingAsync(token); } catch (SchedulerException) { }
                    return Reply("Accepted", repository.FindCommand(request.RequestId, caller.Sid));
                case "CancelRun":
                    await CancelAsync(Key(plan), token); code = "Accepted"; break;
                default:
                    if (request.ExpectedRevision is null) { code = "RevisionRequired"; break; }
                    var next = request.Command switch
                    {
                        "Pause" => plan with { Enabled = false }, "Resume" => plan with { Enabled = true },
                        _ => plan with { Cron = request.Cron ?? "", TimeZoneId = CRS.Timing.BeijingClock.ZoneId,
                            VpnNode = request.VpnNode ?? plan.VpnNode }
                    };
                    Validate(next.Cron, next.TimeZoneId);
                    repository.Save(next, request.ExpectedRevision.Value, request.RequestId);
                    next = next with { Revision = plan.Revision + 1, NeedsReconcile = true };
                    if (!next.Enabled) await CancelAsync(Key(plan), token);
                    try { await ApplyAsync(next, token); } catch (SchedulerException) { code = "AcceptedNeedsReconcile"; }
                    break;
            }
            // Save 已将配置与命令完成状态同事务提交；重复请求返回原提交结果。
            if (repository.FindCommand(request.RequestId, caller.Sid)?.State != "Completed") repository.CompleteCommand(request.RequestId, code);
            return Reply(code, repository.FindCommand(request.RequestId, caller.Sid));
        }
        catch (Exception error) when (error is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException or InvalidOperationException)
        {
            if (accepted) repository.CompleteCommand(request.RequestId, "InvalidOrStaleRequest");
            return Reply("InvalidOrStaleRequest");
        }
    }
    private async Task CancelAsync(JobKey key, CancellationToken token)
    {
        repository.CancelPending(key.Group, key.Name); queued.Remove(key);
        RemoveWaiting(key);
        await scheduler!.UnscheduleJob(TriggerKey(key, "manual"), token);
        await scheduler.UnscheduleJob(TriggerKey(key, "ready"), token);
        if (running.TryGetValue(key, out var source)) source.Cancel();
        await WakeWaitingAsync(key.Group, token);
    }
    private async Task ExecuteSerializedAsync(DispatchInvocation invocation, CancellationToken cancellationToken)
    {
        var key = invocation.Key;
        TaskDefinition? plan = null; ExecutionCancellation? source = null; string? execution = null; Guid? request = null;string? payload=null;
        await gate.WaitAsync(stopping.Token);
        try
        {
            if (maintenance || automaticPluginAdmission.Reserved || fault is not null || catalog.RequiresProcessRestart || running.ContainsKey(key)) return;
            plan = repository.Plans().SingleOrDefault(x => x.PluginId == key.Group && x.JobId == key.Name);
            if (plan is null || !HasHandler(plan)) return;
            var manual = invocation.Manual;
            if (manual is not null)
            {
                if (!queued.TryGetValue(key, out var nonce) || nonce != manual) return;
                queued.Remove(key); request = Guid.ParseExact(invocation.Request!, "N");
            }
            else if (!plan.Enabled || invocation.Revision != plan.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)
                || repository.PendingRuns().Any(x=>x.PluginId==plan.PluginId&&x.JobId==plan.JobId)) return;
            if (request is null && plan.NotBefore > CRS.Timing.BeijingClock.Now
                || request is {} delayed && ManualNotBefore(delayed,plan)>CRS.Timing.BeijingClock.Now) return;
            if (request is { } manualRequest ? ManualNotBefore(manualRequest,plan) is null : plan.NotBefore is null)
                plan = plan with { Failures = 0 };
            source = new(stopping.Token,cancellationToken,executionTimeout??TimeSpan.FromMinutes(15),
                ()=>diagnostics?.Invoke("PluginCancellationFailed",key.Group,"CallbackFailed"));
            if(request is { } requestId)payload=repository.ReadCommand(requestId).Payload;
            execution = repository.Begin(plan, invocation.ScheduledUtc, request);
            running.Add(key, source);
            runningExecutions[key]=(execution,request);
        }
        catch (Exception error) when (StorageError(error)) { source?.Dispose(); await TripFaultAsync("StorageFault"); return; }
        finally { gate.Release(); }
        if (execution is null || source is null || plan is null) return;
        BackgroundJobResult result;
        var handler = Jobs.Single(x => x.PluginId == plan.PluginId && x.Descriptor.JobId == plan.JobId);
        // 参数来自已提交的持久命令，强杀恢复后继续使用同一业务操作。
        var work = Task.Run(() => plan.VpnNode is not null && (handler.Descriptor.SupportsVpn || plan.VpnNode.Length > 0)
            ? ExecuteVpnJobAsync(handler, plan, detail=>SaveProgressAsync(execution,detail,source.Token), source.Token)
            : handler.Session is IProgressBackgroundSession progress
            ?progress.ExecuteWithProgressAsync(plan.JobId,payload,detail=>SaveProgressAsync(execution,detail,source.Token),source.Token,request)
            :handler.Session is IParameterizedBackgroundSession parameterized
            ?parameterized.ExecuteAsync(plan.JobId,payload,source.Token,request):handler.Session.ExecuteAsync(plan.JobId,source.Token), CancellationToken.None);
        try
        {
            await Task.WhenAny(work,source.Requested);
            if(!work.IsCompleted)throw new OperationCanceledException(source.Token);
            result=await work;
        }
        catch (OperationCanceledException)
        {
            result=new("Cancelled");
            var drained=Task.WhenAll(work,source.Callbacks);
            try { await drained.WaitAsync(TimeSpan.FromSeconds(handler.Session is IsolatedPluginSession?5:2)); }
            catch (TimeoutException) when(!drained.IsCompleted)
            {
                await gate.WaitAsync(CancellationToken.None);
                try { await TripFaultAsync("UnresponsivePlugin"); onUnresponsive?.Invoke(); }
                finally { gate.Release(); }
                // 不释放仍被插件使用的连接；服务停止超时后由宿主终止进程。
                try { await drained; } catch (Exception) { }
            }
            catch (Exception) { }
            // 令牌取消不是业务回滚证明；收尾完成后保留插件实际返回的结果。
            if(work.IsCompletedSuccessfully)result=work.Result;
            else if(work.IsFaulted)result=ClassifyExecutionFailure(work.Exception!.GetBaseException());
        }
        // 仅记录异常类型，不能把插件异常消息中的凭据、地址参数或本机路径写入公开日志。
        catch (Exception error) { result = ClassifyExecutionFailure(error); }
        if (result.Status is not ("Succeeded" or "NotPublished" or "AccessBlocked" or "SourceSchemaChanged" or "RetryDeferred" or "Rejected" or "Failed" or "Cancelled")) result = new("Failed");
        // 摘要只用于展示和诊断，超长时截断并标记，不能把已成功的执行改判为失败。
        else if (result.Checkpoint is { Length: > BackgroundJobResult.MaximumCheckpointLength } longCheckpoint)
            result = result with { Checkpoint = BackgroundJobResult.TruncateCheckpoint(longCheckpoint) };
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            if (fault == "StorageFault") return;
            if(source.IsCancellationRequested&&result.Status=="RetryDeferred")result=new("Cancelled");
            if(source.TimedOut&&fault is null&&result.Status=="Cancelled")result=new("Failed","ExecutionTimeout");
            repository.End(execution, plan, result, request);
            QueueFailureNotifications();
            diagnostics?.Invoke("ExecutionCompleted", plan.PluginId + ":" + plan.JobId, result.Status);
            var updated = repository.Plans().Single(x => Key(x).Equals(key));
            await ScheduleRetryAsync(updated, CancellationToken.None);
        }
        catch (Exception error) when (StorageError(error)) { await TripFaultAsync("StorageFault"); }
        finally
        {
            latestWork.Remove(execution);
            running.Remove(key);runningExecutions.Remove(key);gate.Release();
            // 即使插件主体已经结束，仍需等取消回调结束才能释放会话与存储。
            var callbacks=source.Complete();
            try
            {
                try{await callbacks.WaitAsync(TimeSpan.FromSeconds(2));}
                catch(TimeoutException)
                {
                    await gate.WaitAsync(CancellationToken.None);
                    try{await TripFaultAsync("UnresponsivePlugin");onUnresponsive?.Invoke();}
                    finally{gate.Release();}
                    await callbacks;
                }
            }
            finally{source.Dispose();}
        }
        if(request is not null && (result.Status=="RetryDeferred" || TaskRetryPolicy.IsFailure(result.Status)))
            await ReconcileAsync(CancellationToken.None);
    }

    private async Task<TaskDefinition> DescribePlanAsync(TaskDefinition plan,CancellationToken token)
    {
        var key=Key(plan);
        var pending=waiting.ContainsKey(key)||queued.ContainsKey(key);
        var state = !HasHandler(plan)?"Unavailable":running.ContainsKey(key)?"Running":!plan.Enabled&&!pending?"Disabled":
            plan.NeedsReconcile?"Reconcile":plan.NotBefore is not null?plan.Failures>0?"Retry":"Deferred":pending?"Queued":"Waiting";
        var next = plan.Enabled && state!="Unavailable" && scheduler is not null
            ? (await scheduler.GetTrigger(TriggerKey(key,"cron"),token))?.NextFireTimeUtc : null;
        var supportsVpn = Jobs.Any(job => job.PluginId == plan.PluginId && job.Descriptor.JobId == plan.JobId && job.Descriptor.SupportsVpn);
        return plan with {PlanState=state,NextScheduledAt=next,SupportsVpn=supportsVpn};
    }
    /// <summary>阶段记录与控制查询共享短数据库门槛，落盘失败立即停止采集，避免产生虚假进度。</summary>
    private static BackgroundJobResult ClassifyExecutionFailure(Exception error)=>error switch
    {
        RunnerOutcomeUnknownException=>new("Failed","RunnerOutcomeUnknown"),
        WorkAdmissionException {Reason:"Capacity" or "WaitBudget" or "InputsChanged"} admission=>new("RetryDeferred","admission="+admission.Reason,TimeSpan.FromSeconds(30)),
        WorkAdmissionException {Reason:"Closed"}=>new("Failed","admission=Closed"),
        RunnerCallException remote=>new("Failed","runner="+remote.Code),
        _=>new("Failed","error="+error.GetType().Name[..Math.Min(error.GetType().Name.Length,128)])
    };
    private async Task SaveProgressAsync(string execution,BackgroundProgress progress,CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            // 每个执行独立采样。高频原件阶段仅在内存刷新，持久记录按时间合并，关键保存回执保留。
            if (progress.Work is { } work)
            {
                if (!runningExecutions.Values.Any(x=>x.Execution==execution)) return;
                work.Validate();
                var now=CRS.Timing.BeijingClock.Now;
                if (latestWork.TryGetValue(execution,out var last) && work.Phase is WorkPhase.Download or WorkPhase.Parse &&
                    now-last.Persisted < TimeSpan.FromSeconds(3))
                {
                    latestWork[execution]=(now,last.Persisted,new BackgroundProgress("SourceStarted"){Work=work});
                    return;
                }
                repository.AppendProgress(execution,progress);
                latestWork[execution]=(now,now,progress);
            }
            else
            {
                repository.AppendProgress(execution,progress);
                latestWork.Remove(execution);
            }
        }
        catch(Exception error) when(StorageError(error)){await TripFaultAsync("StorageFault");throw;}
        finally{gate.Release();}
    }
    public async Task EnterMaintenanceAsync(CancellationToken token)
    {
        Task[] queries;
        await gate.WaitAsync(token);
        try
        {
            maintenance = true;
            queries = activeQueries.Select(x => x.Task).ToArray();
            if (scheduler is not null && scheduler.Status != SchedulerStatus.Shutdown) await scheduler.Standby(token);
            queued.Clear();
            waiting.Clear(); foreach (var order in waitingOrder.Values) order.Clear(); wakeTickets.Clear();
            foreach (var source in running.Values) source.Cancel();
        }
        finally { gate.Release(); }
        queryStopping.Cancel(); // 插件取消回调不能在全局锁内执行。
        await Task.WhenAll(queries).WaitAsync(token);
        if (cleanupRecovery is not null) await cleanupRecovery.WaitAsync(token);
        if (failureNotifications is not null) await failureNotifications.WaitAsync(token);
        if (scheduler is not null && scheduler.Status != SchedulerStatus.Shutdown) await scheduler.Shutdown(waitForJobsToComplete: true, token);
        await catalog.DrainQueriesAsync(token);
    }
    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20)); await EnterMaintenanceAsync(deadline.Token);
        stopping.Cancel(); stopping.Dispose(); queryStopping.Dispose(); foreach (var writer in pluginWriters.Values) writer.Dispose();foreach(var writer in groupWriters.Values)writer.Dispose(); gate.Dispose();
    }
}

/// <summary>Quartz 按稳定 JobKey 防止重入，插件级写入门槛另约束共享 Session。</summary>
[DisallowConcurrentExecution]
public sealed class PluginJobDispatcher : IJob
{
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken) =>
        await ((BackgroundRuntime)context.Scheduler.Context["crs.worker.runtime"]!).DispatchAsync(context, cancellationToken);
}
