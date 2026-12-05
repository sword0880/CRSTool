using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;

namespace CRS.Worker.Ipc;

/// <summary>独立管理端点仅接受内核确认的本机 root，并将稳定请求 ID 交给现有持久命令处理器。</summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxWorkerControlServer(string runtimeDirectory, IBackgroundControl control, bool hasScheduledBusiness = false)
{
    private static readonly BackgroundCaller Administrator = new("uid:0", CanManage: true);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var endpoint = LinuxSocketIdentity.ControlEndpoint(runtimeDirectory, LinuxSocketIdentity.CurrentUser);
        await LinuxWorkerSocketListener.RunAsync(endpoint, 2, HandleAsync, cancellationToken);
    }

    private async Task HandleAsync(Socket client, CancellationToken token)
    {
        if (LinuxSocketIdentity.ReadPeer(client).UserId != 0) return;
        using var stream = new NetworkStream(client);
        BackgroundRequest request;
        using (var reading = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            reading.CancelAfter(TimeSpan.FromSeconds(5));
            request = await Framing.ReadAsync<BackgroundRequest>(stream, reading.Token, LinuxWorkerControlPolicy.MaximumRequestBytes);
        }
        var validation = LinuxWorkerControlPolicy.Validate(request, out var dispatch);
        var login = LinuxXueqiuLoginCommands.Handles(request.Command);
        if (login && !hasScheduledBusiness) validation ??= "Forbidden";
        var mutation = LinuxWorkerControlPolicy.IsMutation(request.Command);
        var response = validation is null ? await DispatchAsync(dispatch, mutation, token) : Reply(request, validation);
        if (login && validation is null) response = LinuxXueqiuLoginCommands.FilterReply(request, response);

        using var replying = CancellationTokenSource.CreateLinkedTokenSource(token);
        replying.CancelAfter(TimeSpan.FromSeconds(3));
        try { await Framing.WriteAsync(stream, response, replying.Token); }
        catch (InvalidDataException)
        {
            // 帧长度检查发生在写首字节之前。写请求可能已经受理，保留原 ID 供回查。
            var code = mutation ? "CommandOutcomeUnknown" : "PayloadTooLarge";
            await Framing.WriteAsync(stream, Reply(request, code), replying.Token);
        }
    }

    private async Task<BackgroundResponse> DispatchAsync(BackgroundRequest request, bool mutation, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var failed = mutation ? "CommandOutcomeUnknown" : "RequestFailed";
        try
        {
            var response = await control.HandleAsync(request, Administrator, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            // 审计抛出存储故障时，原运行时可能已先提交写请求。
            if (mutation && response.Code == "StorageFault") return Reply(request, failed);
            return response.RequestId == request.RequestId && response.ProtocolVersion == WorkerProtocol.Version
                ? response : Reply(request, failed);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Reply(request, failed); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
        { return Reply(request, failed); }
    }

    private static BackgroundResponse Reply(BackgroundRequest request, string code) => new(WorkerProtocol.Version, request.RequestId, code);
}
