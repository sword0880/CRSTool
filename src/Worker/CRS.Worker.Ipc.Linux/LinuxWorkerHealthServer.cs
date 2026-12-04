using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;

namespace CRS.Worker.Ipc;

/// <summary>同一服务 UID 的本机健康探测入口，只接受无参数的 GetHealth。</summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxWorkerHealthServer(string runtimeDirectory, IBackgroundControl control)
{
    internal const string GetHealth = "GetHealth";
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private const int ConcurrentConnections = 4;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var endpoint = LinuxSocketIdentity.HealthEndpoint(runtimeDirectory);
        var owner = LinuxSocketIdentity.CurrentUser;
        await LinuxWorkerSocketListener.RunAsync(endpoint, ConcurrentConnections,
            (client, token) => HandleAsync(client, owner, token), cancellationToken);
    }

    private async Task HandleAsync(Socket client, uint owner, CancellationToken cancellationToken)
    {
        var peer = LinuxSocketIdentity.ReadPeer(client);
        if (peer.UserId != owner) return;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestTimeout);
        using var stream = new NetworkStream(client);
        var request = await Framing.ReadAsync<BackgroundRequest>(stream, deadline.Token, maxBytes: 4096);
        var response = new BackgroundResponse(WorkerProtocol.Version, request.RequestId, "InvalidRequest");
        if (request.ProtocolVersion != WorkerProtocol.Version)
            response = response with { Code = "ProtocolMismatch" };
        else if (request.Command != GetHealth)
            response = response with { Code = "Forbidden" };
        else if (request.RequestId != Guid.Empty && request == new BackgroundRequest(WorkerProtocol.Version, request.RequestId, GetHealth))
        {
            var caller = new BackgroundCaller($"uid:{peer.UserId.ToString(CultureInfo.InvariantCulture)}", CanManage: false);
            var health = await control.HandleAsync(request, caller, deadline.Token);
            // 仅转发健康和插件状态字段。响应即使来自内部装配，也必须属于本次调用和当前进程。
            response = health.ProtocolVersion == WorkerProtocol.Version && health.RequestId == request.RequestId &&
                health.Code == "Ok" && health.Health?.ProcessId == Environment.ProcessId
                ? new(WorkerProtocol.Version, request.RequestId, "Ok", health.Health, Plugins: health.Plugins)
                : response with { Code = "RequestFailed" };
        }

        await Framing.WriteAsync(stream, response, deadline.Token);
    }
}
