using System.Net.Sockets;
using System.Runtime.Versioning;
using CRS.Worker.Ipc;
using CRS.Worker.Service;
using CRS.Worker.Service.Linux;

[SupportedOSPlatform("linux")]
internal static class LinuxWorkerHostChecks
{
    internal static async Task RunAsync(string workspace, string? packagePath, CancellationToken token)
    {
        var runner = Directory.CreateDirectory(Path.Combine(workspace, "Runner"));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Runner")))
            File.Copy(file, Path.Combine(runner.FullName, Path.GetFileName(file)));
        var state = Private("state");
        var runtime = Private("run");
        var credentials = Private("credentials");
        var database = Path.Combine(state, LinuxWorkerHost.Database);
        var credential = Path.Combine(credentials, LinuxWorkerHost.Credential);
        try
        {
            await LinuxWorkerHost.RunAsync(state, runtime, Private("state/nested-credentials"), workspace, LinuxWorkerMode.Heartbeat, token);
            throw new InvalidOperationException("Worker 允许在持久状态目录内读取凭据。");
        }
        catch (InvalidDataException) when (!File.Exists(database)) { }

        try
        {
            await LinuxWorkerHost.RunAsync(state, runtime, credentials, workspace, LinuxWorkerMode.Heartbeat, token);
            throw new InvalidOperationException("缺少服务密钥时 Worker 启动成功。");
        }
        catch (UnauthorizedAccessException) when (!File.Exists(database)) { }

        using var key = new TestKey();
        await File.WriteAllBytesAsync(credential, key.Bytes, token);
        File.SetUnixFileMode(credential, UnixFileMode.UserRead);
        var operatorProgram = packagePath is null ? null : Path.Combine(packagePath, "CRS.Worker.Service.Linux.dll");
        var command = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "RunNow", "crs.heartbeat", "heartbeat");
        var expectedCount = operatorProgram is null ? 1 : 2;
        await StartAndStopAsync(runHeartbeat: true);
        VerifyHistory();
        await StartAndStopAsync(runHeartbeat: false);
        VerifyHistory();
        Console.WriteLine("Linux Worker 宿主验证通过：专用目录、缺钥拒绝、健康探测、独占状态、心跳持久化及重启回读。");

        var incompleteState = Private("incomplete-business");
        try
        {
            await LinuxWorkerHost.RunAsync(incompleteState, runtime, credentials, workspace, LinuxWorkerMode.OfflineBusiness, token);
            throw new InvalidOperationException("缺少业务包的宿主宣告离线试运行就绪。");
        }
        catch (InvalidDataException) when (!File.Exists(Path.Combine(incompleteState, LinuxWorkerHost.Database))) { }

        if (packagePath is not null)
        {
            await StartAndStopAsync(runHeartbeat: false, businessRelease: packagePath);
            await StartAndStopAsync(runHeartbeat: false, businessRelease: packagePath);
            VerifyHistory();
            using var opened = new EncryptedTaskRepository(database, key.Bytes);
            if (opened.Plans().Any(plan => plan.PluginId != "crs.heartbeat"))
                throw new InvalidOperationException("离线业务插件注册了调度计划。");
            var offlineBudgets = Path.Combine(state, LinuxWorkerHost.BusinessTrialDirectory, "source-budgets.db");
            if (!File.Exists(offlineBudgets) || File.Exists(Path.Combine(state, "source-budgets.db")) ||
                File.Exists(Path.Combine(state, LinuxWorkerHost.ScheduledBusinessDirectory, "source-budgets.db")))
                throw new InvalidOperationException("离线业务的来源退避没有使用独立资料目录。");
            var data = Path.Combine(state, LinuxWorkerHost.BusinessTrialDirectory, "plugins");
            if (!File.Exists(Path.Combine(data, "crs.national-team", "data", "market.db")) ||
                !File.Exists(Path.Combine(data, "crs.xueqiu-watch", "opinions.db")))
                throw new InvalidOperationException("业务插件没有在试运行目录初始化自己的库。");
            Console.WriteLine("Linux Worker 业务试运行验证通过：真实 Runner、健康探测、独立资料、重启及业务调度隔离。");
        }

        void VerifyHistory()
        {
            using var opened = new EncryptedTaskRepository(database, key.Bytes);
            var history = opened.History();
            if (history.Count != expectedCount || history.Any(row => row is not { PluginId: "crs.heartbeat", JobId: "heartbeat", Result: "Succeeded" }) ||
                opened.PendingRuns().Count != 0)
                throw new InvalidOperationException("Linux 宿主诊断记录缺失、重复或未执行完成。");
        }

        string Private(string name) => Directory.CreateDirectory(Path.Combine(workspace, name),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;

        async Task StartAndStopAsync(bool runHeartbeat, string? businessRelease = null)
        {
            string[] expected = businessRelease is null ? ["crs.heartbeat"] : ["crs.heartbeat", "crs.national-team", "crs.xueqiu-watch"];
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var mode = businessRelease is not null ? LinuxWorkerMode.OfflineBusiness :
                runHeartbeat ? LinuxWorkerMode.HeartbeatDiagnostic : LinuxWorkerMode.Heartbeat;
            var running = LinuxWorkerHost.RunAsync(state, runtime, credentials, businessRelease ?? workspace, mode, stop.Token);
            try
            {
                var probe = new LinuxWorkerHealthClient(runtime);
                while (true)
                {
                    if (running.IsCompleted) await running;
                    try
                    {
                        var report = await probe.GetHealthAsync(token);
                        if (report is not { Code: "Ok", Health.State: "Running", Plugins: { } plugins } ||
                            !plugins.Select(plugin => plugin.PluginId).SequenceEqual(expected) ||
                            plugins.Any(plugin => plugin.State != "Started"))
                            throw new InvalidOperationException("Linux 健康探测与宿主实际插件状态不一致。");
                        break;
                    }
                    catch (SocketException) { await Task.Delay(30, token); }
                }

                await LinuxWorkerControlChecks.RejectServiceUserAsync(runtime, token);
                if (operatorProgram is not null && businessRelease is null)
                    await LinuxWorkerControlChecks.VerifyOperatorAsync(operatorProgram, runtime, command, restarted: !runHeartbeat, token);

                using var second = CancellationTokenSource.CreateLinkedTokenSource(token);
                second.CancelAfter(TimeSpan.FromSeconds(1));
                try
                {
                    await LinuxWorkerHost.RunAsync(state, Private("run-second"), credentials, workspace, LinuxWorkerMode.Heartbeat, second.Token);
                    throw new InvalidOperationException("第二实例获取了同一 Worker 状态目录。");
                }
                catch (IOException) { }
            }
            finally
            {
                stop.Cancel();
                try { await running.WaitAsync(token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
        }
    }
}
