using System.Runtime.Versioning;
using System.Security.Cryptography;
using CRS.Notifications;
using CRS.Worker.Ipc;
using CRS.Worker.PluginHost;

namespace CRS.Worker.Service.Linux;

internal enum LinuxWorkerMode { Heartbeat, HeartbeatDiagnostic, OfflineBusiness, ScheduledBusiness }

internal static class LinuxWorkerHost
{
    private const string Heartbeat = "crs.heartbeat";
    private const string HeartbeatJob = "heartbeat";
    private const string NationalTeam = "crs.national-team";
    private const string Xueqiu = "crs.xueqiu-watch";
    internal const string Credential = "worker-sqlcipher.key";
    internal const string Database = "scheduler-linux.db";
    internal const string BusinessTrialDirectory = "offline-business";
    internal const string ScheduledBusinessDirectory = "scheduled-business";

    [SupportedOSPlatform("linux")]
    internal static async Task RunAsync(string stateDirectory, string runtimeDirectory, string credentialDirectory,
        string programDirectory, LinuxWorkerMode mode, CancellationToken cancellationToken)
    {
        if (LinuxSocketIdentity.CurrentUser == 0)
            throw new UnauthorizedAccessException("Worker 需要使用非 root 专用账号。");
        var state = LinuxSocketIdentity.RequirePrivateDirectory(stateDirectory);
        var runtimePath = LinuxSocketIdentity.RequirePrivateDirectory(runtimeDirectory);
        var credentials = LinuxSocketIdentity.RequireCredentialDirectory(credentialDirectory);
        // 凭据目录不得落入可持久化、打包或备份的 Worker 状态树。
        if (Overlaps(state, runtimePath) || Overlaps(state, credentials) || Overlaps(runtimePath, credentials))
            throw new InvalidDataException("Worker 状态、运行和凭据需要独立目录。");

        RejectWindowsState(state);
        var lockPath = Path.Combine(state, "owner.lock");
        StorageSecurity.RejectLinks(lockPath);
        using var ownership = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        RejectWindowsState(state);

        var key = new byte[32];
        try
        {
            var keyPath = Path.Combine(credentials, Credential);
            LinuxSocketIdentity.RequireCredentialFile(keyPath);
            using (var input = new FileStream(keyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length != key.Length) throw new InvalidDataException("Worker 密钥长度错误。");
                input.ReadExactly(key);
            }

            var trust = Path.Combine(programDirectory, "trusted-background-plugins.json");
            var scheduled = mode == LinuxWorkerMode.ScheduledBusiness;
            if (scheduled || mode == LinuxWorkerMode.OfflineBusiness)
            {
                // 业务包不完整时，在创建调度库和业务资料目录前退出。
                await BackgroundPluginCatalog.RequireRegisteredPackagesAsync(trust, [Heartbeat, NationalTeam, Xueqiu], cancellationToken);
            }
            var schedulingState = scheduled ? PrivateChild(state, ScheduledBusinessDirectory) : state;
            var database = GuardDatabasePath(schedulingState, Database);
            using var diagnostics = new ServiceEventLog(schedulingState);
            var runner = CRS.IO.PhysicalPathGuard.RejectLinks(Path.Combine(programDirectory, "Runner", "CRS.Worker.PluginRunner.dll"));
            var dotnet = Environment.ProcessPath;
            if (!File.Exists(runner) || dotnet is null || Path.GetFileName(dotnet) != "dotnet")
                throw new InvalidOperationException("需使用 dotnet 启动具备独立 Runner 的 Worker 发行目录。");
            var containment = LinuxRunnerCgroup.OpenDelegation(FatalStop);
            var plugins = Path.Combine(programDirectory, "Plugins");
            using var sources = scheduled ? OpenSourceBudgets(schedulingState, key) : null;
            var offlineState = mode == LinuxWorkerMode.OfflineBusiness ? PrivateChild(state, BusinessTrialDirectory) : null;
            // Runner 启动会把插件已有的来源退避登记到宿主。离线业务也需要本地预算库，目录独立于调度模式。
            using var offlineSources = offlineState is null ? null : OpenSourceBudgets(offlineState, key);
            using var notifications = scheduled ? await OpenNotificationsAsync(credentials, cancellationToken) : null;
            using var repository = new EncryptedTaskRepository(database, key);
            var financialData = scheduled && sources is not null && Environment.GetEnvironmentVariable("CRS_WORKER_NETWORK")=="online"
                ? new FinancialDataService(repository,sources) : null;
            await using var catalog = new BackgroundPluginCatalog(onUnresponsive: FatalStop,
                processSessions: package => OpenSession(package, package.Id == Heartbeat ? null : OpenBusinessContext(package.Id, schedulingState, sources)));
            await catalog.LoadSingleAsync(plugins, trust, Heartbeat, cancellationToken);
            if (catalog.Statuses is not [{ PluginId: Heartbeat, State: "Started" }] ||
                catalog.Jobs is not [{ PluginId: Heartbeat, Descriptor: { JobId: HeartbeatJob, Diagnostic: true } }])
                throw new InvalidDataException("心跳插件未能通过装载与诊断任务校验。");

            // 离线模式另设目录，业务会话仅参加健康探测。调度模式将已验证的业务任务交给现有运行时。
            await using var business = offlineState is null ? null : new BackgroundPluginCatalog(onUnresponsive: FatalStop,
                processSessions: package => OpenSession(package, OpenBusinessContext(package.Id, offlineState, offlineSources)));
            if (business is not null) await LoadBusinessAsync(business);
            if (scheduled) await LoadBusinessAsync(catalog);

            if (scheduled) BackgroundRuntime.RegisterPausedLinuxDefaults(repository, catalog.Jobs);
            await using var runtime = new BackgroundRuntime(repository, catalog, diagnostics.Write, FatalStop,
                notifications: notifications, sources: sources, financialData: financialData);
            await runtime.StartAsync(cancellationToken);
            if (mode == LinuxWorkerMode.HeartbeatDiagnostic) await RunHeartbeatAsync(runtime, repository, cancellationToken);

            using var serving = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var listeners = new[]
            {
                new LinuxWorkerControlServer(runtimePath, new LinuxFailureNoticeControl(runtime, repository),
                    hasScheduledBusiness: scheduled).RunAsync(serving.Token),
                new LinuxWorkerHealthServer(runtimePath, business is null ? runtime : new BusinessTrialHealth(runtime, business)).RunAsync(serving.Token)
            };
            var firstExit = Task.WhenAny(listeners);
            try
            {
                if (firstExit.IsCompleted) await RequireListeningAsync();
                Console.WriteLine("CRS_WORKER_LINUX_STARTED");
                using var reconcile = new PeriodicTimer(TimeSpan.FromSeconds(30));
                while (!serving.IsCancellationRequested)
                {
                    var tick = reconcile.WaitForNextTickAsync(serving.Token).AsTask();
                    if (await Task.WhenAny(tick, firstExit) == firstExit) await RequireListeningAsync();
                    if (!await tick) break;
                    await runtime.ReconcileAsync(serving.Token);
                }
            }
            finally
            {
                serving.Cancel();
                await Task.WhenAll(listeners);
            }

            async Task RequireListeningAsync()
            {
                await await firstExit;
                serving.Token.ThrowIfCancellationRequested();
                throw new IOException("Worker 本机监听意外退出。");
            }

            IsolatedPluginSession OpenSession(TrustedPackage package, WorkerPluginContext? context = null) =>
                new(plugins, trust, package, () => containment.Prepare(dotnet, runner, browserProcessTree: false),
                    context, diagnostics.Write);

            WorkerPluginContext OpenBusinessContext(string pluginId, string data, SourceBudgetRegistry? budgets)
            {
                var context = new WorkerPluginContext(pluginId, data, key, sources: budgets, financialData: data==schedulingState?financialData:null);
                StorageSecurity.RejectLinks(Path.Combine(context.DataDirectory, "runner.lock"));
                return context;
            }

            async Task LoadBusinessAsync(BackgroundPluginCatalog target)
            {
                await target.LoadSingleAsync(plugins, trust, NationalTeam, cancellationToken);
                await target.LoadSingleAsync(plugins, trust, Xueqiu, cancellationToken);
                var statuses = target.Statuses.Where(plugin => plugin.PluginId != Heartbeat).ToArray();
                if (statuses is not [{ PluginId: NationalTeam, State: "Started" }, { PluginId: Xueqiu, State: "Started" }] ||
                    !target.SupportsQueries(NationalTeam) || !target.SupportsPrivateData(Xueqiu))
                {
                    // 启动失败时健康端点尚未监听，只输出受信插件的固定状态和错误分类。
                    foreach (var status in statuses)
                        Console.Error.WriteLine($"CRS_WORKER_LINUX_PLUGIN_START:{status.PluginId}:{status.State}:{status.ErrorCode}");
                    throw new InvalidDataException("Linux 业务插件未能通过装载与数据能力校验。");
                }
            }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    [SupportedOSPlatform("linux")]
    private static async Task<LinuxWorkerNotificationGateway?> OpenNotificationsAsync(string credentialDirectory, CancellationToken token)
    {
        var loadSmtp = Environment.GetEnvironmentVariable("CRS_WORKER_SMTP") == "systemd";
        var loadWebhook = Environment.GetEnvironmentVariable("CRS_WORKER_WEBHOOK") == "systemd";
        if (!loadSmtp && !loadWebhook) return null;
        if (Environment.GetEnvironmentVariable("CRS_WORKER_NETWORK") != "online")
            throw new InvalidDataException("外部通知配置需要显式选择主机网络。");
        LinuxSmtpConfiguration? smtp = null;
        WebhookSettingsStore? webhooks = null;
        if (loadSmtp)
        {
            await using var input = OpenCredential(LinuxSmtpConfiguration.CredentialName);
            smtp = await LinuxSmtpConfiguration.ReadAsync(input, token);
        }
        if (loadWebhook)
        {
            await using var input = OpenCredential(WebhookSettingsStore.CredentialName);
            webhooks = await WebhookSettingsStore.ReadAsync(input, token);
        }
        // 未启用时不接通投递器，让旧机与当前的待处理通知留在原队列。
        if (smtp?.Enabled != true && webhooks?.Enabled != true) return null;
        return new(smtp is { Enabled: true } ? new(smtp, new SmtpEmailTransport()) : null, webhooks);

        FileStream OpenCredential(string name)
        {
            var path = Path.Combine(credentialDirectory, name);
            LinuxSocketIdentity.RequireCredentialFile(path);
            return File.OpenRead(path);
        }
    }

    [SupportedOSPlatform("linux")]
    private static string PrivateChild(string state, string name)
    {
        var path = Path.Combine(state, name);
        StorageSecurity.RejectLinks(path);
        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var directory = LinuxSocketIdentity.RequirePrivateDirectory(path);
        RejectWindowsState(directory);
        return directory;
    }

    private static void RejectWindowsState(string state)
    {
        var pendingRestore = Path.Combine(state, WindowsSnapshotStaging.PendingMarker);
        StorageSecurity.RejectLinks(pendingRestore);
        if (Path.Exists(pendingRestore)) throw new InvalidDataException("暂存的历史资料需要单独激活。");
        if (Path.Exists(Path.Combine(state, "service-key.dpapi")) || Path.Exists(Path.Combine(state, "scheduler-config.db")) ||
            Path.Exists(Path.Combine(state, "maintenance", "upgrade.json")))
            throw new InvalidDataException("试运行入口拒绝打开待迁移的 Windows Worker 状态。");
    }

    private static string GuardDatabasePath(string state, string name)
    {
        var path = Path.Combine(state, name);
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) StorageSecurity.RejectLinks(path + suffix);
        return path;
    }

    private static SourceBudgetRegistry OpenSourceBudgets(string state, byte[] key)
    {
        GuardDatabasePath(state, "source-budgets.db");
        return new SourceBudgetRegistry(new SqliteSourceBudgetStore(state, key));
    }

    private sealed class BusinessTrialHealth(BackgroundRuntime runtime, BackgroundPluginCatalog business) : IBackgroundControl
    {
        public async Task<BackgroundResponse> HandleAsync(BackgroundRequest request, BackgroundCaller caller, CancellationToken token)
        {
            var report = await runtime.HandleAsync(request, caller, token);
            if (report is not { Health: { } health, Plugins: { } plugins }) return report;

            var businessStatuses = business.Statuses;
            if (health.State == "Running" && businessStatuses.Any(plugin => plugin.State != "Started"))
                health = health with { State = "Degraded" };
            return report with { Health = health, Plugins = [.. plugins, .. businessStatuses] };
        }
    }

    private static async Task RunHeartbeatAsync(BackgroundRuntime runtime, ITaskRepository repository, CancellationToken cancellationToken)
    {
        const string caller = "linux-startup-diagnostic";
        var requestId = Guid.NewGuid();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var response = await runtime.HandleAsync(new(WorkerProtocol.Version, requestId, "RunNow", Heartbeat, HeartbeatJob),
            new(caller, CanManage: true), deadline.Token);
        if (response.Code != "Accepted") throw new InvalidOperationException("后台拒绝心跳诊断。");
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while (await poll.WaitForNextTickAsync(deadline.Token))
        {
            if (repository.FindCommand(requestId, caller) is not { State: "Completed" } completed) continue;
            if (completed.Code != "Succeeded") throw new InvalidOperationException("心跳诊断执行失败。");
            Console.WriteLine("CRS_WORKER_LINUX_HEARTBEAT_OK");
            return;
        }
    }

    private static void FatalStop() => Environment.Exit(2); // 不合作的插件仍在运行时不能释放其正在使用的状态。

    private static bool Overlaps(string first, string second) => first == second ||
        first.StartsWith(second + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
        second.StartsWith(first + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}
