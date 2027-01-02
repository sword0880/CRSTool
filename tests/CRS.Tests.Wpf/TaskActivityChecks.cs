using CRS.DesktopClient.ViewModels;
using CRS.Worker.Ipc;
using CRS.Maintenance;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using CRS.DesktopClient.Views.Pages;
internal static class TaskActivityChecks
{
    public static async Task RunAsync()
    {
        var now=DateTimeOffset.UtcNow;
        var slow=new TaskActivityItem(new("plugin","job","任务","Running","Executing",StartedAt:now.AddMinutes(-6))
        {
            LastProgressAt=now.AddMinutes(-4), RunnerContactAt=now,
            LatestProgress=new("RequestStarted"){Work=new(CRS.Worker.Abstractions.WorkPhase.Download,2,10,1)}
        }) {ObservedAt=now};
        Check(slow.ReasonText.Contains("下载") && slow.ReasonText.Contains("2/10") &&
            slow.TimeSummary.Contains("00:06:00") && slow.TimeSummary.Contains("4 分钟无新回报") && slow.TimeSummary.Contains("插件通信"),
            "宿主采样和业务进度分开，长时间下载不虚报成功");
        var waiting=slow with {Row=slow.Row with {Reason="Cooldown"}};
        Check(waiting.ReasonText.Contains("冷却") && !waiting.ReasonText.Contains("下载"),"等待原因优先于上次下载进度");
        var limit = new DateTimeOffset(2027, 1, 2, 16, 5, 0, TimeSpan.Zero);
        foreach (var reason in new[] { "Cooldown", "RateWait" })
        {
            var wait = waiting with { Row = waiting.Row with {Reason=reason,NotBefore=limit}, ObservedAt=limit.AddMinutes(-1) };
            Check(wait.ReasonText.Contains("01-03 00:05:00") && wait.EarliestText=="2027-01-03 00:05:00" &&
                  !wait.ReasonText.Contains("待确认") && (wait with {ObservedAt=limit}).ReasonText.Contains("后续进度待确认"),
                  reason+" 跨日按北京时间展示，到期未收到新阶段不能假定已恢复");
        }
        string Legacy(CRS.Worker.Abstractions.BackgroundProgress progress)=>
            (slow with {Row=slow.Row with {LatestProgress=progress}}).ReasonText;
        Check(Legacy(new("ReportIndexCommitted",Added:3))=="报告目录已提交 · 3 页","目录页数不能当作新增持仓");
        Check(Legacy(new("DayCommitted"))=="数据已提交","旧插件未传计数不推断零值");
        Check(Legacy(new("MarketDayCompleted",Received:18){Reused=2,Deferred=3,Issues=1})==
            "单日处理完成 · 收到 18 · 复用 2 · 推迟 3 · 问题 1","单日阶段独立展示真实计数");
        var control=new Control();using var stop=new CancellationTokenSource();
        var pipe="CRS.TaskActivity."+Guid.NewGuid().ToString("N");
        var server=new BackgroundPipeServer(control,pipe).RunAsync(stop.Token);
        try
        {
            var gateway=new CleanupTaskModelChecks.Gateway();var cleanup=new DataCleanupViewModel(gateway);
            var model=new BackgroundServiceViewModel(stop.Token,new(pipe),cleanup);
            await model.RefreshTaskActivityAsync();
            Check(model.RunningTasks.Count==1&&model.WaitingTasks.Count==1&&model.PendingTasks.Count==1,"完整收齐三个状态的多页结果");
            Check(model.PendingTasks[0].ReasonText.Contains("重试")&&model.PendingTasks[0].EarliestText.Contains("2026-10-21"),"等待原因和北京时间可读");
            control.Fail=true;await model.RefreshTaskActivityAsync();
            Check(model.RunningTasks.Count==1&&model.ActivityStatus.Contains("上次快照"),"连接错误保留旧快照并明确标记未更新");
            control.Fail=false;control.Empty=true;await model.RefreshTaskActivityAsync();
            Check(model.RunningTasks.Count==0&&model.WaitingTasks.Count==0&&model.PendingTasks.Count==0,"空结果清除所有旧任务");
            control.Unsupported=true;await model.RefreshTaskActivityAsync();
            Check(model.ActivityStatus.Contains("尚不支持"),"旧后台不被当作全部空闲");
            control.Unsupported=false;control.Empty=false;
            await cleanup.SubmitTaskCommand.ExecuteAsync(null);await model.RefreshTaskActivityAsync();
            Check(model.WaitingTasks.Count==2&&model.WaitingTasks.Single(x=>x.Row.JobId=="data-cleanup").Row.RequestId==cleanup.CurrentTask?.Id,
                "后台清理Queued出现在排队列表，与插件任务合并且保留原任务编号");
            var queued=gateway.Overview.Current!;
            gateway.Overview=gateway.Overview with{Current=queued with{State="Scanning",Progress=new("VerifyingBackups","private/path",859,119382731,VerifiedBytes:4096)}};
            await model.RefreshTaskActivityAsync();
            var cleaning=model.RunningTasks.Single(x=>x.Row.JobId=="data-cleanup");
            Check(model.RunningTasks.Count==2&&model.WaitingTasks.Count==1&&model.ActivityStatus.Contains("执行中 2"),"扫描清理计入执行中，插件分页的数量校验仍然通过");
            Check(cleaning.ReasonText.Contains("核验")&&cleaning.ReasonText.Contains("859")&&!cleaning.ReasonText.Contains("private/path")&&cleaning.ActivityTime==queued.SubmittedAt,
                "显示实际扫描和校验量及提交时间，不把扫描量当成删除量或展示后台路径");
            gateway.FailRead=true;await model.RefreshTaskActivityAsync();
            Check(model.ActivityStatus.Contains("清理状态未确认")&&model.RunningTasks.Single(x=>x.Row.JobId=="data-cleanup").ReasonText.StartsWith("上次状态"),
                "清理查询失败标记旧快照，不因插件查询成功冒充最新清理状态");
            gateway.FailRead=false;gateway.Overview=gateway.Overview with{Current=queued with{State="Running",Progress=new("Deleting",null),DeletedFiles=5,DeletedBytes=1024}};
            await model.RefreshTaskActivityAsync();
            Check(model.RunningTasks.Single(x=>x.Row.JobId=="data-cleanup").ReasonText.Contains("已清理 5"),"执行阶段展示真实已删除数量");
            await model.RefreshTaskActivityAsync();Check(model.RunningTasks.Count(x=>x.Row.JobId=="data-cleanup")==1,"连续刷新不重复累加清理任务");
            control.Fail=true;
            gateway.Complete();await model.RefreshTaskActivityAsync();
            Check(model.RunningTasks.All(x=>x.Row.JobId!="data-cleanup")&&model.ActivityStatus.Contains("上次快照"),
                "插件分页失败时已结束的清理任务仍可独立移出列表");
            control.Fail=false;
            await model.RefreshTaskActivityAsync();
            Check(model.RunningTasks.Count==1&&model.WaitingTasks.Count==1&&cleanup.HasTaskNotification,"清理结束后退出当前任务列表，完成通知保留且插件任务不受影响");
        }
        finally{stop.Cancel();try{await server;}catch(OperationCanceledException){}}
    }
    private static void Check(bool ok,string text){if(!ok)throw new Exception(text);Console.WriteLine("PASS 当前任务页面："+text);}
    internal static async Task WindowAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        using var stop=new CancellationTokenSource();
        var pipe="CRS.ActivityWindow."+Guid.NewGuid().ToString("N");
        var control=new Control { WindowSample=true };
        var server=new BackgroundPipeServer(control,pipe).RunAsync(stop.Token);
        var model=new BackgroundServiceViewModel(stop.Token,new(pipe));
        var page=new BackgroundServicePage(model);
        var window=new Window {Width=1040,Height=700,Content=page,ShowActivated=false,ShowInTaskbar=false,Opacity=0};
        var refresh=(Button)page.FindName("RefreshActivityButton");
        var summary=(TextBlock)page.FindName("ActivitySummary");
        var grid=(DataGrid)page.FindName("RunningTasksGrid");
        async Task Wait(Func<bool> done)
        {
            var end=Environment.TickCount64+7000;
            while(!done() && Environment.TickCount64<end) await Task.Delay(25);
            window.UpdateLayout();
            if(!done()) throw new Exception("当前任务实窗等待超时 "+model.ActivityStatus);
        }
        try
        {
            window.Show();
            await Wait(()=>model.PendingTasks.Count==1 && summary.Text.Contains("2027-01-03 00:00:00"));
            var peer=UIElementAutomationPeer.CreatePeerForElement(refresh)!;
            var invoke=(IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!;
            Check(peer.GetName()=="刷新当前任务" && Equals(refresh.ToolTip,"刷新当前任务") && refresh.IsTabStop &&
                refresh.Focusable && refresh.IsEnabled && refresh.Command==model.RefreshTaskActivityCommand &&
                refresh.Content is Wpf.Ui.Controls.SymbolIcon {Symbol:Wpf.Ui.Controls.SymbolRegular.ArrowClockwise20} &&
                refresh.ActualWidth>=32 && refresh.ActualHeight>=32 && ToolTipService.GetShowOnDisabled(refresh),
                "刷新图标、可访问名称、命令与命中区域");
            foreach(var width in new[]{1040,1280})
            {
                window.Width=width;
                window.Height=width==1040?700:800;
                window.UpdateLayout();
                var stage=(TextBlock)grid.Columns[1].GetCellContent(grid.Items[0]);
                var timing=(TextBlock)grid.Columns[2].GetCellContent(grid.Items[0]);
                Check(stage.Text.Contains("来源冷却至 01-03 00:05:00") && !stage.Text.Contains("下载") &&
                    timing.Text.Contains("阶段回报 23:56:00") && timing.Text.Contains("插件通信 00:00:00") &&
                    timing.Text.Contains("业务阶段 4 分钟无新回报") && grid.FrozenColumnCount==1 && grid.EnableRowVirtualization &&
                    summary.TranslatePoint(new Point(summary.ActualWidth,0),window).X<=refresh.TranslatePoint(new Point(),window).X,
                    $"{width} DIP 跨日冷却、阶段停滞与通信分列，摘要不遮挡刷新");
                WorkspaceWindowChecks.Capture(window,Path.Combine(directory,$"tasks-{width}.png"));
            }
            control.Hold=new(TaskCreationOptions.RunContinuationsAsynchronously);
            control.Fail=true;
            invoke.Invoke();
            await Wait(()=>!refresh.IsEnabled && Equals(refresh.ToolTip,"正在刷新当前任务，请稍候"));
            control.Hold.SetResult();
            await Wait(()=>refresh.IsEnabled && summary.Text.Contains("上次快照"));
            Check(model.RunningTasks.Count==1 && peer.GetName()=="刷新当前任务","刷新失败保留快照与重试入口");
            control.Fail=false;
            control.Empty=true;
            invoke.Invoke();
            await Wait(()=>refresh.IsEnabled && model.RunningTasks.Count==0 && summary.Text.Contains("执行中 0"));
            Check(Equals(refresh.ToolTip,"刷新当前任务"),"通过同一入口恢复，清除旧任务");
        }
        finally
        {
            control.Hold?.TrySetResult();
            window.Close();
            stop.Cancel();
            try{await server;}catch(OperationCanceledException){}
        }
    }

