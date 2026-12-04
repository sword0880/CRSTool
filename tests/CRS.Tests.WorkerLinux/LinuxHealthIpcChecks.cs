using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;
using CRS.Worker.Ipc;

[SupportedOSPlatform("linux")]
internal static class LinuxHealthIpcChecks
{
    public static async Task RunAsync(string workspace, CancellationToken token)
    {
        const UnixFileMode privateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var openDirectory = Directory.CreateDirectory(Path.Combine(workspace, "public"), privateDirectory | UnixFileMode.OtherExecute);
        File.SetUnixFileMode(openDirectory.FullName, privateDirectory | UnixFileMode.OtherExecute);
        var privatePath = Directory.CreateDirectory(Path.Combine(workspace, "ipc"), privateDirectory).FullName;
        var alias = Path.Combine(workspace, "alias");
        Directory.CreateSymbolicLink(alias, privatePath);
        var control = new HealthControl();

        await ExpectAsync<UnauthorizedAccessException>(() => new LinuxWorkerHealthServer(openDirectory.FullName, control).RunAsync(token));
        await ExpectAsync<UnauthorizedAccessException>(() => new LinuxWorkerHealthServer(alias, control).RunAsync(token));
        var endpoint = LinuxSocketIdentity.HealthEndpoint(privatePath);
        var socketPath = endpoint.ToString();
        await File.WriteAllTextAsync(socketPath, "已有文件", token);
        await ExpectAsync<SocketException>(() => new LinuxWorkerHealthServer(privatePath, control).RunAsync(token));
        Check(await File.ReadAllTextAsync(socketPath, token) == "已有文件", "监听失败时改写了已有端点文件。");
        File.Delete(socketPath);

        using (var stopping = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var listening = new LinuxWorkerHealthServer(privatePath, control).RunAsync(stopping.Token);
            try
            {
                await ExpectAsync<SocketException>(() => new LinuxWorkerHealthServer(privatePath, control).RunAsync(token));
                Check(File.GetUnixFileMode(socketPath) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "健康 socket 权限不是 0600。");
                using var stalled = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await stalled.ConnectAsync(endpoint, token);
                var health = await new LinuxWorkerHealthClient(privatePath).GetHealthAsync(token);
                Check(health is { Code: "Ok", Health.State: "Running", Payload: null, Plugins.Count: 1 }, "健康查询未返回预期白名单字段。");

                var id = Guid.NewGuid();
                var request = new BackgroundRequest(WorkerProtocol.Version, id, "GetHealth");
                Check((await SendAsync(endpoint, request with { ProtocolVersion = -1 }, token)).Code == "ProtocolMismatch", "不兼容协议版本未被拒绝。");
                Check((await SendAsync(endpoint, request with { Command = "RunNow" }, token)).Code == "Forbidden", "只读端点接受了管理请求。");
                Check((await SendAsync(endpoint, request with { Payload = "unexpected" }, token)).Code == "InvalidRequest", "健康请求接受了业务参数。");
                Check((await SendAsync(endpoint, request with { RequestId = Guid.Empty }, token)).Code == "InvalidRequest", "健康请求接受了空请求 ID。");

                using var malformed = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await malformed.ConnectAsync(endpoint, token);
                using var stream = new NetworkStream(malformed);
                var header = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(header, 4097);
                await stream.WriteAsync(header, token);
                Check(await stream.ReadAsync(new byte[1], token) == 0, "超限帧未被断开。");
                Check((await new LinuxWorkerHealthClient(privatePath).GetHealthAsync(token)).Code == "Ok", "单连接的坏帧中断了端点。");
                Check(control.Calls == 2, "被拒绝的请求进入了 Worker 控制层。");
            }
            finally
            {
                stopping.Cancel();
                await listening.WaitAsync(token);
            }
        }

        // 正常停服后用原路径重绑，并确认客户端拒绝与内核 PID 不一致的健康响应。
        using var wrongProcess = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        wrongProcess.Bind(endpoint);
        wrongProcess.Listen(1);
        var rejected = new LinuxWorkerHealthClient(privatePath).GetHealthAsync(token);
        using (var connection = await wrongProcess.AcceptAsync(token))
        using (var stream = new NetworkStream(connection))
        {
            var request = await Framing.ReadAsync<BackgroundRequest>(stream, token);
            var now = CRS.Timing.BeijingClock.Now;
            await Framing.WriteAsync(stream, new BackgroundResponse(WorkerProtocol.Version, request.RequestId,
                "Ok", new("Running", now, now, -1)), token);
            await ExpectAsync<InvalidDataException>(() => rejected);
        }
        Console.WriteLine("Linux Worker Unix socket 验证通过：路径保护、只读授权、协议限制和对端 PID 校验。");
    }

    private static async Task<BackgroundResponse> SendAsync(UnixDomainSocketEndPoint endpoint, BackgroundRequest request, CancellationToken token)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(endpoint, token);
        using var stream = new NetworkStream(socket);
        await Framing.WriteAsync(stream, request, token);
        return await Framing.ReadAsync<BackgroundResponse>(stream, token);
    }

    private static async Task ExpectAsync<TError>(Func<Task> run) where TError : Exception
    {
        try { await run(); }
        catch (TError) { return; }
        throw new InvalidOperationException($"预期操作以 {typeof(TError).Name} 拒绝。");
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    private sealed class HealthControl : IBackgroundControl
    {
        public int Calls { get; private set; }

        public Task<BackgroundResponse> HandleAsync(BackgroundRequest request, BackgroundCaller caller, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var uid = LinuxSocketIdentity.CurrentUser.ToString(CultureInfo.InvariantCulture);
            Check(!caller.CanManage && caller.Sid == $"uid:{uid}", "Worker 收到了请求方伪造或提权的身份。");
            Calls++;
            var now = CRS.Timing.BeijingClock.Now;
            return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version, request.RequestId, "Ok",
                new("Running", now, now, Environment.ProcessId), Plugins: [new("crs.heartbeat", "Started")], Payload: "仅供测试屏蔽"));
        }
    }
}
