using System.Collections.Concurrent;
using System.Security.Principal;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;
using CRS.Worker.PluginHost;
using CRS.Worker.Service;

/// <summary>使用真实子进程与SQLCipher仓储验证故障范围；不接触已安装服务或真实网络。</summary>
internal static class SupervisedPluginChecks
{
    private sealed class WaitingSession(Action entered, Action disposed) : IBackgroundPluginSession
    {
        public IReadOnlyList<BackgroundJobDescriptor> DescribeJobs() => [];
        public async ValueTask StartAsync(CancellationToken token)
        {
            entered();
            await Task.Delay(Timeout.Infinite,token);
        }
        public Task<BackgroundJobResult> ExecuteAsync(string id,CancellationToken token) => throw new NotSupportedException();
        public ValueTask StopAsync(CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() { disposed(); return ValueTask.CompletedTask; }
    }

    public static async Task RunAsync(string root,bool verifyPulse=false)
    {
        Directory.CreateDirectory(root);var passed=0;
        void Check(bool value,string text){if(!value)throw new Exception(text);passed++;Console.WriteLine("PASS 插件监督："+text);}
        var sample = new TrustedPackage("crs.fixture", "1.0.0", "pkg", new() { ["z"] = "2", ["a"] = "1" });
        var legacy = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            sample.Id, sample.Version, Files = sample.Files.OrderBy(x => x.Key,StringComparer.Ordinal).ToArray()
        }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { MaxDepth = 24 });
        Check(RunnerChannel.PackageHash(sample) == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(legacy)),
            "握手摘要兼容旧版排序和 JSON 格式");
        var package=WorkerRemediationChecks.Package(root,("crs.good","IsolatedCapabilityEntry"),("crs.bad","IsolatedCapabilityEntry"),("crs.start-hang","HangingStartEntry"));
        var verified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = 0;
        using (var stop = new CancellationTokenSource())
        await using (var blocked = new BackgroundPluginCatalog(
            lifecycleDiagnostic: (_, phase, _) => { if (phase == "HostPackageCheck") verified.TrySetResult(); },
            processSessions: _ => { Interlocked.Increment(ref opened); throw new InvalidOperationException(); }))
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var checking = blocked.LoadSupervisedAsync(package.Root, package.Trust, gate.Task, stop.Token);
            await verified.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(!checking.IsCompleted && opened == 0, "存储就绪前仅核验发行包，未调用会话工厂");
            stop.Cancel();
            try { await checking; throw new Exception("未响应存储阶段取消"); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Check(opened == 0, "取消存储打开后无 Runner 启动");
        }
        // 两个会话都进入 Start 后才取消，不依赖毫秒级性能断言。第三个不应进入工厂。
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int created=0, started=0, disposed=0;
        using (var cancel=new CancellationTokenSource())
        {
            await using (var pending=new BackgroundPluginCatalog(processSessions:_ =>
            {
                Interlocked.Increment(ref created);
                return new WaitingSession(() => { if (Interlocked.Increment(ref started)==2) bothStarted.TrySetResult(); },
                    () => Interlocked.Increment(ref disposed));
            }))
            {
                var loading=pending.LoadSupervisedAsync(package.Root,package.Trust,cancel.Token);
                try { await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
                finally { cancel.Cancel(); }
                try { await loading; throw new Exception("启动取消未传播"); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            }
            Check(created==2 && started==2 && disposed==2,"并行启动上限为二，取消后未启动后续包，两个会话都已释放");
        }
        var contexts=new ConcurrentDictionary<string,Context>();var proxies=new ConcurrentDictionary<string,IsolatedPluginSession>();
        var runner=Path.Combine(AppContext.BaseDirectory,"Runner","CRS.Worker.PluginRunner.exe");
        var clock=new RestartClock();
        await using var catalog=new BackgroundPluginCatalog(lifecycleTimeout:TimeSpan.FromSeconds(5),processSessions:p=>
        {
            var context=new Context(p.Id,Path.Combine(root,p.Id));contexts[p.Id]=context;
            var proxy=new IsolatedPluginSession(runner,package.Root,package.Trust,p,context,
                (id,phase,code)=>Console.WriteLine("DIAGNOSTIC "+id+" "+phase+" "+code),clock);proxies[p.Id]=proxy;return proxy;
        });
        await catalog.LoadSupervisedAsync(package.Root,package.Trust,default);
        Check(catalog.Statuses.Select(s => s.PluginId).SequenceEqual(new[] { "crs.good", "crs.bad", "crs.start-hang" }),
            "进程启动完成顺序不影响清单顺序，超时插件独立隔离");
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(catalog.Statuses));
        Check(catalog.Statuses.Count(x=>x.State=="Started")==2&&catalog.Statuses.Any(x=>x.PluginId=="crs.start-hang"&&x.State=="Failed"),"启动卡死只隔离该插件，其余两个插件已启动");
        Check(!catalog.RequiresProcessRestart,"卡死Runner未使整个Catalog进入进程重启状态");
        var healthy=await catalog.QueryAsync("crs.good","pid",default);var faulty=await catalog.QueryAsync("crs.bad","pid",default);
        Check(healthy!=faulty&&!healthy.EndsWith(":"+Environment.ProcessId),"两个插件和Worker分别运行在不同PID");
        // 即使来自另一个Worker监督器，相同插件目录也必须保持单一写入进程。
        var trusted=System.Text.Json.JsonSerializer.Deserialize<TrustedPackage[]>(File.ReadAllText(package.Trust))!.Single(x=>x.Id=="crs.good");
        var mismatch = Path.Combine(root, "wrong-package");
        await using (var changed = new IsolatedPluginSession(runner, package.Root, package.Trust,
            trusted with { Version = "0.0.0-mismatch" }, new Context(trusted.Id, mismatch)))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await changed.StartAsync(timeout.Token); throw new Exception("接受了错误握手摘要"); }
            catch (RunnerCallException error) when (error.Code == nameof(InvalidDataException))
            {
                Check(changed.FailureCode == "RunnerStartFailed" && !File.Exists(Path.Combine(mismatch, "runner.lock")),
                    "握手摘要不匹配时在获取数据目录租约前拒绝启动");
            }
        }
        await using(var duplicate=new IsolatedPluginSession(runner,package.Root,package.Trust,trusted,contexts["crs.good"]))
        {
            using var cancel=new CancellationTokenSource(TimeSpan.FromMilliseconds(400));var rejected=false;
            try{await duplicate.StartAsync(cancel.Token);}catch(Exception error) when(error is OperationCanceledException or IOException){rejected=true;}
            Check(rejected&&await catalog.QueryAsync("crs.good","pid",default)==healthy,"跨监督器第二实例不能同时取得插件目录租约，原实例继续服务");
        }
        try{await catalog.QueryAsync("crs.good","reject",default);throw new Exception("普通业务拒绝未返回失败");}catch(InvalidDataException){}
        Check(await catalog.QueryAsync("crs.good","pid",default)==healthy,"证据类业务拒绝不会重启正在服务的Runner");
        var progress=0;var command=Guid.NewGuid();
        var result=await proxies["crs.good"].ExecuteWithProgressAsync("one","ok",_=>{progress++;return Task.CompletedTask;},default,command);
        Check(proxies["crs.good"].LastRunnerPulse!=null && proxies["crs.bad"].LastRunnerPulse==null,
            "运行脉冲只归属执行中的插件，且不计入业务阶段");
        Check(result.Status=="Succeeded"&&result.Checkpoint=="command="+command.ToString("N")&&progress==1,"命令ID、实时进度、来源租约和通知经过双向能力代理");
        Check(contexts["crs.good"].Active==0&&contexts["crs.good"].Notifications==1,"成功执行恰好归还额度并提交一次合成通知");
        contexts["crs.good"].RejectCode="SourceCooldown";
        try{await proxies["crs.good"].ExecuteAsync("one","ok",default);throw new Exception("来源冷却未传回");}
        catch(SourceBudgetUnavailableException error){Check(error.Code=="SourceCooldown"&&error.Until==Context.CooldownUntil,"来源冷却分类与实际截止时间经双向协议完整保留");}
        finally{contexts["crs.good"].RejectCode=null;}
        // 让坏插件持有来源额度后忽略取消；好插件同时继续提供查询。
        using(var cancel=new CancellationTokenSource())
        {
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stages=0;
            var work=proxies["crs.bad"].ExecuteWithProgressAsync("one","hang",_=>{Interlocked.Increment(ref stages);entered.TrySetResult();return Task.CompletedTask;},cancel.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(contexts["crs.bad"].Active==1,"失控执行确实持有宿主来源额度");
            if (verifyPulse)
            {
                var initial=proxies["crs.bad"].LastRunnerPulse;
                var idle=proxies["crs.good"].LastRunnerPulse;
                await Task.Delay(TimeSpan.FromSeconds(33));
                Check(initial!=null && proxies["crs.bad"].LastRunnerPulse>initial && stages==1 &&
                    !work.IsCompleted && proxies["crs.good"].LastRunnerPulse==idle,
                    "30 秒运行脉冲未伪造业务进度，空闲进程不再发出脉冲");
            }
            cancel.Cancel();
            try{await work;throw new Exception("失控任务被报为成功");}catch(RunnerOutcomeUnknownException){}
        }
        Check(contexts["crs.bad"].Active==0,"确认子进程终止后回收失控执行的来源额度");
        Check(await catalog.QueryAsync("crs.good","pid",default)==healthy&&!catalog.RequiresProcessRestart,"坏插件终止后好插件保持原PID且继续查询");
        // 只推进重启预算的单调时钟，真实进程退出和RPC取消仍使用真实时间。
        clock.Advance();var restarted=await catalog.QueryAsync("crs.bad","pid",default);
        Check(restarted!=faulty,"旧Runner确认退出后可在预算内重新启动同一插件");
        try{await catalog.QueryAsync("crs.bad","crash",default);throw new Exception("子进程崩溃未报告");}catch(RunnerOutcomeUnknownException){}
        clock.Advance();_=await catalog.QueryAsync("crs.bad","pid",default);
        try{await catalog.QueryAsync("crs.bad","crash",default);throw new Exception("子进程崩溃未报告");}catch(RunnerOutcomeUnknownException){}
        clock.Advance();
        try{await catalog.QueryAsync("crs.bad","pid",default);throw new Exception("超出重启预算仍启动");}catch(IOException){}
        Check(proxies["crs.bad"].FailureCode=="RunnerRestartBudgetExhausted"&&!catalog.CanDispatch("crs.bad"),"十分钟三次启动预算耗尽后禁止该插件继续分派");
        Check(await catalog.QueryAsync("crs.good","pid",default)==healthy,"连续崩溃及熔断不改变其它插件PID");
        // 使用真实运行时检查持久命令完成态，不能只验证RPC返回。
        using var repository=new EncryptedTaskRepository(Path.Combine(root,"tasks.db"),Enumerable.Range(1,32).Select(x=>(byte)x).ToArray());
        await using var runtime=new BackgroundRuntime(repository,catalog);
        await runtime.StartAsync(default);
        var caller=new BackgroundCaller(WindowsIdentity.GetCurrent().User!.Value,true);
        var request=new BackgroundRequest(WorkerProtocol.Version,Guid.NewGuid(),"RunNow","crs.good","one",Payload:"ok");
        var accepted=await runtime.HandleAsync(request,caller,default);Check(accepted.Code=="Accepted","Worker持久受理命令");
        CommandReceipt? receipt;
        using(var successDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            do
            {
                var response=await runtime.HandleAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetCommand",RelatedRequestId:request.RequestId),caller,successDeadline.Token);
                receipt=response.Receipt;if(receipt?.State!="Completed")await Task.Delay(25,successDeadline.Token);
            }while(receipt?.State!="Completed");
        }
        Check(receipt.Code=="Succeeded"&&receipt.ExecutionId is not null,"真实Worker执行通过Runner完成并保存最终Succeeded回执");
        var record=repository.FindExecution(receipt.ExecutionId!);
        Check(record?.Checkpoint=="command="+request.RequestId.ToString("N")&&record.Progress?.Count==1,"执行历史绑定原持久命令且实时阶段已入库");
        var crashRequest=new BackgroundRequest(WorkerProtocol.Version,Guid.NewGuid(),"RunNow","crs.good","one",Payload:"hang");
        Check((await runtime.HandleAsync(crashRequest,caller,default)).Code=="Accepted","持久受理即将发生子进程崩溃的执行");
        using(var activeDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            while(contexts["crs.good"].Active==0)await Task.Delay(25,activeDeadline.Token);
        // 从任务中心使用的只读入口核对宿主聚合结果，避免仅验证进程内部计数。
        async Task<BackgroundTaskActivityRow?> ActivityAsync(CancellationToken token)
        {
            var reply=await runtime.HandleAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetTaskActivity"),
                caller with {CanManage=false},token);
            if(reply.Code!="Ok" || reply.TaskActivity is null || reply.NextCursor is not null)
                throw new Exception("无法回读隔离任务快照。");
            return reply.TaskActivity.Rows.SingleOrDefault(row=>row.RequestId==crashRequest.RequestId);
        }
        BackgroundTaskActivityRow? initialActivity=null;
        if(verifyPulse)
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(50));
            do
            {
                initialActivity=await ActivityAsync(deadline.Token);
                if(initialActivity is {State:"Running",LastProgressAt:not null,RunnerContactAt:not null,LatestProgress.Stage:"RangeStarted"})break;
                await Task.Delay(250,deadline.Token);
            }while(true);
            while(proxies["crs.good"].LastRunnerPulse is not { } pulse || pulse<=initialActivity.RunnerContactAt)
                await Task.Delay(500,deadline.Token);
            var next=await ActivityAsync(deadline.Token);
            Check(next is {State:"Running",LatestProgress.Stage:"RangeStarted"} &&
                next.ExecutionId==initialActivity.ExecutionId && next.RunnerContactAt>initialActivity.RunnerContactAt &&
                next.LastProgressAt==initialActivity.LastProgressAt &&
                repository.FindExecution(next.ExecutionId!)?.Progress?.Count==1,
                "任务中心只读快照收到下一次 Runner 通信，业务阶段时间和持久进度条数未变");
        }
        try{await proxies["crs.good"].QueryAsync("crash",default);throw new Exception("未触发真实崩溃");}catch(RunnerOutcomeUnknownException){}
        using(var crashDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            do
            {
                var response=await runtime.HandleAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetCommand",RelatedRequestId:crashRequest.RequestId),caller,crashDeadline.Token);
                receipt=response.Receipt;if(receipt?.State!="Completed")await Task.Delay(25,crashDeadline.Token);
            }while(receipt?.State!="Completed");
        }
        record=repository.FindExecution(receipt.ExecutionId!);
        Check(receipt.Code=="Failed"&&record?.Checkpoint=="RunnerOutcomeUnknown"&&contexts["crs.good"].Active==0,
            "执行中真实崩溃保存Failed和结果未知标记，回收额度，不伪报Succeeded");
        var health=await runtime.HandleAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetHealth"),caller,default);
        Check(health.Code=="Ok"&&health.Health?.ProcessId==Environment.ProcessId&&health.Health.State=="Degraded","故障仅使健康显示降级，Worker原进程继续响应");
        if(verifyPulse)
        {
            Check(receipt.ExecutionId==initialActivity!.ExecutionId && await ActivityAsync(default) is null &&
                proxies["crs.good"].LastRunnerPulse is null && proxies["crs.good"].LastRunnerContact is null,
                "崩溃后原请求移出活动队列，失联进程的通信和心跳不再可见");
            clock.Advance();
            var newProcess=await catalog.QueryAsync("crs.good","pid",default);
            var saved=await runtime.HandleAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetCommand",
                RelatedRequestId:crashRequest.RequestId),caller,default);
            Check(newProcess!=healthy && proxies["crs.good"].LastRunnerPulse is null &&
                saved.Receipt is {State:"Completed",Code:"Failed"} && saved.Receipt.ExecutionId==receipt.ExecutionId &&
                await ActivityAsync(default) is null && contexts["crs.good"].Active==0,
                "新一代 Runner 恢复查询，不继承旧心跳，不重放已失败命令");
        }
        var stopPackage=WorkerRemediationChecks.Package(root,("crs.stop-hang","HangingStopEntry"));
        await using(var stopCatalog=new BackgroundPluginCatalog(processSessions:p=>new IsolatedPluginSession(runner,stopPackage.Root,stopPackage.Trust,p,
            new Context(p.Id,Path.Combine(root,p.Id)))))
        {
            await stopCatalog.LoadAsync(stopPackage.Root,stopPackage.Trust,default);
            await stopCatalog.DisposeAsync();
            Check(!stopCatalog.RequiresProcessRestart,"停止忽略取消时只终止其Runner，宿主无需退出");
        }
        Console.WriteLine($"插件监督隔离验证通过：{passed}项。");
    }
    private sealed class RestartClock:TimeProvider
    {
        private long timestamp=1;
        public override long TimestampFrequency=>1000;
        public override long GetTimestamp()=>Interlocked.Read(ref timestamp);
        public void Advance()=>Interlocked.Add(ref timestamp,11000);
    }
    private sealed class Context(string id,string directory):IBackgroundHostContext,IBackgroundSourceContext,IBackgroundNotificationContext
    {
        public static readonly DateTimeOffset CooldownUntil=new(2026,10,24,0,0,0,TimeSpan.FromHours(8));
        public string? RejectCode;
        public int Active,Notifications;public string PluginId=>id;public string DataDirectory=>directory;
        public byte[] OpenDataKey()=>Enumerable.Range(1,32).Select(x=>(byte)x).ToArray();
        public void ImportSourceState(string host,SourceBudgetState legacy){}
        public void ReportSourceFailure(string host,int status,DateTimeOffset? retryAfter=null){}
        public Task<IBackgroundSourceLease> AcquireSourceAsync(string host,SourceBudgetState legacy,CancellationToken token)
        {token.ThrowIfCancellationRequested();if(RejectCode is {} code)throw new SourceBudgetUnavailableException(code,CooldownUntil);
            Interlocked.Increment(ref Active);return Task.FromResult<IBackgroundSourceLease>(new Lease(this));}
        public Task<IReadOnlyList<BackgroundNotificationChannel>> NotificationChannelsAsync(CancellationToken token)
            =>Task.FromResult<IReadOnlyList<BackgroundNotificationChannel>>([new("fixture","仅合成通知",true,true)]);
        public Task<BackgroundNotificationResult> SendNotificationAsync(string channelId,string profileId,BackgroundNotification message,CancellationToken token)
        {Interlocked.Increment(ref Notifications);return Task.FromResult(new BackgroundNotificationResult(channelId,"Accepted","SyntheticOnly",message.MessageId));}
        private sealed class Lease(Context owner):IBackgroundSourceLease
        {private int disposed;public void Complete(int status,DateTimeOffset? until=null){}public void Dispose(){if(Interlocked.Exchange(ref disposed,1)==0)Interlocked.Decrement(ref owner.Active);}}
    }
}
