using System.Net.Sockets;
using System.Runtime.Versioning;

namespace CRS.Worker.Ipc;

[SupportedOSPlatform("linux")]
public sealed class LinuxWorkerHealthClient(string runtimeDirectory)
{
    public async Task<BackgroundResponse> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var endpoint = LinuxSocketIdentity.HealthEndpoint(runtimeDirectory);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(LinuxWorkerHealthServer.RequestTimeout);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(endpoint, deadline.Token);
        var peer = LinuxSocketIdentity.ReadPeer(socket);
        if (peer.UserId != LinuxSocketIdentity.CurrentUser)
            throw new UnauthorizedAccessException("Worker 健康端点的对端 UID 不匹配。");

        using var stream = new NetworkStream(socket);
        var request = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), LinuxWorkerHealthServer.GetHealth);
        await Framing.WriteAsync(stream, request, deadline.Token);
        var response = await Framing.ReadAsync<BackgroundResponse>(stream, deadline.Token);
        if (response.ProtocolVersion != WorkerProtocol.Version || response.RequestId != request.RequestId ||
            (response.Code == "Ok" && response.Health?.ProcessId != peer.ProcessId))
            throw new InvalidDataException("Worker 健康响应与请求或对端进程不匹配。");
        return response;
    }
}