    private sealed class Control:IBackgroundControl
    {
        public volatile bool Fail,Empty,Unsupported,WindowSample;
        public volatile TaskCompletionSource? Hold;
        private readonly DateTimeOffset observed=new(2026,10,21,22,0,0,TimeSpan.FromHours(8));
        public async Task<BackgroundResponse> HandleAsync(BackgroundRequest request,BackgroundCaller caller,CancellationToken token)
        {
            if(Hold is { } held) await held.Task.WaitAsync(token);
            if(Unsupported)return new(WorkerProtocol.Version,request.RequestId,"UnknownCommand");
            if(Fail)return new(WorkerProtocol.Version,request.RequestId,"Unavailable");
            var rows=new BackgroundTaskActivityRow[]{new("plugin","one","任务一","Running","Executing",StartedAt:observed),
                new("plugin","two","任务二","Waiting","PluginBusy",QueuePosition:1),
                new("plugin","three","任务三","Pending","RetryDeferred",NotBefore:observed.AddMinutes(5))};
            var stamp=observed;
            if(WindowSample)
            {
                stamp=new DateTimeOffset(2027,1,2,16,0,0,TimeSpan.Zero);
                rows[0]=new("plugin","one","年报核验（合成）","Running","Cooldown",StartedAt:stamp.AddMinutes(-6),NotBefore:stamp.AddMinutes(5))
                {
                    LastProgressAt=stamp.AddMinutes(-4), RunnerContactAt=stamp, LatestProgress=new("RequestStarted")
                };
                rows[2]=rows[2] with {NotBefore=stamp.AddMinutes(5)};
            }
            var offset=request.Cursor is null?0:int.Parse(request.Cursor);
            return new(WorkerProtocol.Version,request.RequestId,"Ok",NextCursor:Empty||offset==2?null:(offset+1).ToString(),
                TaskActivity:new(stamp,Empty?[]:[rows[offset]],Empty?0:1,Empty?0:1,Empty?0:1));
        }
    }
}
