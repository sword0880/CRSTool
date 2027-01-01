namespace CRS.Worker.Abstractions;

/// <summary>只报告预定义阶段的耗时，不传路径、标识、密钥或异常正文。旧宿主可不提供。</summary>
public interface IBackgroundStartupDiagnostics
{
    void ReportStartup(BackgroundStartupPhase phase, long elapsedMilliseconds);
}

public enum BackgroundStartupPhase
{
    StorageDriver, StorageOpen, StorageIdentity, StorageReady, StorageMigration, DirectoryRead, DirectoryDecode, DirectoryMap
}

/// <summary>后台插件只声明任务和处理器；调度器与持久计划由服务唯一持有。</summary>
public interface IBackgroundPluginEntry
{
    IBackgroundPluginSession CreateSession();
}

/// <summary>无界面会话，不持有桌面登录态、税务密钥或根服务容器。</summary>
public interface IBackgroundPluginSession : IAsyncDisposable
{
    IReadOnlyList<BackgroundJobDescriptor> DescribeJobs();
    ValueTask StartAsync(CancellationToken cancellationToken);
    Task<BackgroundJobResult> ExecuteAsync(string jobId, CancellationToken cancellationToken);
    ValueTask StopAsync(CancellationToken cancellationToken);
}

/// <summary>任务显式接收本次执行的代理，避免修改进程或系统的网络设置。</summary>
public interface IProxyBackgroundSession
{
    Task<BackgroundJobResult> ExecuteViaProxyAsync(string jobId, System.Net.IWebProxy? proxy, CancellationToken cancellationToken);

    // 旧插件仍按本次指定的线路执行，不支持阶段上报时也不能改为直连。
    Task<BackgroundJobResult> ExecuteViaProxyWithProgressAsync(string jobId, System.Net.IWebProxy? proxy,
        Func<BackgroundProgress,Task> report, CancellationToken token) => ExecuteViaProxyAsync(jobId,proxy,token);
}

/// <summary>仅在会话的任务、连接和进度回调都可并发时显式声明；旧插件默认串行。</summary>
public interface IConcurrentBackgroundSession
{
    int MaximumConcurrentExecutions { get; }
}

/// <summary>可选的会话内执行组；宿主在加载时校验声明，分别限制长采集与短控制任务。</summary>
public interface IGroupedBackgroundSession : IConcurrentBackgroundSession
{
    BackgroundExecutionGroup ExecutionGroup(string jobId);
}
public sealed record BackgroundExecutionGroup(string Id, int MaximumConcurrency);

/// <summary>任务名称是稳定业务标识；禁止将实现类型或委托序列化到数据库。</summary>
public sealed record BackgroundJobDescriptor(string JobId, string Name, string DefaultCron,
    string TimeZoneId, bool EnabledByDefault, bool RunOnStartup = false,bool ManualOnly=false)
{
    public bool Diagnostic{get;init;}
    /// <summary>仅影响无回报提示，不用于判定超时或终止执行。</summary>
    public int? QuietAfterSeconds { get; init; }
    /// <summary>普通插件任务可等待管理员创建计划；既有任务仍按原规则注册。</summary>
    public bool RequiresPlanCreation { get; init; }
    public bool SupportsVpn { get; init; }
}

/// <summary>可预期的数据源结果使用分类返回，服务据此执行退避。</summary>
public sealed record BackgroundJobResult(string Status, string? Checkpoint = null, TimeSpan? RetryAfter = null)
{
    /// <summary>执行摘要上限。Worker 对超长摘要截断并以 <see cref="TruncationMarker"/> 结尾，结果状态保持不变。</summary>
    public const int MaximumCheckpointLength = 1024;
    public const string TruncationMarker = "…（摘要已截断）";

    public static BackgroundJobResult Success(string? checkpoint = null) => new("Succeeded", checkpoint);

    /// <summary>保留摘要开头并追加截断标记，结果不超过 <see cref="MaximumCheckpointLength"/>，且不拆开代理对。</summary>
    public static string TruncateCheckpoint(string checkpoint)
    {
        if (checkpoint.Length <= MaximumCheckpointLength) return checkpoint;
        var keep = MaximumCheckpointLength - TruncationMarker.Length;
        if (char.IsHighSurrogate(checkpoint[keep - 1])) keep--;
        return string.Concat(checkpoint.AsSpan(0, keep), TruncationMarker);
    }
}

/// <summary>服务和管理端共用的只读计划快照，修订号用于并发编辑检测。</summary>
public sealed record TaskDefinition(string PluginId, string JobId, string Name, string Cron,
    string TimeZoneId, bool Enabled, long Revision, bool NeedsReconcile,
    DateTimeOffset? NotBefore = null, int Failures = 0)
{
    public DateTimeOffset? LastStartedAt { get; init; }
    public string? LastResult { get; init; }
    public string? PlanState { get; init; }
    public DateTimeOffset? NextScheduledAt { get; init; }
    public bool SupportsVpn { get; init; }
    public string? VpnNode { get; init; }
}

