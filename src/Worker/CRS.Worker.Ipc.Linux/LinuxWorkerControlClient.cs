using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;

namespace CRS.Worker.Ipc;

[SupportedOSPlatform("linux")]
public sealed class LinuxWorkerControlClient(string runtimeDirectory, uint expectedServiceUser)
{
    public async Task<BackgroundResponse> SendAsync(BackgroundRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (LinuxSocketIdentity.CurrentUser != 0) throw new UnauthorizedAccessException("Worker 管理命令需要本机 root 身份。");
        if (JsonSerializer.SerializeToUtf8Bytes(request).Length > LinuxWorkerControlPolicy.MaximumRequestBytes)
            throw new InvalidDataException("Worker 管理请求超过长度上限。");
        var endpoint = LinuxSocketIdentity.ControlEndpoint(runtimeDirectory, expectedServiceUser);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(endpoint, deadline.Token);
        if (LinuxSocketIdentity.ReadPeer(socket).UserId != expectedServiceUser)
            throw new UnauthorizedAccessException("Worker 管理端点的服务 UID 不符。");

        using var stream = new NetworkStream(socket);
        try
        {
            await Framing.WriteAsync(stream, request, deadline.Token);
            var response = await Framing.ReadAsync<BackgroundResponse>(stream, deadline.Token);
            if (response.ProtocolVersion != WorkerProtocol.Version || response.RequestId != request.RequestId)
                throw new InvalidDataException("Worker 控制响应与请求不匹配。");
            return response;
        }
        catch (Exception error) when (LinuxWorkerControlPolicy.IsMutation(request.Command) &&
            error is (IOException or SocketException or InvalidDataException or OperationCanceledException or JsonException))
        {
            throw new BackgroundServiceException("CommandOutcomeUnknown", request.RequestId, true,
                request.Command switch
                {
                    LinuxWorkerControlPolicy.TestEmailSettings => "Worker 尚未确认测试邮件是否提交，请检查邮件系统后再测试。",
                    LinuxWorkerControlPolicy.TestWebhookSettings => "Worker 尚未确认 Webhook 测试是否提交，请核对渠道后再测试。",
                    var command when LinuxXueqiuLoginCommands.IsWrite(command) => "Worker 尚未确认登录设置结果。请查询当前登录设置状态。",
                    _ => "Worker 尚未确认管理命令结果。请用原请求 ID 回查。"
                }, error);
        }
    }
}
