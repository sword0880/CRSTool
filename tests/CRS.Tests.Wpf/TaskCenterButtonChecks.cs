using CRS.DesktopClient.ViewModels;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;

internal static class TaskCenterButtonChecks
{
    public static async Task RunAsync()
    {
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var control=new Control();var pipe="CRS.TaskButtons."+Guid.NewGuid().ToString("N");
        var server=new BackgroundPipeServer(control,pipe).RunAsync(stop.Token);
        try
        {
            foreach (int total in new[]{0,49,50,51,101})
            foreach (bool legacy in new[]{false,true})
            {
                // 每个模拟 Worker 独立计量请求，避免十组场景共用同一个十秒限流窗口。
                using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var fixture=new Control();
                var testPipe="CRS.PlanPages."+Guid.NewGuid().ToString("N");
                var testServer=new BackgroundPipeServer(fixture,testPipe).RunAsync(lifetime.Token);
                try
                {
                    fixture.Total=total;
                    fixture.Legacy=legacy;
                    fixture.Sizes.Clear();
                    var list=new BackgroundServiceViewModel(stop.Token,new(testPipe));
                    await list.RefreshCommand.ExecuteAsync(null);
                    var ids=new List<string>();
                    int page=0;
                    do
                    {
                        if(page++>0) await list.MoreJobsCommand.ExecuteAsync(null);
                        var visible=list.VisiblePlans;
                        if(page>4 || visible.Count!=Math.Min(50,total+1-ids.Count) ||
                            visible.Count(x=>x.IsMaintenance)!=(page==1?1:0))
                            throw new Exception($"计划分页数量错误 {total} {page} {list.Status}");
                        ids.AddRange(visible.Select(x=>x.JobId));
                        if(visible.Any(x=>!x.IsMaintenance) && (list.SelectedPlan==null || !visible.Contains(list.SelectedPlan)
                            || !list.PauseCommand.CanExecute(null) || !list.ResumeCommand.CanExecute(null) || !list.RunNowCommand.CanExecute(null)))
                            throw new Exception("翻页后选中行与操作命令不一致");
                    } while(list.HasMoreJobs);
                    Check(ids.Skip(1).SequenceEqual(Enumerable.Range(0,total).Select(i=>$"job{i}")) &&
                        fixture.Sizes.First()==50 && fixture.Sizes.Skip(1).All(n=>n==(legacy?10:50)) &&
                        list.PlanPageText.Contains("兼容模式")==legacy,$"计划 {total} 项，旧版={legacy}，无重复或遗漏");
                    if(list.HasPreviousPlans) list.PreviousPlansCommand.Execute(null);
                    await list.RefreshCommand.ExecuteAsync(null);
                    Check(!list.HasPreviousPlans && list.VisiblePlans[0].IsMaintenance,"刷新返回首页并保留维护入口");
                }
                finally
                {
                    lifetime.Cancel();
                    try { await testServer; } catch(OperationCanceledException) { }
                }
            }
            var disabled=new TaskDefinition("crs.equity-research","verify-filings","核验","0 0 0 * * ?","China Standard Time",false,1,false){PlanState="Disabled"};
            Check(new ServicePlanItem(disabled).ScheduleHint.Contains("初始修订") &&
                new ServicePlanItem(disabled with { Revision=2 }).ScheduleHint.Contains("定时执行已关闭") &&
                new ServicePlanItem(disabled with { Revision=0 }).ScheduleHint.Contains("尚未创建") &&
                new ServicePlanItem(disabled with { PlanState="Unavailable" }).ScheduleHint.Contains("插件"),
                "调度说明区分初始禁用、修订后关闭、未创建、插件不可用");
            var cleanupGateway=new CleanupTaskModelChecks.Gateway();var cleanup=new DataCleanupViewModel(cleanupGateway);
            var model=new BackgroundServiceViewModel(stop.Token,new(pipe),cleanup);
            await model.RefreshCommand.ExecuteAsync(null);
            await model.FilterHistoryCommand.ExecuteAsync(null);
            Check(model.History.Count==2&&model.HasMoreJobs&&!model.HasUnconfirmedRequest,"分页有下一页才提供入口，正常连接无确认提示");
            await model.MoreJobsCommand.ExecuteAsync(null);
            Check(model.History.Count==2&&model.Jobs.Count==2&&!model.HasMoreJobs,"读完下一页后隐藏入口且不漏数据");
            model.HistoryPlugin="plugin";
            Check(model.HistoryJobs.ToHashSet().SetEquals(new[] {"","one","two"}),"加载更多计划会补全同一插件的任务筛选");
            Check(model.PlanRows.Count==3&&model.PlanRows.Count(x=>x.IsMaintenance)==1,"加载更多计划时维护任务作为同表一行且不重复");
            model.SelectedPlan=model.PlanRows.Single(x=>x.IsMaintenance);
            Check(model.Selected is null&&!model.PauseCommand.CanExecute(null)&&!model.ResumeCommand.CanExecute(null),"选择维护行不误操作原先选中的插件任务");
            await model.RunNowCommand.ExecuteAsync(null);
            Check(cleanupGateway.Created==1&&control.Mutations.Count==0,"维护行立即执行走同一清理入口，不向插件发送错误命令");
            model.Selected=model.Jobs[0];
            Check(model.SelectedPlan?.Job==model.Jobs[0],"重新选择插件计划时行与编辑对象一致");
            await model.RunNowCommand.ExecuteAsync(null);
            Check(model.HasUnconfirmedRequest && model.ManualRunStatus.Contains("未确认"),"后台已受理但连接断开时显示重新确认入口");
            await model.PauseCommand.ExecuteAsync(null);
            Check(control.Mutations.Count==1,"未确认时阻止创建其它操作");
            await model.ConfirmPendingCommand.ExecuteAsync(null);
            Check(!model.HasUnconfirmedRequest&&control.Mutations.Count==2&&control.Mutations[0]==control.Mutations[1],"重新确认沿用原编号和原参数，确认后隐藏入口");
            Check(model.ManualRunStatus.Contains("等待开始"),"受理后直接显示排队回执");
            await model.RunNowCommand.ExecuteAsync(null);
            Check(control.Mutations.Count==2&&model.ManualRunStatus.Contains("正在执行"),"再次点击同一任务会刷新原请求进度");
            await model.RefreshManualRunAsync();
            Check(model.ManualRunStatus.Contains("执行被拒绝") && model.ManualRunStatus.Contains("配置 RSS"),"直接显示这次执行的配置拒绝原因");
            await model.RunNowCommand.ExecuteAsync(null);
            Check(model.ManualRunStatus.Contains("管理员权限") && !model.HasUnconfirmedRequest,"权限拒绝立即反馈且允许重试");
        }
        finally{stop.Cancel();try{await server;}catch(OperationCanceledException){}}
    }
    private static void Check(bool ok,string name)
    {if(!ok)throw new Exception(name);Console.WriteLine("PASS 任务中心按钮："+name);}
    private sealed class Control:IBackgroundControl
    {
        public int? Total;
        public bool Legacy;
        public List<int> Sizes=[];
        public List<BackgroundRequest> Mutations=[];
        private readonly DateTimeOffset now=CRS.Timing.BeijingClock.Now;
        private int commandReads;
        public Task<BackgroundResponse> HandleAsync(BackgroundRequest request,BackgroundCaller caller,CancellationToken token)
        {
            if(request.Command=="GetJobs" && Total is int total)
            {
                Sizes.Add(request.PageSize);
                if(Legacy && request.PageSize>10)
                    return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version,request.RequestId,"InvalidRequest"));
                int start=int.Parse(request.Cursor??"0");
                var rows=Enumerable.Range(start,Math.Min(total-start,request.PageSize))
                    .Select(i=>new TaskDefinition("plugin",$"job{i}",new string('任',80),"0 * * * * ?","China Standard Time",true,1,false)
                        {PlanState="Waiting"}).ToArray();
                return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version,request.RequestId,"Ok",Jobs:rows,
                    NextCursor:start+rows.Length<total?(start+rows.Length).ToString():null));
            }
            BackgroundResponse response;
            if(request.Command is "RunNow" or "Pause")
            {
                Mutations.Add(request);
                if(Mutations.Count==1)throw new System.IO.IOException("模拟受理后的连接中断");
                response=Mutations.Count==2
                    ? new(WorkerProtocol.Version,request.RequestId,"Accepted",Receipt:new(request.RequestId,"Pending","Accepted",null))
                    : new(WorkerProtocol.Version,request.RequestId,"Forbidden");
            }
            else response=request.Command switch
            {
                "GetHealth"=>new(WorkerProtocol.Version,request.RequestId,"Ok",Health:new("Running",now,now,1)),
                "GetJobs"=>new(WorkerProtocol.Version,request.RequestId,"Ok",Jobs:[new("plugin",request.Cursor is null?"one":"two","任务","0 * * * * ?","China Standard Time",true,1,false){PlanState="Waiting"}],NextCursor:request.Cursor is null?"plans-2":null),
                "GetTaskActivity"=>new(WorkerProtocol.Version,request.RequestId,"Ok",TaskActivity:new(now,[],0,0,0)),
                "GetCommand" when request.RelatedRequestId == Mutations[0].RequestId => new(WorkerProtocol.Version,request.RequestId,"Ok",
                    Receipt: ++commandReads==1 ? new(Mutations[0].RequestId,"Running","Accepted","sample") : new(Mutations[0].RequestId,"Completed","Rejected","sample")),
                "GetExecution" when request.ExecutionId=="sample" => new(WorkerProtocol.Version,request.RequestId,"Ok",
                    Execution:new("sample","plugin","one",now,now,now,"Rejected","请在「观察名单」中配置 RSS 地址。",1)),
                CRS.Maintenance.DataCleanupTask.HistoryCommand or "GetDataCleanupTasks"=>new(WorkerProtocol.Version,request.RequestId,"UnknownCommand"),
                "GetHistoryByDate"=>new(WorkerProtocol.Version,request.RequestId,"Ok",History:[new(request.Cursor is null?"one":"two","plugin","one",now,now,now,"Succeeded",null,1)],NextCursor:request.Cursor is null?"history-2":null,PendingRequests:[],Payload:request.Payload),
                _=>throw new Exception("非预期命令："+request.Command)
            };
            return Task.FromResult(response);
        }
    }
}
