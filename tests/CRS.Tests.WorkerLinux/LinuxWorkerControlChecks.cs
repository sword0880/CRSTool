using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using CRS.Worker.Ipc;

internal static class LinuxWorkerControlChecks
{
    internal static void CheckPolicy()
    {
        var run = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "RunNow", "crs.heartbeat", "heartbeat");
        var change = run with { Command = "ChangeSchedule", Cron = "0 * * * * ?", ExpectedRevision = 1 };
        var read = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "GetCommand", RelatedRequestId: run.RequestId);
        Check(LinuxWorkerControlPolicy.Validate(run) is null && LinuxWorkerControlPolicy.Validate(change) is null &&
            LinuxWorkerControlPolicy.Validate(read) is null, "Linux 管理白名单拒绝了已支持的命令。");
        Check(LinuxWorkerControlPolicy.Validate(change with { ExpectedRevision = null }) == "InvalidRequest" &&
            LinuxWorkerControlPolicy.Validate(run with { VpnNode = "unexpected" }) == "InvalidRequest" &&
            LinuxWorkerControlPolicy.Validate(read with { RelatedRequestId = Guid.Empty }) == "InvalidRequest" &&
            LinuxWorkerControlPolicy.Validate(read with { ProtocolVersion = -1 }) == "ProtocolMismatch", "Linux 管理白名单接受了不适用的命令字段。");
        foreach (var command in new[] { "QueryPlugin", WorkerProtocol.PrivatePluginData, WorkerProtocol.SaveVpnSettings, "SaveEmailSettings", "GetHealth", "unknown" })
            Check(LinuxWorkerControlPolicy.Validate(read with { Command = command, RelatedRequestId = null }) == "Forbidden", $"未授权命令通过白名单：{command}");
    }

    [SupportedOSPlatform("linux")]
    internal static async Task RejectServiceUserAsync(string runtime, CancellationToken token)
    {
        var endpoint = LinuxSocketIdentity.ControlEndpoint(runtime, LinuxSocketIdentity.CurrentUser);
        Check(File.GetUnixFileMode(endpoint.ToString()) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "管理 socket 权限不是 0600。");
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        await socket.ConnectAsync(endpoint, deadline.Token);
        // 服务用户拥有路径且能连接，服务端仍应在读取任何请求字节前断开。
        Check(await socket.ReceiveAsync(new byte[1], SocketFlags.None, deadline.Token) == 0, "管理端点为非 root 对端保留了连接。");
    }

    [SupportedOSPlatform("linux")]
    internal static async Task VerifyOperatorAsync(string program, string runtime, BackgroundRequest command, bool restarted, CancellationToken token)
    {
        var serviceUid = LinuxSocketIdentity.CurrentUser;
        var query = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "GetCommand", RelatedRequestId: command.RequestId);
        if (!restarted)
        {
            var jobs = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "GetDiagnosticJobs");
            Check((await InvokeAsync(jobs)) is { Code: "Ok", Jobs: [{ PluginId: "crs.heartbeat", JobId: "heartbeat" }] }, "root 未能查询诊断任务。");
            Check((await InvokeAsync(jobs with { Command = "QueryPlugin" }, expectedExit: 3)).Code == "Forbidden", "管理端点允许任意插件查询。");
            await InvokeAsync(command, expectedExit: 1, uid: serviceUid + 1);
            Check((await InvokeAsync(command)) is { Code: "Accepted", Receipt: not null }, "root 心跳请求未持久受理。");
        }

        string? executionId;
        using (var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(100)))
        {
            while (true)
            {
                var read = await InvokeAsync(query);
                Check(read is { Code: "Ok", Receipt: not null } && read.Receipt.RequestId == command.RequestId, "无法回读 root 管理命令回执。");
                if (read.Receipt is { State: "Completed", Code: "Succeeded", ExecutionId: not null } receipt)
                {
                    executionId = receipt.ExecutionId;
                    break;
                }
                Check(!restarted && read.Receipt?.State != "Completed", "管理命令运行失败或终态在重启后丢失。");
                await poll.WaitForNextTickAsync(token);
            }
        }
        var replay = await InvokeAsync(command);
        Check(replay is { Code: "Succeeded", Receipt.State: "Completed" } && replay.Receipt.ExecutionId == executionId,
            "相同请求 ID 重放未返回原执行回执。");
        Console.WriteLine(restarted ? "Linux root 管理命令重启回读通过。" : "Linux root 管理查询、授权及幂等执行通过。");

        async Task<BackgroundResponse> InvokeAsync(BackgroundRequest request, int expectedExit = 0, uint? uid = null)
        {
            var dotnet = Environment.ProcessPath ?? throw new InvalidOperationException("缺少 dotnet 路径。");
            var start = new ProcessStartInfo("sudo")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[] { "-n", "--", dotnet, program, "--control", runtime, (uid ?? serviceUid).ToString(CultureInfo.InvariantCulture) })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Linux 管理客户端。");
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            var stderr = process.StandardError.ReadToEndAsync(token);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            Check(process.ExitCode == expectedExit, $"Linux 管理客户端退出码 {process.ExitCode}，预期 {expectedExit}。{await stderr}");
            if (expectedExit == 1)
            {
                Check((await stderr).Contains("UnauthorizedAccessException", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(await stdout),
                    "管理客户端未因服务 UID 不符拒绝发送。");
                return new(WorkerProtocol.Version, request.RequestId, "ClientRejected");
            }
            var result = JsonSerializer.Deserialize<BackgroundResponse>(await stdout);
            return result is not null && result.RequestId == request.RequestId ? result : throw new InvalidDataException("管理响应请求 ID 不匹配。");
        }
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }
}
