using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace CRS.Installer.Core.Transactions;

/// <summary>认证窗口首次渲染后由桌面进程持有。安装器只向内核查询管道属主，不交换消息或凭据。</summary>
[SupportedOSPlatform("windows")]
public static class DesktopReadySignal
{
    private static string Name(int pid) => $"CRS.Desktop.Rendered.v1.{pid}";

    public static IDisposable Publish()
    {
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        using var identity = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            acl.AddAccessRule(new(new SecurityIdentifier(sid, null), PipeAccessRights.Read | PipeAccessRights.Synchronize,
                AccessControlType.Allow));
        // 安装、维护与启动检查可能紧邻发生。预先创建独立实例，让下一次核验
        // 无需等待上一条连接的异步关闭回调。首实例仍须独占名称。
        const int capacity = 4;
        var pipes = new List<NamedPipeServerStream>(capacity);
        var signal = new Signal(pipes);
        try
        {
            for (var i=0; i<capacity; i++)
            {
                var options = PipeOptions.Asynchronous | (i == 0 ? PipeOptions.FirstPipeInstance : PipeOptions.None);
                pipes.Add(NamedPipeServerStreamAcl.Create(Name(Environment.ProcessId), PipeDirection.InOut,
                    capacity, PipeTransmissionMode.Byte, options, 0, 0, acl));
            }
            foreach (var pipe in pipes) _ = ListenAsync(pipe);
            return signal;
        }
        catch { signal.Dispose(); throw; }
    }

    private sealed class Signal(List<NamedPipeServerStream> pipes) : IDisposable
    {
        public void Dispose() { foreach (var pipe in pipes) pipe.Dispose(); }
    }

    private static async Task ListenAsync(NamedPipeServerStream pipe)
    {
        try
        {
            while (true)
            {
                await pipe.WaitForConnectionAsync().ConfigureAwait(false);
                // 管理器只读打开，查完 PID 随即关闭。等待对端关闭后立即复用管道，
                // 避免固定休眠期间错过紧随而来的安装检查。异常占用仍有上限。
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await pipe.ReadAsync(new byte[1], deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                catch (IOException) when (pipe.IsConnected) { }
                pipe.Disconnect();
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException)
        {
            pipe.Dispose();
        }
    }

    public static int? Observe(string executable, DateTimeOffset committedAt)
    {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (process.StartTime.ToUniversalTime() < committedAt.UtcDateTime ||
                        !UpgradeFiles.Equal(process.MainModule?.FileName, executable)) continue;
                    using var client = new NamedPipeClientStream(".", Name(process.Id), PipeDirection.In,
                        PipeOptions.None, TokenImpersonationLevel.Anonymous);
                    client.Connect(250);
                    if (GetNamedPipeServerProcessId(client.SafePipeHandle, out var pid) &&
                        pid == process.Id && !process.HasExited) return process.Id;
                }
                catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException
                    or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            return null;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
