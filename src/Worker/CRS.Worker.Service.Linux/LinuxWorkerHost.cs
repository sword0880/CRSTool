using System.Runtime.Versioning;
using System.Security.Cryptography;
using CRS.Worker.Ipc;
using CRS.Worker.PluginHost;

namespace CRS.Worker.Service.Linux;

[SupportedOSPlatform("linux")]
internal static class LinuxWorkerHost
{
    private const string Heartbeat = "crs.heartbeat";
    private const string HeartbeatJob = "heartbeat";
    internal const string Credential = "worker-sqlcipher.key";
    internal const string Database = "scheduler-linux.db";

    internal static async Task RunAsync(string stateDirectory, string runtimeDirectory, string credentialDirectory,
        string programDirectory, bool runHeartbeat, CancellationToken cancellationToken)
    {
        if (LinuxSocketIdentity.CurrentUser == 0)
            throw new UnauthorizedAccessException("Worker 需要使用非 root 专用账号。");
        var state = LinuxSocketIdentity.RequirePrivateDirectory(stateDirectory);
        var runtimePath = LinuxSocketIdentity.RequirePrivateDirectory(runtimeDirectory);
        var credentials = LinuxSocketIdentity.RequirePrivateDirectory(credentialDirectory, allowReadOnly: true);
        // 凭据目录不得落入可持久化、打包或备份的 Worker 状态树。
        if (Overlaps(state, runtimePath) || Overlaps(state, credentials) || Overlaps(runtimePath, credentials))
            throw new InvalidDataException("Worker 状态、运行和凭据需要独立目录。");

        var lockPath = Path.Combine(state, "owner.lock");
        StorageSecurity.RejectLinks(lockPath);
        using var ownership = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (Path.Exists(Path.Combine(state, "service-key.dpapi")) || Path.Exists(Path.Combine(state, "scheduler-config.db")) ||
            Path.Exists(Path.Combine(state, "maintenance", "upgrade.json")))
            throw new InvalidDataException("试运行入口拒绝打开待迁移的 Windows Worker 状态。");

        var database = Path.Combine(state, Database);
        foreach (var path in new[] { database, database + "-wal", database + "-shm", database + "-journal" })
            StorageSecurity.RejectLinks(path);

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

            using var diagnostics = new ServiceEventLog(state);
            var runner = CRS.IO.PhysicalPathGuard.RejectLinks(Path.Combine(programDirectory, "Runner", "CRS.Worker.PluginRunner.dll"));
            var dotnet = Environment.ProcessPath;
            if (!File.Exists(runner) || dotnet is null || Path.GetFileName(dotnet) != "dotnet")
                throw new InvalidOperationException("需使用 dotnet 启动具备独立 Runner 的 Worker 发行目录。");
            var containment = LinuxRunnerCgroup.OpenDelegation(FatalStop);
            var plugins = Path.Combine(programDirectory, "Plugins");
            var trust = Path.Combine(programDirectory, "trusted-background-plugins.json");
            // 首轮使用无网络心跳验收隔离。宿主核对插件包，由子进程实际加载和执行。
            await using var catalog = new BackgroundPluginCatalog(onUnresponsive: FatalStop,
                processSessions: package => new IsolatedPluginSession(plugins, trust, package,
                    () => containment.Prepare(dotnet, runner, browserProcessTree: false), diagnostic: diagnostics.Write));
            await catalog.LoadSingleAsync(plugins, trust, Heartbeat, cancellationToken);
            if (catalog.Statuses is not [{ PluginId: Heartbeat, State: "Started" }] ||
                catalog.Jobs is not [{ PluginId: Heartbeat, Descriptor: { JobId: HeartbeatJob, Diagnostic: true } }])
                throw new InvalidDataException("心跳插件未能通过装载与诊断任务校验。");

            using var repository = new EncryptedTaskRepository(database, key);
            await using var runtime = new BackgroundRuntime(repository, catalog, diagnostics.Write, FatalStop);
            await runtime.StartAsync(cancellationToken);
            if (runHeartbeat) await RunHeartbeatAsync(runtime, repository, cancellationToken);

            using var serving = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var listeners = new[]
            {
                new LinuxWorkerControlServer(runtimePath, runtime).RunAsync(serving.Token),
                new LinuxWorkerHealthServer(runtimePath, runtime).RunAsync(serving.Token)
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
        }
        finally { CryptographicOperations.ZeroMemory(key); }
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
