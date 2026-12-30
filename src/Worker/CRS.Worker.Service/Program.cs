using System.Security.Cryptography;
using CRS.Worker.Ipc;
using CRS.Worker.PluginHost;
using CRS.Worker.Service;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;

if (args is ["--probe-cold-recovery", _] or ["--export-cold-recovery", _, _, "--confirm"])
{
    try
    {
        var probe = args.Length == 2;
        var bundle = probe ? Guid.Empty : Guid.ParseExact(args[2], "D");
        if (!probe && !Console.IsInputRedirected) throw new ArgumentException("恢复秘密必须通过二进制标准输入提供。");
        using var secret = probe ? null : Console.OpenStandardInput();
        var result = await WindowsRecoveryPipe.RunClientAsync(BackgroundPipeServer.DefaultPipeName, args[1], bundle,
            secret, verifyService: true, CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(result));
    }
    catch (Exception error)
    {
        Console.Error.WriteLine("CRS_COLD_RECOVERY_UNCONFIRMED:" + error.GetType().Name);
        Environment.ExitCode = 3;
    }
    return;
}

// 安装器以应用健康确认启动完成；探测模式只读管道，不占用数据目录租约。
if(args is ["--diagnostic-heartbeat"])
{
    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var response=await new BackgroundPipeClient().SendAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"RunNow","crs.heartbeat","heartbeat"),deadline.Token);
    Console.WriteLine(JsonSerializer.Serialize(response));Environment.ExitCode=response.Code=="Accepted"?0:3;return;
}
if (args is ["--health-probe"] or ["--pause-auto-cleanup"])
{
    try
    {
        var pause = args[0] == "--pause-auto-cleanup";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(pause ? 15 : 4));
        var response = await new BackgroundPipeClient().QueryAsync(pause ? "PauseAutoCleanup" : "GetHealth", deadline.Token);
        Console.WriteLine(JsonSerializer.Serialize(response)); Environment.ExitCode = response.Code == "Ok" && (pause || response.Health?.State == "Running") ? 0 : 3;
    }
    catch (Exception error) { Console.Error.WriteLine("CRS_WORKER_PROBE_FAILED:" + error.GetType().Name); Environment.ExitCode = 3; }
    return;
}

// 安装模式固定 ProgramData 和管道；控制台隔离参数只能显式启用，避免 SCM 错配两个服务共享库。
var console = args.Contains("--console", StringComparer.Ordinal);
string Option(string name, string fallback)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
}
var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CRS", "Background");
var plugins = Path.Combine(AppContext.BaseDirectory, "Plugins");
var pipe = BackgroundPipeServer.DefaultPipeName;
var trust = Path.Combine(AppContext.BaseDirectory, "trusted-background-plugins.json");
if (console)
{
    data = Path.GetFullPath(Option("--data", data));
    plugins = Path.GetFullPath(Option("--plugins", plugins));
    pipe = Option("--pipe", pipe);
    // 仅隔离控制台允许选择测试信任索引，正式 SCM 模式始终使用程序目录发行索引。
    trust = Path.GetFullPath(Option("--trust", trust));
}
else if (args.Length != 0) throw new ArgumentException("服务安装模式不接受自定义路径或身份参数。");
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [], ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddWindowsService(options => options.ServiceName = "CRSBackgroundService");
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton(new ServiceLocations(data, plugins, pipe, trust, console));
builder.Services.AddSingleton<IWorkerStorageProvider>(new SqlCipherWorkerStorage("scheduler-config.db", StorageSecurity.RejectLinks));
builder.Services.AddHostedService<ServiceWorker>();
try { await builder.Build().RunAsync(); }
catch (Exception error)
{
    // 仅记录分类，非零退出使 SCM 恢复策略生效；不输出密钥或第三方异常消息。
    Console.Error.WriteLine("CRS_BACKGROUND_FATAL:" + error.GetType().Name); Environment.ExitCode = 1;
}

