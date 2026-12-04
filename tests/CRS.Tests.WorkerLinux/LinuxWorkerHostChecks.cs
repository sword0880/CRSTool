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
            await LinuxWorkerHost.RunAsync(state, runtime, Private("state/nested-credentials"), workspace, false, token);
            throw new InvalidOperationException("Worker 允许在持久状态目录内读取凭据。");
        }
        catch (InvalidDataException) when (!File.Exists(database)) { }

        try
        {
            await LinuxWorkerHost.RunAsync(state, runtime, credentials, workspace, runHeartbeat: false, token);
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

        async Task StartAndStopAsync(bool runHeartbeat)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var running = LinuxWorkerHost.RunAsync(state, runtime, credentials, workspace, runHeartbeat, stop.Token);
            try
            {
                var probe = new LinuxWorkerHealthClient(runtime);
                while (true)
                {
                    if (running.IsCompleted) await running;
                    try
                    {
                        var report = await probe.GetHealthAsync(token);
                        if (report is not { Code: "Ok", Health.State: "Running", Plugins: [{ PluginId: "crs.heartbeat", State: "Started" }] })
                            throw new InvalidOperationException("Linux 健康探测与宿主实际插件状态不一致。");
                        break;
                    }
                    catch (SocketException) { await Task.Delay(30, token); }
                }

                await LinuxWorkerControlChecks.RejectServiceUserAsync(runtime, token);
                if (operatorProgram is not null)
                    await LinuxWorkerControlChecks.VerifyOperatorAsync(operatorProgram, runtime, command, restarted: !runHeartbeat, token);

                using var second = CancellationTokenSource.CreateLinkedTokenSource(token);
                second.CancelAfter(TimeSpan.FromSeconds(1));
                try
                {
                    await LinuxWorkerHost.RunAsync(state, Private("run-second"), credentials, workspace, false, second.Token);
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
