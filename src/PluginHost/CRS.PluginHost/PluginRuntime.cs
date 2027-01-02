using System.IO;
using System.Text.Json;
using CRS.Plugin.Abstractions;
using CRS.Plugin.Wpf;
namespace CRS.PluginHost;
public enum PluginState { Discovered, Verified, Loaded, Started, Disabled, Stopping, Stopped, Failed }
/// <summary>界面只展示故障分类，完整异常仅供验证项目读取。</summary>
public sealed class PluginStatus(string id,string name)
{
    public string Id {get;}=id;
    public string Name {get;}=name;
    /// <summary>通过核验后选中的包版本；未通过清单核验时不伪造版本。</summary>
    public string? Version {get;internal set;}
    public PluginState State {get;internal set;}
    public string? Error {get;internal set;}
    public string? RecoveryMessage {get;internal set;}
    internal Exception? Failure {get;set;}
}
public sealed record HostedPage(string PluginId,PluginPageContribution Contribution)
{public string Route=>PluginId+":"+Contribution.RouteKey;}
/// <summary>官方插件默认上下文宿主，按日志选择成对的代码与数据库代次。</summary>
public sealed partial class PluginRuntime(string releaseRoot,string storageRoot,IReadOnlySet<string>? disabledAtStartup=null,
    Func<HostedPage,CancellationToken,Task>? validatePage=null,Version? hostVersion=null,
    IReadOnlyDictionary<string,DesktopPluginUpdateStore>? desktopUpdates=null):IAsyncDisposable, IPluginHotSwapHost
{
    private readonly Version currentHostVersion=hostVersion??new(1,0,0);
    private sealed record Running(IPluginSession Session,CancellationTokenSource Lifetime,PublicHttpGateway Http,PluginStatus Status,VerifiedPluginLoad Load,IDisposable Lease,TrustedPackage Package,PluginManifest Manifest,string PackageRoot);
    private readonly List<Running> sessions=[];
    public List<PluginStatus> Statuses {get;}=[];
    public List<HostedPage> Pages {get;}=[];
    private readonly HashSet<string> disabled=ReadDisabled(storageRoot);
    private readonly HashSet<string> effectiveDisabled=disabledAtStartup is null?ReadDisabled(storageRoot):new(disabledAtStartup);
    private readonly CancellationTokenSource runtimeLifetime=new();
    // 桌面插件会话不再创建调度器；公开后台任务统一注册到 Worker。
    private Task? startup;
    private bool stopped,cancelled;
    public static IReadOnlySet<string> ReadStartupEnablement(string root)=>ReadDisabled(root);
    private static HashSet<string> ReadDisabled(string root)
    {
        var file=Path.Combine(root,"disabled.json");if(!File.Exists(file))return [];
        return JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(file))??throw new InvalidDataException("插件启停配置损坏。");
    }
    public void SetEnabledForNextStart(string id,bool enabled)
    {
        // 配置落盘成功后再更新内存，失败时管理页重新打开也不能显示虚假的待生效状态。
        var updated=new HashSet<string>(disabled);
        if(enabled)updated.Remove(id);else updated.Add(id);
        Directory.CreateDirectory(storageRoot);var path=Path.Combine(storageRoot,"disabled.json");
        File.WriteAllText(path+".tmp",JsonSerializer.Serialize(updated));File.Move(path+".tmp",path,true);
        disabled.Clear();disabled.UnionWith(updated);
    }
    /// <summary>读取下次启动配置，界面不得把待生效设置当成本次会话状态。</summary>
    public bool IsEnabledForNextStart(string id)=>!disabled.Contains(id);
    // 空宿主无需等待在线撤销目录。预装和独立安装共用一次加载前检查。
    public Func<CancellationToken, Task>? BeforeFirstPluginLoadAsync { private get; init; }
    public Action<string, bool, (string Kind, string Operation, string Result, long Milliseconds, int? Rows, int Retries, Guid Request)>? ObservePage { private get; init; }
    public Action<string, string, long, Exception?>? ObserveLoad { private get; init; }

    private sealed class LoadTimer(PluginRuntime host, string id, string phase)
    {
        private long start = System.Diagnostics.Stopwatch.GetTimestamp();
        private string current = phase;
        public void Next(string next, Exception? error = null)
        {
            try { host.ObserveLoad?.Invoke(id, current, (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds, error); }
            catch (Exception) { /* 计时器不能干扰激活或回退。 */ }
            current = next;
            start = System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }
    public Task StartAsync(CancellationToken cancellationToken=default)
    {
        if(startup is not null || stopped)throw new InvalidOperationException("宿主会话不能重复启动。");
        return startup=StartCoreAsync(cancellationToken);
    }
    private async Task StartCoreAsync(CancellationToken external)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(external,runtimeLifetime.Token);var token=linked.Token;
        var timer = new LoadTimer(this, "", "读取插件索引");
        var index=Path.Combine(releaseRoot,"trusted-plugins.json");
        var packages=File.Exists(index)
            ? JsonSerializer.Deserialize<TrustedPackage[]>(await File.ReadAllTextAsync(index,token),PackageVerifier.Json)??[] : [];
        timer.Next("预检预装包");
        var verified=new List<(TrustedPackage Package,PluginManifest Manifest)>();
        // 只并行预检独立安装包。按可信索引顺序合并结果，加载前仍逐包复核并串行启动。
        foreach(var batch in packages.Chunk(3))
        {
            if(token.IsCancellationRequested)return;
            var checks=batch.Select(package=>Task.Run(()=>PackageVerifier.Verify(releaseRoot,package,currentHostVersion),token)).ToArray();
            for(var i=0;i<batch.Length;i++)
            {
                var package=batch[i];
                try {verified.Add((package,await checks[i]));}
                catch(Exception error) {Statuses.Add(new(package.Directory,package.Directory){State=PluginState.Failed,Error=error.GetType().Name,Failure=error});}
            }
        }
        timer.Next("发现独立插件");
        Task? preparation = null;
        Task PrepareAsync() => preparation ??= BeforeFirstPluginLoadAsync?.Invoke(token) ?? Task.CompletedTask;
        if (verified.Count > 0) await PrepareAsync();
        foreach(var group in verified.GroupBy(x=>x.Manifest.Id))
        {if(token.IsCancellationRequested)return;await StartPluginAsync(group.Key,group.First().Manifest.DisplayName,group.ToList(),token);}
        if(desktopUpdates is null)return;
        foreach(var store in desktopUpdates.Values.Where(store=>!verified.Any(x=>x.Manifest.Id==store.Channel.Id)))
        {
            if(token.IsCancellationRequested)return;
            try
            {
                var discovery = new LoadTimer(this, store.Channel.Id, "检查安装选择");
                var selected = store.HasSelectionForThisProcess();
                discovery.Next("");
                if (!selected) continue;
                await PrepareAsync();
                token.ThrowIfCancellationRequested();
                await StartPluginAsync(store.Channel.Id,store.Channel.Name,[],token);
            }
            catch(Exception error) when(error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {Statuses.Add(new(store.Channel.Id,store.Channel.Name){State=PluginState.Failed,Error=error.GetType().Name,Failure=error});}
        }
    }
    private async Task StartPluginAsync(string id,string name,List<(TrustedPackage Package,PluginManifest Manifest)> versions,CancellationToken token)
    {
        var timer = new LoadTimer(this, id, "检查存储与恢复");
        var status=new PluginStatus(id,name){Version=versions.Count==1?versions[0].Manifest.Version:null};Statuses.Add(status);
        IDisposable? lease=null;VerifiedPluginLoad? load=null;IPluginSession? session=null;CancellationTokenSource? lifetime=null;PublicHttpGateway? http=null;
        var layout=new PluginStorageLayout(storageRoot,id);var coordinator=layout.Coordinator;var candidateStarting=false;
        var desktopUpdate=desktopUpdates?.GetValueOrDefault(id);
        TrustedPackage? desktopPackage=null;
        System.Reflection.Assembly? committedGeneration=null;
        try
        {
            if(versions.Select(x=>x.Manifest.Version).Distinct().Count()!=versions.Count)throw new InvalidDataException("同一插件版本重复登记。");
            status.State=PluginState.Verified;if(effectiveDisabled.Contains(id)){status.State=PluginState.Disabled;return;}
            lease=layout.AcquireLease();var journal=coordinator.Read();
            if(journal is {Stage:UpgradeStage.Prepared or UpgradeStage.Snapshotted or UpgradeStage.Migrated})
            {
                // 切换前旧库未被修改，只回退指针并保留快照与候选，不能覆盖原始数据。
                await coordinator.RecoverAsync(new NoVerification(),false,token);journal=coordinator.Read();
            }
            if(journal is {Stage:UpgradeStage.RequiresRecovery})throw new InvalidDataException("候选数据需要受控恢复。");
            var active=coordinator.Active();
            if(journal is {Stage:UpgradeStage.Switched} && active!=journal.Candidate)
            {
                await coordinator.RecoverAsync(new NoVerification(),false,token);journal=coordinator.Read();active=coordinator.Active();
                if(journal?.Stage==UpgradeStage.RequiresRecovery)throw new InvalidDataException("指针与新事实不一致，停止自动恢复。");
            }
            candidateStarting=journal?.Stage==UpgradeStage.Switched;
            timer.Next("选择版本");
            var selected=active is null
                ?versions.Count switch { 0=>default, 1=>versions[0], _=>throw new InvalidDataException("多个预装版本必须有明确的当前版本指针。") }
                :versions.SingleOrDefault(x=>x.Manifest.Version==active.PackageVersion);
            var packageRoot=releaseRoot;
            if (desktopUpdate is not null && journal is null && active is null)
            {
                var bundledVersion=selected.Manifest is { } manifestBaseline ? Version.Parse(manifestBaseline.Version) : new Version(0,0,0);
                TrustedPackage? update=null;
                try {update=desktopUpdate.Select(bundledVersion,out var recovery);status.RecoveryMessage=recovery;}
                catch (Exception error) when (error is InvalidDataException or IOException or JsonException or UnauthorizedAccessException)
                {timer.Next("回退预装版本",error);status.RecoveryMessage="插件更新记录不可用，已加载预装版本。";}
                while (update is not null)
                {
                    timer.Next("校验独立包");
                    try
                    {
                        // 已提交的隔离代次无需加载进默认上下文，但必须重新核对文件、宿主和撤销清单。
                        var resident=VerifiedPluginLoad.FindCommittedGeneration(desktopUpdate.PackageRoot,update);
                        var manifest=await Task.Run(()=>resident is null ? desktopUpdate.VerifySelected(update)
                            : desktopUpdate.VerifyPendingForHotSwap(update),token);
                        if (Version.Parse(manifest.Version)<=bundledVersion) break;
                        desktopPackage=update;
                        committedGeneration=resident;
                        selected=(update,manifest);
                        packageRoot=desktopUpdate.PackageRoot;
                        break;
                    }
                    catch (Exception error) when (error is InvalidDataException or IOException or JsonException or UnauthorizedAccessException)
                    {
                        timer.Next("回退插件版本",error);
                        desktopUpdate.Reject(update,canLoadPreviousInThisProcess:true);
                        status.RecoveryMessage="新版插件校验失败，已恢复上一个可用版本。";
                        update=desktopUpdate.PreviousForThisProcess;
                    }
                }
            }
            timer.Next("检查撤销与存储代次");
            if(selected.Manifest is null)throw new InvalidDataException("没有通过验证的插件安装包。");
            if(desktopUpdate is not null && !desktopUpdate.HasRevocationSnapshot)
                throw new InvalidDataException("无法取得管理员撤销清单且本机没有已验证缓存，已阻止加载桌面插件。");
            if(desktopUpdate?.IsRevoked(selected.Manifest.Version,packageRoot,selected.Package)==true)
                throw new InvalidDataException("当前桌面插件版本已被管理员撤销，已阻止加载。");
            status.Version=selected.Manifest.Version;
            var generation=active?.DbGeneration??"legacy";
            if(active is not null && !File.Exists(layout.Database(generation)))throw new InvalidDataException("当前数据库代次缺失，拒绝创建空库替代。");
            // 在前一个插件加载后重新检查共享程序集，防止预检遗漏延迟出现的冲突。
            if (desktopPackage is null)
            {
                timer.Next("复检预装包");
                await Task.Run(()=>PackageVerifier.Verify(packageRoot,selected.Package,currentHostVersion),token);
            }
            timer.Next("加载程序集");
            load=new(packageRoot,selected.Package,selected.Manifest,committed:committedGeneration);status.State=PluginState.Loaded;
            timer.Next("准备会话资源");
            lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);http=new();var paths=layout.Paths(selected.Manifest.Version,generation,lifetime.Token);
            PluginUpgradeService.MaintenanceParticipant? participant=null;
            if(candidateStarting)
            {
                if(load.Entry is not IPluginStorageMaintenanceEntry maintenanceEntry)throw new InvalidDataException("候选版本缺少存储验证契约。");
                participant=new(layout,maintenanceEntry.CreateStorageMaintenance(paths),selected.Manifest.SchemaVersion);
                await participant.VerifyCandidateAsync(active!,token);
            }
            timer.Next("创建会话");
            session=load.Entry.CreateSession(new PluginContext(id,new PluginJobs(lifetime.Token),paths,http,new Diagnostics((code,_)=>status.Error=code),selected.Manifest.RequestedCapabilities)
                { PageSample = sample => ObservePage?.Invoke(id, status.State != PluginState.Started, sample) });
            timer.Next("启动会话");
            await session.StartAsync(lifetime.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(15),token);token.ThrowIfCancellationRequested();
            timer.Next("注册路由");
            if(session is IPluginWpfSession wpf)
            {
                if(!selected.Manifest.RequestedCapabilities.Contains("navigation"))throw new InvalidDataException("未授予导航能力。");
                var pages=wpf.GetPages();var routes=new HashSet<string>();
                foreach(var page in pages)if(string.IsNullOrWhiteSpace(page.RouteKey) || page.RouteKey.Contains(':') || !routes.Add(page.RouteKey))throw new InvalidDataException("插件路由无效或重复。");
                Pages.AddRange(pages.Select(page=>new HostedPage(id,page)));
                if(desktopPackage is not null && pages.Count==0)throw new InvalidDataException("新版桌面插件缺少导航页面。");
                if((candidateStarting || desktopPackage is not null) && pages.Count>0)
                {
                    if(validatePage is null)throw new InvalidDataException("WPF候选升级必须提供Dispatcher页面验证。");
                    timer.Next("验证页面");
                    foreach(var page in Pages.Where(x=>x.PluginId==id))await validatePage(page,token);
                }
            }
            // 存储核验、会话启动和导航注册全部成功，才允许确认候选版本。
            timer.Next("提交版本");
            if(candidateStarting && await coordinator.RecoverAsync(participant!,true,token)!=UpgradeStage.Committed)throw new InvalidDataException("候选启动确认失败。");
            if(desktopPackage is not null)desktopUpdate!.Confirm(desktopPackage,sideBySide:committedGeneration is not null);
            sessions.Add(new(session,lifetime,http,status,load,lease,selected.Package,selected.Manifest,packageRoot));status.State=PluginState.Started;
            session=null;lifetime=null;http=null;load=null;lease=null;
            timer.Next("");
        }
        catch(Exception error)
        {
            timer.Next("",error);
            Pages.RemoveAll(x=>x.PluginId==id);status.State=PluginState.Failed;status.Error=error.GetType().Name;status.Failure=error;lifetime?.Cancel();
            if(session is not null)
            {
                try {await session.StopAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));}
                catch(Exception) { /* 清理异常不覆盖原始启动原因。 */ }
            }
            if(candidateStarting)
            {
                try
                {
                    var result=await coordinator.RecoverAsync(new NoVerification(),false,CancellationToken.None);
                    status.RecoveryMessage=result==UpgradeStage.RolledBack?"候选启动失败，已回退版本指针；请重新启动应用。":"候选库已有新写入，已保留两份数据，需受控恢复。";
                }
                catch(Exception) {status.RecoveryMessage="升级日志无法恢复，请保留插件数据并检查恢复记录。";}
            }
            if(desktopPackage is not null)
            {
                try
                {
                    desktopUpdate!.Reject(desktopPackage,canLoadPreviousInThisProcess:false);
                    status.RecoveryMessage="新版插件启动失败，已恢复版本选择。请重启 WPF 加载上一个可用版本。";
                }
                catch(Exception) {status.RecoveryMessage="插件更新记录保存失败。请重新启动 WPF；中断的更新会自动回退。";}
            }
            else if(desktopUpdate?.RestartRequired==true)
                status.RecoveryMessage="请重启 WPF 以恢复上一个可用的插件版本。";
        }
        finally {http?.Dispose();lifetime?.Dispose();load?.Dispose();lease?.Dispose();}
    }
    private sealed class NoVerification:IPluginUpgradeParticipant
    {
        // 只用于不确认候选的回退路径，不得伪造数据库核验成功。
        public Task SnapshotAsync(ActiveGeneration value,CancellationToken token)=>throw new NotSupportedException();
        public Task MigrateCandidateAsync(ActiveGeneration value,CancellationToken token)=>throw new NotSupportedException();
        public Task VerifyCandidateAsync(ActiveGeneration value,CancellationToken token)=>throw new NotSupportedException();
    }
    // 仅归属已加载的入口程序集。不能仅凭当前正在显示插件或异常文本吞掉宿主错误。
    public string? IsolateUiFailure(Exception error)
    {
        if (stopped || cancelled || !IsRecoverableUiFailure(error)) return null;
        var assembly = UiFailureOrigin(error);
        var item = sessions.FirstOrDefault(x => x.Load.Entry.GetType().Assembly == assembly);
        if (item is null) return null;
        item.Status.State = PluginState.Failed;
        item.Status.Error = "PluginUiFailure";
        Pages.RemoveAll(page => page.PluginId == item.Status.Id);
        // 会话资源仍由常规退出路径释放，避免在异常栈内卸载正在执行的代码。
        _ = item.Lifetime.CancelAsync();
        return item.Status.Id;
    }

    public static bool IsRecoverableUiFailure(Exception error) =>
        error is not (OutOfMemoryException or AccessViolationException or StackOverflowException
            or System.Runtime.InteropServices.SEHException or System.Threading.ThreadAbortException)
        && (error.InnerException is null || IsRecoverableUiFailure(error.InnerException));

    internal static System.Reflection.Assembly? UiFailureOrigin(Exception error)
    {
        foreach (var frame in new System.Diagnostics.StackTrace(error, false).GetFrames())
        {
            var assembly = frame.GetMethod()?.DeclaringType?.Assembly;
            if (assembly is null || assembly == typeof(object).Assembly ||
                assembly == typeof(Enumerable).Assembly || assembly == typeof(System.Windows.Window).Assembly ||
                assembly == typeof(System.Windows.Media.Visual).Assembly ||
                assembly == typeof(System.Windows.Threading.Dispatcher).Assembly) continue;
            return assembly;
        }
        return null;
    }

    public void Cancel(){if(cancelled)return;cancelled=true;runtimeLifetime.Cancel();Pages.Clear();foreach(var item in sessions)item.Lifetime.Cancel();}
    public async ValueTask DisposeAsync()
    {
        if(stopped)return;stopped=true;Cancel();if(startup is not null){try{await startup;}catch(Exception){ /* 启动失败仍继续清理。 */ }}
        await hotSwapGate.WaitAsync();
        foreach(var item in sessions.AsEnumerable().Reverse())
        {
            item.Status.State=PluginState.Stopping;
            try
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await item.Session.StopAsync(timeout.Token).AsTask().WaitAsync(timeout.Token);
                await item.Session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));item.Status.State=PluginState.Stopped;
            }
            catch(Exception error){item.Status.State=PluginState.Failed;item.Status.Error=error.GetType().Name;}
            finally{item.Http.Dispose();item.Lifetime.Dispose();item.Load.Dispose();item.Lease.Dispose();}
        }
        sessions.Clear();runtimeLifetime.Dispose();hotSwapGate.Release();
    }
}