namespace CRS.Worker.Service
{
    public sealed record ServiceLocations(string Data, string Plugins, string Pipe, string Trust, bool Console);
    /// <summary>托管服务只组合无界面组件；数据库和插件在 Quartz 停止后释放。</summary>
    internal sealed class ServiceWorker(IWorkerStorageProvider storage, ServiceLocations locations, ILogger<ServiceWorker> logger, IHostApplicationLifetime lifetime) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var startup = System.Diagnostics.Stopwatch.StartNew();
            byte[]? key = null;
            Task warmup = Task.CompletedTask;
            try
            {
                // 先由Generic Host接入SCM，再扫描完整权限树；大备份不能耗尽SCM的30秒接入期限。
                // 权限检查仍先于租约、密钥和数据库打开，独占租约持续覆盖整个服务会话。
                StorageSecurity.Prepare(locations.Data,locations.Console,stoppingToken);
                var permissionsMs = startup.ElapsedMilliseconds;
                using var ownership=new FileStream(Path.Combine(locations.Data,"owner.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
                if (!locations.Console && await RetainedDataRecoveryProbe.TryRunAsync(storage, locations.Data, AppContext.BaseDirectory,
                    locations.Plugins, locations.Trust, stoppingToken)) return;
                if (WindowsRecoveryMode.Read(locations.Data, AppContext.BaseDirectory) is { } recovery)
                {
                    // 普通调度、插件和业务管道尚未打开。备份会按维护顺序重新取得两个租约。
                    ownership.Dispose();
                    var workRoot = Path.Combine(Path.GetDirectoryName(locations.Data)!, WindowsRecoveryMode.DirectoryName);
                    var host = new WindowsRecoveryPipe(locations.Pipe, locations.Data, AppContext.BaseDirectory, workRoot,
                        recovery.SourceReleaseSha256, locations.Console, lifetime.StopApplication);
                    await host.RunAsync(stoppingToken);
                    return;
                }
                // 在Generic Host已接入SCM后核验较大的快照，仍先于密钥、迁移及插件打开。
                // 未解决状态非零停止；候选先持久标记风险，不能凭未观察到写入自动回退。
                // 驱动准备与快照核验、权限复查重叠，不向后台任务传递业务路径和密钥。
                warmup = storage.PrepareDriverAsync(stoppingToken);
                var upgrade=new WorkerUpgradeJournal(locations.Data);
                var verifyStart = startup.ElapsedMilliseconds;
                upgrade.BeforeStorageOpen(AppContext.BaseDirectory, stoppingToken);
                var upgradeMs = startup.ElapsedMilliseconds;
                key = upgrade.Read() is{Stage:"Starting"}?ServiceKey.OpenExisting(locations.Data):ServiceKey.Open(locations.Data);
                StorageSecurity.Validate(locations.Data, locations.Console,stoppingToken); // 新建密钥也须满足数据树权限策略。
                // 只在内存中记录固定阶段的累计毫秒，避免持有迁移事务时同步写日志。
                var storageTimes = new List<(string Phase, long Elapsed)>
                {
                    ("PermissionsChecked", permissionsMs),
                    ("UpgradeCheckBegin", verifyStart),
                    ("UpgradeChecked", upgradeMs)
                };
                void Measure(string phase)
                {
                    lock (storageTimes) storageTimes.Add((phase, startup.ElapsedMilliseconds));
                }
                Measure("KeyAndAclReady");
                await WorkerStorageMigrations.RunAsync(AppContext.BaseDirectory,locations.Data,locations.Plugins,locations.Trust,upgrade,key,stoppingToken);
                Measure("MigrationsReady");
                await warmup;
                Measure("StorageDriverReady");
                // 三个独立 Runner 各有标准输出和错误流读取。只调整小型宿主进程的线程池下限，
                // 保留原有更高设置、任务并行上限、两个启动槽和每个插件的超时限制。
                ThreadPool.GetMinThreads(out var workers, out var io);
                if (workers < 8) ThreadPool.SetMinThreads(8, io);
                using var diagnostics = new ServiceEventLog(locations.Data);
                await using var preparing = new SupervisedStartup(locations.Plugins, locations.Trust,
                    () => {try{diagnostics.Write("PluginUnresponsive","service","CancellationGraceExceeded");}finally{Environment.Exit(2);}},
                    (plugin,phase,code)=>diagnostics.Write("PluginLifecycle",plugin,phase+"."+code), stoppingToken);
                // 两个核上同时散列发行文件会挤占两库解锁所需的 CPU。先让主库完成连接，
                // 新建库仍可以在首次写入期间核验。没有阶段提示时由 ActivateAsync 兜底。
                var limited = Environment.ProcessorCount <= 2;
                if (!limited) preparing.BeginVerification();
                var stores = await WorkerStorageSelection.OpenAsync(storage, locations.Data, key,
                    StorageSecurity.RejectLinks, phase =>
                    {
                        Measure(phase);
                        if (limited && phase == "SchedulerConnected") preparing.BeginVerification();
                    }, stoppingToken);
                using var repository = stores.Local;
                using var remoteTasks = stores.Remote;
                using var sources = new SourceBudgetRegistry(stores.Budgets);
                Measure("BudgetsReady");
                // 公共通知组件在组合根装配，宿主不包含SMTP实现或业务风险规则。
                var email=new CRS.Notifications.EmailNotificationService(locations.Data);
                var webhooks=new CRS.Notifications.WebhookSettingsStore(locations.Data);
                var dispatcher=new CRS.Notifications.NotificationDispatcher([new CRS.Notifications.EmailNotificationChannel(email),
                    new CRS.Notifications.DingTalkNotificationChannel(webhooks),new CRS.Notifications.PushPlusNotificationChannel(webhooks)]);
                var notifications=new WorkerNotificationGateway(email,dispatcher,webhooks);
                Measure("NotificationsReady");
                void Record(string phase, long elapsed) => diagnostics.Write("Startup", "service",
                    FormattableString.Invariant($"{phase}.ElapsedMs={elapsed}"));
                void StartupPhase(string phase) => Record(phase, startup.ElapsedMilliseconds);
                foreach (var item in storageTimes) Record(item.Phase, item.Elapsed);
                var financialData = new FinancialDataService(repository,sources,dataRoot:locations.Data);
                StartupPhase("StorageReady");
                await using var catalog = await preparing.ActivateAsync(package => new IsolatedPluginSession(
                    Path.Combine(AppContext.BaseDirectory,"Runner","CRS.Worker.PluginRunner.exe"),locations.Plugins,locations.Trust,package,
                    new WorkerPluginContext(package.Id,locations.Data,key,notifications,sources,financialData),
                    (plugin,phase,code)=>diagnostics.Write("PluginLifecycle",plugin,phase+"."+code)));
                StartupPhase("PluginsReady");
                await using var cleanup=new WorkerDataCleanup(locations.Data,null,new WorkerLogSettingsStore(locations.Data,key));
                cleanup.InitializeTasks(diagnostics.Write);
                var annualRates = new WorkerAnnualExchangeRates(repository, locations.Data, key);
                using var vpn = new WorkerVpn(locations.Data, Path.Combine(AppContext.BaseDirectory, "Mihomo", "mihomo.exe"), key);
                // Only installed Windows Worker hosts discover official Windows plugin releases.
                // Isolated test/console sessions never contact GitHub.
                var pluginUpdates = locations.Console ? null : new WorkerPluginUpdateMonitor();
                var pluginActivation = pluginUpdates is null ? null : new WorkerAutomaticPluginActivation(
                    locations.Data, AppContext.BaseDirectory, pluginUpdates, diagnostics.Write);
                var runtime = new BackgroundRuntime(remoteTasks ?? repository, catalog, diagnostics.Write, lifetime.StopApplication,
                    executionSettings: WorkerExecutionSettings.Read(locations.Data),notifications:notifications,sources:sources,cleanup:cleanup,
                    documentInbox:new WorkerDocumentInbox(locations.Data),annualRates:annualRates,financialData:financialData) { Vpn = vpn, PluginUpdateMonitor = pluginUpdates, PluginActivation = pluginActivation };
                Task? pipeTask = null;
                Task? pluginUpdateTask = null;
                Task? pluginActivationTask = null;
                using var listeners = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var securityTask=StorageSecurity.MonitorAsync(locations.Data,locations.Console,
                    count=>diagnostics.Write("StorageCapacityWarning","service","Entries="+count),listeners.Token,
                    frequency:null,budget:StorageScanBudget.Default,
                    completed:scan=>diagnostics.Write("StorageSecurityScanCompleted","service",
                        FormattableString.Invariant($"Entries={scan.Entries};ElapsedMs={scan.Elapsed.TotalMilliseconds:F0};ActiveMs={scan.Active.TotalMilliseconds:F0};PausedMs={scan.Paused.TotalMilliseconds:F0}")));
                try
                {
                    await runtime.StartAsync(stoppingToken);
                    new WorkerUpgradeJournal(locations.Data).MarkHealthy(AppContext.BaseDirectory,catalog.Statuses,catalog.ExpectedPlugins);
                    diagnostics.Write("Started", "service", "Running");
                    if (pluginUpdates is not null)
                        pluginUpdateTask = pluginUpdates.RunAsync(locations.Data, AppContext.BaseDirectory, locations.Trust, catalog.ExpectedPlugins,
                            diagnostics.Write, listeners.Token);
                    pipeTask = new BackgroundPipeServer(runtime, locations.Pipe,
                        diagnostic:(command,code)=>diagnostics.Write("PipeRequestFailed",command,code)).RunAsync(listeners.Token);
                    StartupPhase("PipeListener");
                    logger.LogInformation("CRS 后台服务已启动，加载 {Count} 个后台任务。", catalog.Jobs.Count);
                    pluginActivationTask = pluginActivation?.RunAsync(runtime, listeners.Token);
                    using var interval = new PeriodicTimer(TimeSpan.FromSeconds(30));
                    while (true)
                    {
                        var tick = interval.WaitForNextTickAsync(stoppingToken).AsTask();
                        var completed = await Task.WhenAny(tick, pipeTask, securityTask);
                        // 巡检发现权限故障时立即进入停止路径，不再等待下一次30秒协调。
                        if (completed != tick)
                        {
                            await completed;
                            throw new IOException("后台监听或权限巡检意外结束。");
                        }
                        if (!await tick) break;
                        await runtime.ReconcileAsync(stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
                finally
                {
                    listeners.Cancel();
                    diagnostics.Write("Stopping", "service", "Maintenance");
                    try
                    {
                        if (pipeTask is not null) try { await pipeTask; } catch (OperationCanceledException) { }
                        try{await securityTask;}catch(OperationCanceledException) when(listeners.IsCancellationRequested){}
                        if (pluginUpdateTask is not null)
                            try { await pluginUpdateTask; } catch (OperationCanceledException) when (listeners.IsCancellationRequested) { }
                        if (pluginActivationTask is not null)
                            try { await pluginActivationTask; } catch (OperationCanceledException) when (listeners.IsCancellationRequested) { }
                    }
                    finally
                    {
                        try { await runtime.DisposeAsync(); }
                        catch (OperationCanceledException)
                        {
                            // 不合作的插件超时后必须终止进程，不能释放仍被使用的数据库后继续运行。
                            logger.LogCritical("后台任务未在停止期限内结束，进程终止以保护存储。");
                            Environment.Exit(2);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                logger.LogCritical("后台服务失败，类别 {Category}。", error.GetType().Name);
                Environment.ExitCode = 1; lifetime.StopApplication();
            }
            finally
            {
                if (key is not null) CryptographicOperations.ZeroMemory(key);
                // 早期退出仍等待驱动准备结束，保留升级保护或 ACL 检查的原始故障。
                if (!warmup.IsCompletedSuccessfully)
                    try { await warmup; } catch (Exception) when (warmup.IsFaulted || warmup.IsCanceled) { }
            }
        }
    }
}
