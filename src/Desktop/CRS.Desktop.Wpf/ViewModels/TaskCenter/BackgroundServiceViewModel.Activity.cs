// 后台当前任务的分页展示，完整核对同一快照和状态数量后更新列表，读取失败时明确保留上次快照。
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Worker.Ipc;
using CRS.Timing;
using CRS.Worker.Abstractions;
using CRS.DesktopClient.Services;
namespace CRS.DesktopClient.ViewModels;

public partial class BackgroundServiceViewModel
{
    public ObservableCollection<TaskActivityItem> RunningTasks {get;}=[];
    public ObservableCollection<TaskActivityItem> WaitingTasks {get;}=[];
    public ObservableCollection<TaskActivityItem> PendingTasks {get;}=[];
    [ObservableProperty] private string activityStatus="尚未查询当前任务。";
    private bool activityRefreshing;
    // 先校验整份分页的观察时点与状态数量，再替换列表；读取失败保留并标明旧快照。
    [RelayCommand]
    public async Task RefreshTaskActivityAsync()
    {
        if(activityRefreshing||lifetime.IsCancellationRequested)return;
        activityRefreshing=true;
        try
        {
            if(cleanup?.TasksAvailable==true)
            {
                await cleanup.RefreshTasksAsync(lifetime);
                UpdateCleanupRow();
            }
            var snapshot=await WorkerTaskActivityReader.ReadAsync(client,lifetime);
            if(snapshot is null)
            {RunningTasks.Clear();WaitingTasks.Clear();PendingTasks.Clear();UpdateCleanupRow();ActivityStatus="后台尚不支持当前任务明细，请更新配套 Worker；不能根据数量推断具体任务。";return;}
            var rows=snapshot.Rows;
            Replace(RunningTasks,"Running");Replace(WaitingTasks,"Waiting");Replace(PendingTasks,"Pending");
            UpdateCleanupRow();
            ActivityStatus=$"执行中 {RunningTasks.Count} · 排队中 {WaitingTasks.Count} · 待执行请求 {PendingTasks.Count} · 宿主采样 {BeijingClock.Normalize(snapshot.ObservedAt):yyyy-MM-dd HH:mm:ss}（北京时间）";
            if(cleanup?.TasksAvailable==true&&!cleanup.TaskStatusKnown)ActivityStatus+=" · 清理状态未确认，清理任务如有显示则为上次快照。";
            void Replace(ObservableCollection<TaskActivityItem> target,string state)
            {target.Clear();foreach(var row in rows.Where(x=>x.State==state))target.Add(new(row) { ObservedAt=snapshot.ObservedAt });}
        }
        catch(OperationCanceledException) when(lifetime.IsCancellationRequested){}
        catch(Exception){ActivityStatus="当前任务未能更新；如有列表，内容为上次快照，请检查后台连接后刷新。";}
        finally{activityRefreshing=false;}
    }
    private void UpdateCleanupRow()
    {
        foreach(var rows in new[]{WaitingTasks,RunningTasks})
        {
            var prior=rows.FirstOrDefault(x=>x.Row.PluginId==CRS.Maintenance.DataCleanupTask.ServiceId&&x.Row.JobId==CRS.Maintenance.DataCleanupTask.JobId);
            if(prior is not null)rows.Remove(prior);
        }
        if(CleanupTaskPresentation.Active(cleanup?.CurrentTask))
        {
            var item=CleanupTaskPresentation.Activity(cleanup!.CurrentTask!,cleanup.TaskStatusKnown);
            (item.Row.State=="Waiting"?WaitingTasks:RunningTasks).Add(item);
        }
    }
}
public sealed record TaskActivityItem(BackgroundTaskActivityRow Row,string? ProgressText=null,DateTimeOffset? SubmittedAt=null)
{
    public DateTimeOffset? ActivityTime=>SubmittedAt??Row.StartedAt;
    public DateTimeOffset? ObservedAt { get; init; }
    public string TimeSummary
    {
        get
        {
            if (ObservedAt is not { } now || Row.StartedAt is not { } started) return "—";
            var elapsed = now - started;
            var duration = $"{Math.Max(0,(long)elapsed.TotalHours):00}:{Math.Max(0,elapsed.Minutes):00}:{Math.Max(0,elapsed.Seconds):00}";
            var last = Row.LastProgressAt;
            var label = last is null ? "暂无阶段回报" : $"阶段回报 {BeijingClock.Normalize(last.Value):HH:mm:ss}";
            var quiet = now - (last ?? started);
            var threshold=Math.Clamp(Row.QuietAfterSeconds ?? 180,60,86400);
            var contact=Row.RunnerContactAt is { } at ? $" · 插件通信 {BeijingClock.Normalize(at):HH:mm:ss}" : "";
            return $"{duration} · {label}" + contact +
                (quiet >= TimeSpan.FromSeconds(threshold) ? $" · 业务阶段 {(int)quiet.TotalMinutes} 分钟无新回报" : "");
        }
    }
    internal static string WorkText(WorkProgress work)
    {
        var stage=work.Phase switch
        {
            WorkPhase.Claim=>"领取任务", WorkPhase.Index=>"读取公告目录", WorkPhase.Download=>"下载与校验原件",
            WorkPhase.Parse=>"解析原件", WorkPhase.Verify=>"业务核对", WorkPhase.Save=>"保存结果",
            WorkPhase.Securities=>"证券目录", WorkPhase.Valuations=>"估值", WorkPhase.Bars=>"日线导入",
            WorkPhase.Actions=>"分红送配", WorkPhase.Statements=>"年报数据", WorkPhase.Indicators=>"财务指标",
            WorkPhase.Screening=>"执行筛选", WorkPhase.Timeline=>"最近动态", WorkPhase.OriginalPages=>"动态正文",
            WorkPhase.HistoryPages=>"历史回填", WorkPhase.Portfolio=>"组合同步", WorkPhase.StockDirectory=>"股票目录",
            WorkPhase.Saved=>"已保存", WorkPhase.WaitForStorage=>"等待存储锁", _=>"阶段待确认"
        };
        var count=work.Total is { } total ? $"{work.Processed}/{total}" : work.Processed.ToString();
        if (work.Failed is null && work.Total is null && work.Processed == 0) return stage;
        return $"{stage} · 本轮已处理 {count}" + (work.Failed is int failed ? $" · 失败 {failed}" : "");
    }
    public string ReasonText=>ProgressText??(Row.Reason switch
    {
        "Executing"=>ExecutionText(Row.LatestProgress), "Cooldown"=>SourceWait("来源冷却"), "RateWait"=>SourceWait("等待来源访问额度"),
        "PluginBusy"=>"等待同插件前序任务结束", "AwaitingCapacity"=>"等待可用执行名额", "RetryDeferred"=>"已尝试执行，等待重试时间",
        "AwaitingDispatch"=>"已受理，等待调度", "Maintenance"=>"后台维护中", "ServiceFault"=>"后台故障，需修复后恢复",
        "RestartRequired"=>"插件异常，等待后台重启", "JobUnavailable"=>"插件或任务不可用", _=>"状态待确认"
    });
    // 在进展列补充等待时间，窄窗无需横向滚动就能区分正常等待与到期后尚无新回报。
    private string SourceWait(string reason)
    {
        if (Row.NotBefore is not { } until) return $"执行中，{reason}";
        var time = BeijingClock.Normalize(until);
        return ObservedAt >= until
            ? $"{reason} · 已到等待时间 {time:MM-dd HH:mm:ss}（北京），后续进度待确认"
            : $"{reason}至 {time:MM-dd HH:mm:ss}（北京）";
    }

