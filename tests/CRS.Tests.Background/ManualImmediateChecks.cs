using CRS.Worker.Ipc;
using CRS.Worker.PluginHost;
using CRS.Worker.Service;
namespace TaskActivityTests;

internal static class ManualImmediateChecks
{
    private static void Check(bool ok,string text){if(!ok)throw new Exception(text);Console.WriteLine("PASS 手动立即执行："+text);}
    private static async Task Until(Func<bool> test)
    {var end=Environment.TickCount64+7000;while(!test()){if(Environment.TickCount64>end)throw new TimeoutException("手动请求没有及时开始。");await Task.Delay(25);}}
    public static async Task RunAsync(string root,byte[] key)
    {
        var package=global::WorkerRemediationChecks.Package(root,("crs.manual","FloodEntry"));
        await using var catalog=new BackgroundPluginCatalog();await catalog.LoadAsync(package.Root,package.Trust,default);
        using var repository=new EncryptedTaskRepository(Path.Combine(root,"manual-immediate.db"),key);
        foreach(var job in catalog.Jobs)repository.RegisterDefault(job.PluginId,job.Descriptor);
        var caller=new BackgroundCaller("manual-test",true);
        BackgroundRequest Request(string job)=>new(WorkerProtocol.Version,Guid.NewGuid(),"RunNow","crs.manual",job);
        var restartPath = Path.Combine(root, "manual-follow-up-restart.db");
        var interrupted = Request("one");
        var afterRestart = Request("one") with { QueueIfRunning = true };
        using (var before = new EncryptedTaskRepository(restartPath, key))
        {
            before.RegisterDefault("crs.manual", catalog.Jobs.Single(job => job.Descriptor.JobId == "one").Descriptor);
            before.AcceptCommand(interrupted, caller.Sid);
            before.Begin(before.Plans().Single(), CRS.Timing.BeijingClock.Now, interrupted.RequestId);
            Check(before.AcceptCommand(afterRestart, caller.Sid) is { State: "Pending", Code: "Accepted" },
                "运行中受理的后续请求单独落盘");
        }
        using (var after = new EncryptedTaskRepository(restartPath, key))
        {
            Check(after.PendingRuns().Select(run => run.RequestId).SequenceEqual([interrupted.RequestId, afterRestart.RequestId]),
                "重启后优先恢复中断的原请求，保留后续请求");
            after.CancelPending("crs.manual", "one");
            Check(after.PendingRuns().Count == 0 && after.FindCommand(afterRestart.RequestId, caller.Sid)?.Code == "Cancelled",
                "取消任务同时移除待执行的后续请求");
        }
        foreach(var plan in repository.Plans().Where(x=>x.JobId is "one" or "two"))
        {var id=repository.Begin(plan,CRS.Timing.BeijingClock.Now);repository.End(id,plan,new("NotPublished"));}
        var restored=Request("one");repository.AcceptCommand(restored,caller.Sid);
        var deferred=Request("job3");repository.AcceptCommand(deferred,caller.Sid);
        var deferredPlan=repository.Plans().Single(x=>x.JobId=="job3");
        var attempt=repository.Begin(deferredPlan,CRS.Timing.BeijingClock.Now,deferred.RequestId);
        repository.End(attempt,deferredPlan,new("RetryDeferred",RetryAfter:TimeSpan.FromMinutes(10)),deferred.RequestId);
        var deadline=repository.Plans().Single(x=>x.JobId=="job3").NotBefore;
        var hold=Path.Combine(root,"manual-hold.fixture");File.WriteAllText(hold,"synthetic");
        var old=Environment.GetEnvironmentVariable("CRS_WORKER_TEST_HOLD");Environment.SetEnvironmentVariable("CRS_WORKER_TEST_HOLD",hold);
        try
        {
            await using var runtime=new BackgroundRuntime(repository,catalog);
            await runtime.StartAsync(default);
            await Until(()=>repository.FindCommand(restored.RequestId,caller.Sid)?.State=="Running");
            Check(true,"重启恢复的首次手动请求不继承此前五分钟定时退避");
            var second=Request("two");Check((await runtime.HandleAsync(second,caller,default)).Code=="Accepted","另一任务立即受理");
            var longExecution=repository.FindCommand(restored.RequestId,caller.Sid)!.ExecutionId;
            var noisePlan=repository.Plans().Single(x=>x.JobId=="job12");
            for(var i=0;i<110;i++)
            {var noise=repository.Begin(noisePlan,CRS.Timing.BeijingClock.Now);repository.End(noise,noisePlan,new("Succeeded"));}
            Check(repository.History().All(x=>x.ExecutionId!=longExecution),"长任务确实已被新历史记录挤出历史窗口");
            BackgroundResponse? first=null;
            var until=Environment.TickCount64+7000;
            do
            {
                first=await runtime.HandleAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetTaskActivity",PageSize:1),caller with{CanManage=false},default);
                if(first.TaskActivity is{Running:1,Waiting:1,Pending:1})break;
                var drain=first.NextCursor;
                while(drain is not null){var next=await runtime.HandleAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetTaskActivity",Cursor:drain),caller,default);drain=next.NextCursor;}
                if(Environment.TickCount64>until)throw new Exception("排队快照未出现");await Task.Delay(25);
            }while(true);
            var observed=first.TaskActivity!.ObservedAt;var rows=first.TaskActivity.Rows.ToList();
            // 客户端不断刷新但未读取后续页，不能长期阻塞其他用户的任务快照。
            string? obsoleteCursor=null;
            for(var i=0;i<12;i++)
            {
                var flood=await runtime.HandleAsync(
                    new(WorkerProtocol.Version,Guid.NewGuid(),"GetTaskActivity",PageSize:1),
                    caller with{Sid="abandoned-reader"},default);
                if(i==0)obsoleteCursor=flood.NextCursor;
                if(flood.Code!="Ok"||flood.NextCursor is null)
                    throw new Exception("中断分页的客户端仍需获得可用的新快照。");
            }
            Check(obsoleteCursor is not null &&
                (await runtime.HandleAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetTaskActivity",
                    Cursor:obsoleteCursor),caller with{Sid="abandoned-reader"},default)).Code=="SnapshotExpired",
                "重复放弃分页只淘汰本用户旧游标，客户端明确获知需刷新");
            Check((await runtime.HandleAsync(
                new(WorkerProtocol.Version,Guid.NewGuid(),"GetTaskActivity",PageSize:1),
                caller with{Sid="independent-reader",CanManage=false},default)).Code=="Ok",
                "中断分页不能耗尽全局快照配额妨碍其他用户");
            var followUp = Request("one") with { QueueIfRunning = true };
            var coalesced = Request("one") with { QueueIfRunning = true };
            Check((await runtime.HandleAsync(Request("one"), caller, default)).Code == "AlreadyRunning" &&
                (await runtime.HandleAsync(followUp, caller, default)).Code == "Accepted" &&
                repository.FindCommand(followUp.RequestId, caller.Sid)?.State == "Pending" &&
                (await runtime.HandleAsync(coalesced, caller, default)).Code == "AlreadyQueued",
                "运行中的采集可持久排入一次后续执行，重复触发合并，普通手动执行仍返回正在运行");
            var cursor=first.NextCursor;
            while(cursor is not null)
            {
                var page=await runtime.HandleAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetTaskActivity",Cursor:cursor,PageSize:1),caller,default);
                Check(page.TaskActivity!.ObservedAt==observed,"多页当前任务保持同一采样时刻");
                rows.AddRange(page.TaskActivity.Rows);cursor=page.NextCursor;
            }
            Check(rows.Count==3&&rows.Select(x=>x.RequestId).Distinct().Count()==3,"运行、排队、待执行互不重复，不受历史分页影响");
            repository.AppendProgress(longExecution!,new("RequestStarted")
                { Work=new(CRS.Worker.Abstractions.WorkPhase.Download,1,5,0) });
            var fresh=await runtime.HandleAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetTaskActivity"),caller,default);
            Check(fresh.TaskActivity!.Rows.Single(x=>x.ExecutionId==longExecution) is
                    { LastProgressAt:not null,LatestProgress.Work.Processed:1 } &&
                fresh.TaskActivity.Rows.Where(x=>x.ExecutionId!=longExecution).All(x=>x.LatestProgress==null) &&
                rows.Single(x=>x.State=="Running").LatestProgress is { Stage:"DayStarted",Work:null },"进度只进入新快照的对应执行，不污染排队和先前分页");
            File.Delete(hold);
            Check(rows.Single(x=>x.State=="Running").ExecutionId==longExecution,"历史窗口之外仍显示真正执行中的任务");
            Check(rows.Single(x=>x.State=="Waiting") is{JobId:"two",QueuePosition:1,NotBefore:null},"首次手动请求只等待插件空闲，排队顺序明确");
            Check(rows.Single(x=>x.State=="Pending") is{Reason:"RetryDeferred"} pending&&pending.NotBefore==deadline,"已执行过的延期请求仍显示真实重试期限");
            await Until(()=>repository.FindCommand(second.RequestId,caller.Sid)?.Code=="Succeeded");
            Check(repository.FindCommand(restored.RequestId,caller.Sid)?.Code=="Succeeded","释放前序任务后首次手动请求及时完成");
            await Until(() => repository.FindCommand(followUp.RequestId, caller.Sid)?.Code == "Succeeded");
            Check(repository.FindCommand(followUp.RequestId, caller.Sid)?.ExecutionId != longExecution,
                "后续请求在进行中的任务结束后自动执行");
            Check(repository.FindCommand(deferred.RequestId,caller.Sid) is{State:"Pending",Code:"RetryDeferred"},"延期请求不会因新立即执行逻辑进入忙重试循环");
        }
        finally{File.Delete(hold);Environment.SetEnvironmentVariable("CRS_WORKER_TEST_HOLD",old);}
    }
}
