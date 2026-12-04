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
                "Worker 尚未确认管理命令结果。请用原请求 ID 回查。", error);
        }
    }
}