    private static string ExecutionText(BackgroundProgress? progress)
    {
        if (progress?.Work is { } work) return WorkText(work);
        var stage = CurrentStage(progress?.Stage);
        // 旧插件的字段默认值为 0。只展示有证据的本阶段计数，不推断总量或百分比。
        if (progress is { Stage: "ReportIndexCommitted", Added: > 0 })
            return $"报告目录已提交 · {progress.Added} 页";
        if (progress is not { Stage: "DayCommitted" or "MarketDayCompleted" or "MarketRangeCompleted" })
            return stage;
        var parts = new List<string> { stage };
        void Add(string label, int? value)
        {
            if (value > 0) parts.Add($"{label} {value}");
        }
        Add("收到", progress.Received);
        Add("新增", progress.Added);
        Add("重复", progress.Duplicates);
        Add("待处理", progress.Pending);
        Add("复用", progress.Reused);
        Add("推迟", progress.Deferred);
        Add("问题", progress.Issues);
        return string.Join(" · ", parts);
    }

    private static string CurrentStage(string? stage) => stage switch
    {
        "RangeStarted"=>"开始区间采集", "DayStarted"=>"开始日期查询", "SourceStarted"=>"读取来源",
        "RequestStarted"=>"等待网络响应", "ResponseReceived"=>"收到响应", "SourceParsed"=>"来源解析完成",
        "RequestFailed" or "SourceFailed"=>"来源请求失败", "RequestTimedOut"=>"来源请求超时",
        "DayCommitted" or "ReportIndexCommitted"=>"数据已提交", "ReportIndexPage"=>"读取报告目录",
        "MarketDayCompleted"=>"单日处理完成", "RangeCompleted" or "MarketRangeCompleted"=>"区间处理完成",
        _=>"正在执行"
    };
    public string EarliestText=>Row.NotBefore is { } at ? BeijingClock.Normalize(at).ToString("yyyy-MM-dd HH:mm:ss") : "就绪后尽快执行";
}
