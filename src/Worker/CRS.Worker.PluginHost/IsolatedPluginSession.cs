using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using CRS.Worker.Abstractions;

namespace CRS.Worker.PluginHost;

public sealed record RunnerProcessLaunch(ProcessStartInfo StartInfo, IAsyncDisposable Scope);

/// <summary>每插件一个受监督Runner；只转发其专属密钥及窄宿主能力，不在Worker加载业务代码。</summary>
public sealed class IsolatedPluginSession(string runnerPath,string root,string trustFile,TrustedPackage package,
    IBackgroundHostContext? context=null,Action<string,string,string>? diagnostic=null,TimeProvider? timeProvider=null) : IBackgroundPluginSession,
    IProgressBackgroundSession,IParameterizedBackgroundSession,IBackgroundQuerySession,IGroupedBackgroundSession,IBackgroundQueryRoutingSession,IBackgroundQueryLifetimeSession,IBackgroundPrivateDataSession,IProxyBackgroundSession,IRoutedPrivateReadSession
{
    private readonly SemaphoreSlim lifecycle=new(1);
    private readonly ConcurrentDictionary<Guid,IBackgroundSourceLease> leases=[];
    private readonly object leaseGate=new();
    private long generation;
    // 插件级通道可能同时服务多项任务。来信只证明该代进程有通信，不能更新任何执行的业务计数。
    private sealed record Contact(long Generation, DateTimeOffset At);
    private Contact? lastContact;
    private Contact? lastPulse;
    public DateTimeOffset? LastRunnerPulse =>
        Volatile.Read(ref lastPulse) is { } value && value.Generation == Interlocked.Read(ref generation)
            ? value.At : null;
    public DateTimeOffset? LastRunnerContact =>
        Volatile.Read(ref lastContact) is { } value && value.Generation == Interlocked.Read(ref generation)
            ? value.At : null;
    private readonly Queue<long> restarts=[];
    private readonly TimeProvider clock=timeProvider??TimeProvider.System;
    private Process? process;
    private RunnerProcessJob? job;
    private IAsyncDisposable? platformScope;
    private readonly Func<RunnerProcessLaunch>? launchRunner;
    private RunnerChannel? channel;
    private RunnerDescription? description;
    private long restartAfter;
    private bool stopped,exhausted;
    public string? FailureCode{get;private set;}
    public bool CanRun=>!stopped&&!exhausted;
    public int MaximumConcurrentExecutions=>description?.Concurrency??1;
    public BackgroundExecutionGroup ExecutionGroup(string id)=>description?.Groups.GetValueOrDefault(id)
        ??new("default",MaximumConcurrentExecutions);
    public IReadOnlyList<BackgroundJobDescriptor> DescribeJobs()=>description?.Jobs??[];
    public BackgroundQueryRouting? DescribeQueryRouting()=>description?.QueryRouting;
    public async ValueTask StartAsync(CancellationToken token)=>await EnsureStartedAsync(token).ConfigureAwait(false);

    public IsolatedPluginSession(string root,string trustFile,TrustedPackage package,Func<RunnerProcessLaunch> launchRunner,
        IBackgroundHostContext? context=null,Action<string,string,string>? diagnostic=null,TimeProvider? timeProvider=null)
        :this("",root,trustFile,package,context,diagnostic,timeProvider)
    {
        this.launchRunner=launchRunner??throw new ArgumentNullException(nameof(launchRunner));
    }

    private async Task EnsureStartedAsync(CancellationToken token)
    {
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if(stopped||exhausted)throw new IOException("Runner is disabled.");
            if(process is {HasExited:false}&&channel is {Completion.IsCompleted:false})return;
            if(clock.GetTimestamp()<restartAfter)throw new IOException("Runner restart is cooling down.");
            await TerminateAsync().ConfigureAwait(false);
            var now=clock.GetTimestamp();
            // 十分钟最多启动三次，失败后至少等待十秒；不会以新命令ID重放未知结果。
            while(restarts.TryPeek(out var at)&&now-at>clock.TimestampFrequency*600L)restarts.Dequeue();
            if(restarts.Count>=3){exhausted=true;FailureCode="RunnerRestartBudgetExhausted";throw new IOException("Runner restart budget exhausted.");}
            restarts.Enqueue(now);
            var startFailure="RunnerStartFailed";
            try
            {
                var launch=launchRunner?.Invoke();
                platformScope=launch?.Scope;
                var start=launch?.StartInfo??new ProcessStartInfo(Path.GetFullPath(runnerPath))
                    {WorkingDirectory=Path.GetDirectoryName(Path.GetFullPath(runnerPath))!};
                start.UseShellExecute=false;start.CreateNoWindow=true;
                start.RedirectStandardInput=true;start.RedirectStandardOutput=true;start.RedirectStandardError=true;
                start.ArgumentList.Add("--supervised");start.ArgumentList.Add("--plugin-root");start.ArgumentList.Add(Path.GetFullPath(root));
                start.ArgumentList.Add("--trust-file");start.ArgumentList.Add(Path.GetFullPath(trustFile));
                start.ArgumentList.Add("--plugin-id");start.ArgumentList.Add(package.Id);
                var timer = Stopwatch.StartNew();
                try { process=Process.Start(start)??throw new IOException("Runner could not start."); }
                catch (System.ComponentModel.Win32Exception ex) when (launch is null && ex.NativeErrorCode is 2 or 3)
                {
                    // 仅标记创建进程时的文件/路径缺失，不能误报插件内部读取资料失败。
                    startFailure="RunnerExecutableMissing";
                    throw;
                }
                if(launch is null)job=new RunnerProcessJob(process,BackgroundPluginCatalog.UsesChromeDriver(package.Id));
                var createdMs = timer.ElapsedMilliseconds;
                _=DrainErrorsAsync(process.StandardError); // 有界丢弃插件输出，不把敏感日志转发公开渠道。
                var epoch=Interlocked.Increment(ref generation);
                RunnerChannel? connection=null;
                connection=new RunnerChannel(process.StandardOutput.BaseStream,process.StandardInput.BaseStream,
                    (message,cancellation)=>HandleCapabilityAsync(connection!,epoch,message,cancellation));
                connection.OnRunnerPulse=()=>Volatile.Write(ref lastPulse,new Contact(epoch,clock.GetUtcNow()));
                channel=connection;
                byte[]? key=null;
                try
                {
                    // 包摘要、随机挑战和实际子进程PID共同绑定本次启动，防止误接旧会话。
                    key=context?.OpenDataKey();var nonce=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    var sentMs = timer.ElapsedMilliseconds;
                    var hash = RunnerChannel.PackageHash(package);
                    var handshake=channel.CallAsync<RunnerDescription>("Start",new RunnerStart(package.Id,hash,nonce,
                        Environment.ProcessId,context?.DataDirectory,key),token);
                    var ready = launch is null && OperatingSystem.IsWindows()
                        ? await WaitForStartupAsync(process, handshake, token).ConfigureAwait(false)
                        : await handshake.ConfigureAwait(false);
                    if(ready.PluginId!=package.Id||ready.PackageHash!=hash||ready.Nonce!=nonce||ready.Pid!=process.Id
                        ||ready.Concurrency is <1 or >32||ready.Jobs.Length>32)
                        throw new InvalidDataException("Runner handshake rejected.");
                    if(ready.QueryRouting is {} routing)ready=ready with{QueryRouting=routing.Validate()};
                    if(description is not null&&(System.Text.Json.JsonSerializer.Serialize(description.Jobs)!=System.Text.Json.JsonSerializer.Serialize(ready.Jobs)
                        ||description.Concurrency!=ready.Concurrency||System.Text.Json.JsonSerializer.Serialize(description.Groups)!=System.Text.Json.JsonSerializer.Serialize(ready.Groups)
                        ||System.Text.Json.JsonSerializer.Serialize(description.QueryRouting)!=System.Text.Json.JsonSerializer.Serialize(ready.QueryRouting)
                        ||description.SupportsQueryLifetime!=ready.SupportsQueryLifetime))
                        throw new InvalidDataException("Restart changed Runner scheduling contract.");
                    description=ready;FailureCode=null;
                    // 只上报阶段耗时，握手包含子进程端的加载与回调，不重复相加。
                    var elapsed = timer.ElapsedMilliseconds;
                    try
                    {
                        diagnostic?.Invoke(package.Id,"ProcessCreate",FormattableString.Invariant($"ElapsedMs={createdMs}"));
                        diagnostic?.Invoke(package.Id,"Handshake",FormattableString.Invariant($"ElapsedMs={elapsed-sentMs}"));
                    }
                    catch (Exception) { /* 诊断不可改变握手结果。 */ }
                    diagnostic?.Invoke(package.Id,"Runner","Started");
                }
                finally{if(key is not null)CryptographicOperations.ZeroMemory(key);}
            }
            catch(Exception error)
            {
                diagnostic?.Invoke(package.Id,"RunnerStart",error is System.ComponentModel.Win32Exception native
                    ?"Win32="+native.NativeErrorCode:error.GetType().Name);
                if (startFailure=="RunnerExecutableMissing") diagnostic?.Invoke(package.Id,"RunnerStart",startFailure);
                FailureCode=startFailure;restartAfter=clock.GetTimestamp()+clock.TimestampFrequency*10L;
                await TerminateAsync().ConfigureAwait(false);throw;
            }
        }
        finally{lifecycle.Release();}
    }
    // 仅对已加入受限作业、握手仍未完成的本机子进程临时调度。保持原调用令牌和超时，
    // 不改变宿主、系统策略、CPU 硬上限或常驻任务的优先级。
    private async Task<RunnerDescription> WaitForStartupAsync(Process child, Task<RunnerDescription> handshake, CancellationToken token)
    {
        using var delay = CancellationTokenSource.CreateLinkedTokenSource(token);
        await Task.WhenAny(handshake, Task.Delay(TimeSpan.FromSeconds(3), delay.Token)).ConfigureAwait(false);
        delay.Cancel();
        if (handshake.IsCompleted || token.IsCancellationRequested) return await handshake.ConfigureAwait(false);
        var raised = false;
        try
        {
            if (child.PriorityClass == ProcessPriorityClass.Normal)
            {
                child.PriorityClass = ProcessPriorityClass.AboveNormal;
                raised = true;
            }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // 不具备调度权限或子进程已退出时，仍由原握手任务报告确切结果。
            return await handshake.ConfigureAwait(false);
        }
        if (!raised) return await handshake.ConfigureAwait(false);
        try
        {
            try { diagnostic?.Invoke(package.Id, "Handshake", "Contended"); }
            catch (Exception) { /* 诊断不影响协议。 */ }
            return await handshake.ConfigureAwait(false);
        }
        finally
        {
            // 成功交付会话前必须恢复。恢复失败由外层统一回收 Runner，禁止带优先级运行日常任务。
            if (!child.HasExited) child.PriorityClass = ProcessPriorityClass.Normal;
        }
    }

    private async Task<T> InvokeAsync<T>(string command,object? data,CancellationToken token,Func<BackgroundProgress,Task>? progress=null)
    {
        await EnsureStartedAsync(token).ConfigureAwait(false);
        return await InvokeChannelAsync<T>(channel!,command,data,token,progress).ConfigureAwait(false);
    }
    private async Task<T> InvokeChannelAsync<T>(RunnerChannel current,string command,object? data,CancellationToken token,Func<BackgroundProgress,Task>? progress=null)
    {
        try{return await current.CallAsync<T>(command,data,token,progress).ConfigureAwait(false);}
        catch(RunnerCallException error)
        {
            // 业务拒绝和证据损坏不等于传输故障，不能因普通查询失败终止正在采集的进程。
            if(error.Code==nameof(ArgumentException))throw new ArgumentException("Runner request rejected.");
            if(error.Code==nameof(InvalidDataException))throw new InvalidDataException("Runner data rejected.");
            throw;
        }
        catch(Exception error) when(error is IOException or InvalidDataException)
        {
            await lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if(ReferenceEquals(current,channel))
                {
                    FailureCode="RunnerOutcomeUnknown";restartAfter=clock.GetTimestamp()+clock.TimestampFrequency*10L;
                    await TerminateAsync().ConfigureAwait(false);diagnostic?.Invoke(package.Id,"Runner","OutcomeUnknown");
                }
            }
            finally{lifecycle.Release();}
            throw new RunnerOutcomeUnknownException();
        }
    }
    public Task<BackgroundJobResult> ExecuteAsync(string id,CancellationToken token)=>ExecuteAsync(id,null,token);
    public Task<BackgroundJobResult> ExecuteAsync(string id,string? payload,CancellationToken token,Guid? commandId=null)
        =>ExecuteWithProgressAsync(id,payload,_=>Task.CompletedTask,token,commandId);
    public Task<BackgroundJobResult> ExecuteWithProgressAsync(string id,string? payload,Func<BackgroundProgress,Task> progress,CancellationToken token,Guid? commandId=null)
        =>InvokeAsync<BackgroundJobResult>("Execute",new RunnerExecution(id,payload,commandId){ObserveActivity=true},token,progress);
    public Task<BackgroundJobResult> ExecuteViaProxyAsync(string id, System.Net.IWebProxy? proxy, CancellationToken token) =>
        ExecuteViaProxyWithProgressAsync(id,proxy,_=>Task.CompletedTask,token);
    public Task<BackgroundJobResult> ExecuteViaProxyWithProgressAsync(string id, System.Net.IWebProxy? proxy,
        Func<BackgroundProgress,Task> report, CancellationToken token) =>
        InvokeAsync<BackgroundJobResult>("Execute", new RunnerExecution(id, null, null)
        {
            ObserveActivity=true, RouteSpecified = true, Proxy = proxy is null ? null : RunnerProxy.FromProxy(proxy)
        }, token,report);
    public Task<string> QueryAsync(string payload,CancellationToken token)=>description?.SupportsQueries==false
        ?throw new ArgumentException("Plugin has no queries."):InvokeAsync<string>("Query",payload,token);
    public bool SupportsPrivateData => description?.SupportsPrivateData == true;
    public Task<string> ReadViaJobRouteAsync(string jobId,string payload,System.Net.IWebProxy? proxy,CancellationToken token) =>
        InvokeAsync<string>("RoutedPrivateRead",new RunnerExecution(jobId,payload,null)
            {RouteSpecified=true,Proxy=proxy==null ? null : RunnerProxy.FromProxy(proxy)},token);

    public Task<string> AccessPrivateDataAsync(string payload, CancellationToken token) => !SupportsPrivateData
        ? throw new ArgumentException("Plugin has no private data operations.") : InvokeAsync<string>("PrivateData", payload, token);
    public async Task QuiesceQueriesAsync(CancellationToken token)
    {
        RunnerChannel current;
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if(description?.SupportsQueryLifetime!=true||process is not {HasExited:false}||channel is null)return;
            current=channel;
        }
        finally{lifecycle.Release();}
        // 维护只调用现有进程；退出/故障的Runner不能为了排空而重新启动。
        _=await InvokeChannelAsync<bool>(current,"DrainQueries",null,token).ConfigureAwait(false);
    }

    private async Task<object?> HandleCapabilityAsync(RunnerChannel connection,long epoch,RunnerMessage message,CancellationToken token)
    {
        // 此实例的context在包验证后由Worker绑定，子进程不能自报其它插件身份。
        if(epoch!=Interlocked.Read(ref generation))throw new OperationCanceledException(token);
        Volatile.Write(ref lastContact,new Contact(epoch,clock.GetUtcNow()));
        if(message.Command=="Progress")
        {await connection.ProgressAsync(RunnerChannel.Data<RunnerProgress>(message)).ConfigureAwait(false);return true;}
        if(message.Command=="Lifecycle")
        {
            var value=RunnerChannel.Data<RunnerLifecycle>(message);
            if(!System.Text.RegularExpressions.Regex.IsMatch(value.Phase,"^[A-Za-z][A-Za-z0-9.-]{0,60}$")
                ||!System.Text.RegularExpressions.Regex.IsMatch(value.Code,"^[A-Za-z][A-Za-z0-9.=]{0,80}$"))throw new InvalidDataException();
            diagnostic?.Invoke(package.Id,value.Phase,value.Code);return true;
        }
        if(message.Command=="Channels")return await (context as IBackgroundNotificationContext
            ??throw new InvalidOperationException()).NotificationChannelsAsync(token).ConfigureAwait(false);
        if(message.Command=="Notify")
        {
            var value=RunnerChannel.Data<RunnerNotification>(message);
            return await (context as IBackgroundNotificationContext??throw new InvalidOperationException())
                .SendNotificationAsync(value.Channel,value.Profile,value.Message,token).ConfigureAwait(false);
        }
        if(message.Command=="FinancialData") return await (context as IBackgroundFinancialDataContext ?? throw new InvalidOperationException()).FetchFinancialDataAsync(RunnerChannel.Data<CRS.Common.Net.FinancialDataRequest>(message),token);
        // 授权在宿主侧上下文按 Worker 绑定的插件 ID 判断，子进程自报的身份不参与。
        if(message.Command=="FinancialDataset") return await (context as IBackgroundFinancialDatasetContext ?? throw new InvalidOperationException()).FetchDatasetAsync(RunnerChannel.Data<CRS.Common.Net.FinancialDatasetRequest>(message),token);
        if(message.Command=="FinancialDump") return await (context as IBackgroundFinancialDatasetContext ?? throw new InvalidOperationException()).StageDumpAsync(RunnerChannel.Data<CRS.Common.Net.FinancialDumpRequest>(message),token);
        var source=context as IBackgroundSourceContext??throw new InvalidOperationException("Source capability unavailable.");
        var request=RunnerChannel.Data<RunnerSource>(message);
        if(message.Command=="SourceImport"){source.ImportSourceState(request.Host,request.State??throw new InvalidDataException());return true;}
        if(message.Command=="SourceFailure"){source.ReportSourceFailure(request.Host,request.Status,request.Until);return true;}
        if(message.Command=="SourceAcquire")
        {
            if(leases.Count>=32)throw new InvalidDataException("Runner source lease budget exceeded.");
            var lease=await source.AcquireSourceAsync(request.Host,request.State??throw new InvalidDataException(),token).ConfigureAwait(false);
            lock(leaseGate)
            {
                // 取消/退出可能与来源放行同时发生，迟到租约必须立刻归还，不能留到下次重启。
                if(token.IsCancellationRequested||epoch!=Interlocked.Read(ref generation))
                {lease.Dispose();throw new OperationCanceledException(token);}
                var id=Guid.NewGuid();if(!leases.TryAdd(id,lease)){lease.Dispose();throw new IOException();}return id;
            }
        }
        if(message.Command=="SourceRelease"&&request.Lease is {} leaseId&&leases.TryRemove(leaseId,out var held))
        {using(held){if(request.Status!=0)held.Complete(request.Status,request.Until);}return true;}
        throw new ArgumentException("Unsupported Runner capability.");
    }
    private static async Task DrainErrorsAsync(StreamReader reader)
    {try{var buffer=new char[1024];while(await reader.ReadAsync(buffer).ConfigureAwait(false)>0){}}catch(Exception){}}
    private async Task TerminateAsync()
    {
        // 先终止进程树并确认旧PID退出，再回收来源租约；绝不同时打开两个插件写库会话。
        Interlocked.Increment(ref generation);
        if(platformScope is not null)
        {
            try{await platformScope.DisposeAsync().ConfigureAwait(false);platformScope=null;}
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                exhausted=true;FailureCode="RunnerTerminationUnconfirmed";
                throw new IOException("Old Runner process group exit not confirmed.",error);
            }
        }
        job?.Dispose();job=null;
        if(process is not null)
        {
            try
            {
                if(!process.HasExited)process.Kill(entireProcessTree:true);
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(2));await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch(InvalidOperationException){}
            catch(OperationCanceledException){exhausted=true;FailureCode="RunnerTerminationUnconfirmed";throw new IOException("Old Runner exit not confirmed.");}
            process.Dispose();process=null;
        }
        if(channel is not null){await channel.DisposeAsync().ConfigureAwait(false);channel=null;}
        lock(leaseGate)foreach(var id in leases.Keys)if(leases.TryRemove(id,out var lease))lease.Dispose();
    }
    public async ValueTask StopAsync(CancellationToken token)
    {
        await lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            stopped=true;
            if(channel is not null&&process is {HasExited:false})
            {
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);deadline.CancelAfter(TimeSpan.FromSeconds(2));
                try{await channel.CallAsync<bool>("Stop",true,deadline.Token).ConfigureAwait(false);}catch(Exception){}
            }
            await TerminateAsync().ConfigureAwait(false);
        }
        finally{lifecycle.Release();}
    }
    public async ValueTask DisposeAsync()=>await StopAsync(CancellationToken.None).ConfigureAwait(false);
}
