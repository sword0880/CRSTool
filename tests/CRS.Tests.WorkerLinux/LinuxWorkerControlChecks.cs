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
        // Linux 开放范围来自共用命令登记表。改变开放范围时须有意更新此清单。
        string[] linuxShared =
        [
            "GetJobs", "GetDiagnosticJobs", "GetHistoryJobs", "GetHistory", "GetFilteredHistory", "GetHistoryByDate", "GetTaskActivity",
            "GetExecution", "GetCommand", WorkerProtocol.GetPluginPlanOptions,
            "RunNow", "Pause", "Resume", "ChangeSchedule", "CancelRun", WorkerProtocol.AddPluginPlan,
            "GetEmailSettings", "TestEmailSettings", "GetWebhookSettings", "TestWebhookSettings",
            "GetFutuSettings", "SaveFutuSettings", "TestFutuSettings", "FetchFutuSnapshot",
            "GetFinancialDataSettings", "SaveFinancialDataSettings", "TestFinancialDataSettings", "FetchFinancialData"
        ];
        Check(WorkerCommands.All.Where(x => x.Linux).Select(x => x.Name).ToHashSet(StringComparer.Ordinal).SetEquals(linuxShared),
            "Linux 管理端开放的共用命令与固定清单一致。");
        string[] linuxWrites =
        [
            "RunNow", "CancelRun", "Pause", "Resume", "ChangeSchedule", WorkerProtocol.AddPluginPlan, LinuxWorkerControlPolicy.TestEmailSettings,
            LinuxWorkerControlPolicy.TestWebhookSettings, "SaveFutuSettings", "TestFutuSettings", "FetchFutuSnapshot", "SaveFinancialDataSettings",
            "TestFinancialDataSettings", LinuxXueqiuLoginCommands.Set, LinuxXueqiuLoginCommands.Clear
        ];
        Check(linuxShared.Concat([LinuxXueqiuLoginCommands.Status, LinuxXueqiuLoginCommands.Set, LinuxXueqiuLoginCommands.Clear,
                LinuxWorkerControlPolicy.GetFailureNotices, "GetEtfWatchlist", "GetXueqiuAuthors", "GetXueqiuLeads"])
                .Where(LinuxWorkerControlPolicy.IsMutation).ToHashSet(StringComparer.Ordinal).SetEquals(linuxWrites),
            "Linux 写入语义与固定清单一致。");

        var etf = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "GetEtfWatchlist", Cursor: "f4a1438380024b37ad99fcc434ead318:10");
        Check(LinuxWorkerControlPolicy.Validate(etf, out var etfDispatch) is null &&
            etfDispatch is { Command: "QueryPlugin", PluginId: "crs.national-team" } && etfDispatch.RequestId == etf.RequestId,
            "ETF 配置白名单未保留请求身份。");
        using var etfPayload = JsonDocument.Parse(etfDispatch.Payload!);
        Check(etfPayload.RootElement.GetProperty("Operation").GetString() == "configuration" &&
            etfPayload.RootElement.GetProperty("Offset").GetInt32() == 10 &&
            etfPayload.RootElement.GetProperty("Snapshot").GetString() == "f4a1438380024b37ad99fcc434ead318",
            "ETF 快照分页映射不符。");

        var leads = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "GetXueqiuLeads", Cursor: "25");
        Check(LinuxWorkerControlPolicy.Validate(leads, out var mapped) is null &&
            mapped is { Command: WorkerProtocol.PrivatePluginData, PluginId: "crs.xueqiu-watch" }, "雪球线索白名单映射不符。");
        using var leadPayload = JsonDocument.Parse(mapped.Payload!);
        Check(leadPayload.RootElement.GetProperty("filter").GetProperty("publishedOn").GetString() ==
            CRS.Timing.BeijingClock.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) &&
            leadPayload.RootElement.GetProperty("filter").GetProperty("offset").GetInt32() == 25, "默认日期应为北京时间当天。");
        Check(LinuxWorkerControlPolicy.Validate(leads with { Payload = "all" }, out var all) is null, "显式历史读取被拒。");
        using var allPayload = JsonDocument.Parse(all.Payload!);
        Check(allPayload.RootElement.GetProperty("filter").GetProperty("publishedOn").ValueKind == JsonValueKind.Null, "历史读取意外带有日期。");
        Check(LinuxWorkerControlPolicy.Validate(leads with { Payload = "2026-02-30" }) == "InvalidRequest" &&
            LinuxWorkerControlPolicy.Validate(leads with { Payload = """{"operation":"login-save"}""" }) == "InvalidRequest" &&
            LinuxWorkerControlPolicy.Validate(leads with { PluginId = "crs.national-team" }) == "InvalidRequest" &&
            LinuxWorkerControlPolicy.Validate(leads with { Cursor = "-1" }) == "InvalidRequest" &&
            LinuxWorkerControlPolicy.Validate(etf with { PageSize = 41 }) == "InvalidRequest", "业务白名单接受了越界或写入载荷。");

        var login = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), LinuxXueqiuLoginCommands.Set,
            Payload: "Cookie: xq_a_token=local-fixture+; xq_is_login=1; u=1");
        Check(LinuxWorkerControlPolicy.Validate(login, out var loginDispatch) is null &&
            loginDispatch is { Command: WorkerProtocol.PrivatePluginData, PluginId: "crs.xueqiu-watch" } &&
            loginDispatch.RequestId == login.RequestId, "雪球登录白名单没有限定目标插件和请求身份。");
        using var cookiePayload = JsonDocument.Parse(loginDispatch.Payload!);
        Check(cookiePayload.RootElement.GetProperty("operation").GetString() == "login-save" &&
            cookiePayload.RootElement.GetProperty("login").GetProperty("cookie").GetString() == login.Payload,
            "雪球登录白名单改变了原始凭据或操作。");
        Check(LinuxWorkerControlPolicy.Validate(login with { PluginId = "other" }) == "InvalidRequest" &&
            LinuxWorkerControlPolicy.Validate(login with { Payload = "a\r\nb" }) == "InvalidRequest" &&
            LinuxWorkerControlPolicy.Validate(login with { Payload = new string('a', 2801) }) == "InvalidRequest" &&
            LinuxWorkerControlPolicy.Validate(login with { Command = LinuxXueqiuLoginCommands.Clear }) == "InvalidRequest" &&
            LinuxWorkerControlPolicy.IsMutation(login.Command), "雪球登录白名单接受了额外字段或漏记写入语义。");
        var unsafeReply = new BackgroundResponse(WorkerProtocol.Version, login.RequestId, "Ok",
            Payload: """{"error":"fixture-cookie"}""");
        Check(LinuxXueqiuLoginCommands.FilterReply(login, unsafeReply) is { Code: "InvalidXueqiuLogin", Payload: null } &&
            LinuxXueqiuLoginCommands.FilterReply(login, unsafeReply with { Payload = "{}" }) is { Code: "CommandOutcomeUnknown", Payload: null },
            "雪球登录设置透传了插件错误文本或错误确认了写入。");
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
