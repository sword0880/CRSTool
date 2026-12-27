using System.Globalization;
using System.Text.Json;
using CRS.Worker.Ipc;

namespace CRS.Worker.Service.Linux;

internal sealed class LinuxFailureNoticeControl(IBackgroundControl control, ILinuxFailureNoticeReader repository) : IBackgroundControl
{
    public Task<BackgroundResponse> HandleAsync(BackgroundRequest request, BackgroundCaller caller, CancellationToken token)
    {
        if (request.Command != LinuxWorkerControlPolicy.GetFailureNotices) return control.HandleAsync(request, caller, token);
        token.ThrowIfCancellationRequested();
        return Task.FromResult(Read(request, caller));
    }

    private BackgroundResponse Read(BackgroundRequest request, BackgroundCaller caller)
    {
        BackgroundResponse Reply(string code) => new(WorkerProtocol.Version, request.RequestId, code);
        if (!caller.CanManage || caller.Sid != "uid:0") return Reply("Forbidden");
        if (LinuxWorkerControlPolicy.Validate(request) is { } code) return Reply(code);
        try
        {
            long? before = request.Cursor is null ? null : long.Parse(request.Cursor, CultureInfo.InvariantCulture);
            var page = repository.ReadLinuxFailureNotices(before, request.PageSize);
            return new(WorkerProtocol.Version, request.RequestId, "Ok", NextCursor: page.Next?.ToString(CultureInfo.InvariantCulture),
                Payload: JsonSerializer.Serialize(page.Rows));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or FormatException)
        {
            // 损坏或无法读取时显式失败，避免把无法观察的通知队列误报为空。
            return Reply("StorageFault");
        }
    }
}
