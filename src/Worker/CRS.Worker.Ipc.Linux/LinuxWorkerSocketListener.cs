using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;

namespace CRS.Worker.Ipc;

[SupportedOSPlatform("linux")]
internal static class LinuxWorkerSocketListener
{
    internal static async Task RunAsync(UnixDomainSocketEndPoint endpoint, int capacity,
        Func<Socket, CancellationToken, Task> handle, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        // bind 遇到同名文件立即失败。不能清理可能属于另一活动实例的端点。
        listener.Bind(endpoint);
        File.SetUnixFileMode(endpoint.ToString(), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        listener.Listen(capacity * 2);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var loops = Enumerable.Range(0, capacity).Select(_ => AcceptAsync()).ToArray();
        await Task.WhenAll(loops);

        async Task AcceptAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptAsync(stop.Token);
                    try { await handle(client, stop.Token); }
                    catch (Exception error) when (error is IOException or SocketException or UnauthorizedAccessException or
                        InvalidDataException or OperationCanceledException or JsonException)
                    {
                        // 畸形帧、单连接超时和断开只影响对应连接。
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { stop.Cancel(); }
        }
    }
}