/// <summary>历史只包含结果分类。时间均带北京时间 +08:00；Utc 字段名仅保留现有协议键名。</summary>
public sealed record ExecutionRecord(string ExecutionId, string PluginId, string JobId,
    DateTimeOffset ScheduledUtc, DateTimeOffset StartedUtc, DateTimeOffset? EndedUtc,
    string Result, string? Checkpoint, int Attempt, IReadOnlyList<ExecutionProgressEvent>? Progress=null)
{
    // 实时采样没有持久序号，仅在运行中的单条详情返回。
    public DateTimeOffset? LiveAt { get; init; }
    public WorkProgress? LiveWork { get; init; }
    public static ExecutionRecord FromDataCleanupTask(CRS.Maintenance.DataCleanupTask task)
    {
        var result = task.State switch
        {
            "Completed" => "Succeeded",
            "Interrupted" => "Interrupted",
            "Unavailable" => "Failed",
            _ => throw new ArgumentException("清理任务尚未结束。", nameof(task))
        };
        var origin = task.Origin == "Automatic" ? "自动清理" : "手动清理";
        var deleted = task.CountsComplete
            ? $"已清理 {task.DeletedFiles:N0} 个文件 / {task.DeletedBytes:N0} 字节。"
            : "删除数量未完整记录。";
        var message = task.Message[..Math.Min(300, task.Message.Length)];
        return new("cleanup:" + task.Id.ToString("N"), CRS.Maintenance.DataCleanupTask.ServiceId, CRS.Maintenance.DataCleanupTask.JobId,
            task.SubmittedAt, task.SubmittedAt, task.FinishedAt, result, $"{origin}。{deleted} {message}", 1);
    }
}

/// <summary>仅传递白名单阶段及公开标量，不记录URL参数、响应正文或异常消息。</summary>
public sealed record BackgroundProgress(string Stage,DateOnly? Date=null,string? Market=null,int Received=0,int Added=0,int Duplicates=0,int Pending=0,int? HttpStatus=null,DateTimeOffset? Until=null)
{
    // 保留既有构造与解构签名；旧插件可继续使用原契约，缺少的新计数表示未记录。
    public int? Reused {get;init;}
    public int? Closed {get;init;}
    public int? Empty {get;init;}
    public int? Deferred {get;init;}
    public int? Issues {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorkProgress? Work {get;init;}
}
// 仅发送固定阶段和数量。未知总量不得填零或推算百分比。
public enum WorkPhase { Claim=1, Index, Download, Parse, Verify, Save, Saved, WaitForStorage,
    Securities, Valuations, Bars, Actions, Statements, Indicators, Screening,
    Timeline, OriginalPages, HistoryPages, Portfolio, StockDirectory }
public sealed record WorkProgress(WorkPhase Phase, int Processed, int? Total, int? Failed)
{
    public void Validate()
    {
        if (!Enum.IsDefined(Phase) || Processed < 0 || Total < Processed || Failed < 0 || Failed > Processed)
            throw new ArgumentException("任务进度计数无效。");
    }
}
public sealed record ExecutionProgressEvent(long Sequence,DateTimeOffset Utc,BackgroundProgress Detail);
/// <summary>可选进度端口；宿主为每次执行创建回调并立即持久化，旧插件仍按原接口运行。</summary>
public interface IProgressBackgroundSession
{
    Task<BackgroundJobResult> ExecuteWithProgressAsync(string jobId,string? payload,Func<BackgroundProgress,Task> report,CancellationToken token,Guid? commandId=null);
}

/// <summary>持久命令与某次执行分离；重试请求沿用原标识，不能重新创建业务工作。</summary>
public sealed record CommandReceipt(Guid RequestId, string State, string Code, string? ExecutionId);

/// <summary>插件故障按实例暴露，不以整个服务重启掩盖单个插件加载失败。</summary>
public sealed record BackgroundPluginStatus(string PluginId, string State, string? ErrorCode = null);

/// <summary>需要存储的可信插件由宿主注入私有目录和派生密钥，不传入税务认证或宿主根容器。</summary>
public interface IContextualBackgroundPluginEntry : IBackgroundPluginEntry
{
    IBackgroundPluginSession CreateSession(IBackgroundHostContext context);
}
public interface IBackgroundHostContext
{
    string PluginId { get; }
    string DataDirectory { get; }
    byte[] OpenDataKey();
}
/// <summary>写参数由服务持久命令恢复；普通定时执行使用空参数。</summary>
public interface IParameterizedBackgroundSession
{
    Task<BackgroundJobResult> ExecuteAsync(string jobId,string? payload,CancellationToken token,Guid? commandId=null);
}
/// <summary>只读业务查询返回有界 JSON，不接受文件路径或执行任意方法。</summary>
public interface IBackgroundQuerySession
{
    Task<string> QueryAsync(string payload,CancellationToken token);
}

/// <summary>私有研究资料经管理员管道访问，业务输入由插件自行持久化。</summary>
public interface IRoutedPrivateReadSession
{
    Task<string> ReadViaJobRouteAsync(string jobId,string payload,System.Net.IWebProxy? proxy,CancellationToken token);
}

public interface IBackgroundPrivateDataSession
{
    Task<string> AccessPrivateDataAsync(string payload, CancellationToken token);
}
/// <summary>可选的有限查询操作名称；不输出参数、证券代码、URL或任意异常消息。</summary>
public interface IBackgroundQueryDiagnosticsSession
{
    string QueryOperation(string payload);
}
