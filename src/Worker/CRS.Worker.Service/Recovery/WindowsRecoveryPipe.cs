using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using CRS.Common.Integrity;
using CRS.Worker.Ipc;

namespace CRS.Worker.Service;

/// <summary>独立的本机管理管道。该宿主仅在普通 Worker 已停写且持久维护标记有效时启动。</summary>
internal sealed class WindowsRecoveryPipe(string pipeName, string source, string program, string workRoot,
    string sourceRelease, bool console, Action auditFault)
{
    internal const string Suffix = ".cold-recovery";
    private const int Version = 1;
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromMinutes(15);

    internal sealed record Request(int Format, Guid RequestId, string Operation, Guid BundleId, string SourceReleaseSha256);
    internal sealed record Confirmation(Guid RequestId, Guid BundleId, string ManifestSha256, byte[] Challenge, bool ExplicitlyConfirmed);
    internal sealed record Reply(Guid RequestId, string Code, Guid BundleId, string? ManifestSha256 = null,
        byte[]? Challenge = null, string? FileName = null);

    internal async Task RunAsync(CancellationToken token)
    {
        StorageSecurity.Validate(workRoot, console, token);
        using var pipe = CreatePipe(pipeName, console);
        while (!token.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(token);
            try { await HandleAsync(pipe, token); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                ArgumentException or CryptographicException or JsonException or OperationCanceledException or
                RecoveryExportRefusedException or Microsoft.Data.Sqlite.SqliteException or System.ComponentModel.Win32Exception)
            {
                // 不回显路径、凭据或底层异常；客户端以请求标识区分拒绝和确认结果未知。
            }
            finally { pipe.Disconnect(); }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        Request request;
        using (var reading = Deadline(token, TimeSpan.FromSeconds(5)))
            request = await Framing.ReadAsync<Request>(pipe, reading.Token, maxBytes: 1024);
        var caller = ReadAdministrator(pipe);
        if (request.Format != Version || request.RequestId == Guid.Empty || !ContentFingerprint.IsSha256Hex(request.SourceReleaseSha256) ||
            !string.Equals(request.SourceReleaseSha256, sourceRelease, StringComparison.OrdinalIgnoreCase))
        {
            await SendFinalAsync(pipe, new(request.RequestId, "InvalidRequest", request.BundleId), token);
            return;
        }
        if (request.Operation == "Status" && request.BundleId == Guid.Empty)
        {
            await SendFinalAsync(pipe, new(request.RequestId, "Ready", request.BundleId), token);
            return;
        }
        if (request.Operation != "Prepare" || request.BundleId == Guid.Empty)
        {
            await SendFinalAsync(pipe, new(request.RequestId, "InvalidRequest", request.BundleId), token);
            return;
        }

        using var operation = Deadline(token, OperationTimeout);
        using var export = await ColdSnapshotExport.PrepareAsync(caller, request.RequestId, request.BundleId, source, program,
            sourceRelease, workRoot, console, auditFault, operation.Token);
        var challenge = export.CopyChallenge();
        try { await SendAsync(pipe, new(request.RequestId, "Prepared", request.BundleId, export.ManifestSha256, challenge), token); }
        finally { CryptographicOperations.ZeroMemory(challenge); }

        var secret = new byte[32];
        Confirmation? confirm = null;
        try
        {
            using (var approval = Deadline(operation.Token, RecoveryExportSession.Lifetime))
            {
                confirm = await Framing.ReadAsync<Confirmation>(pipe, approval.Token, maxBytes: 1024);
                if (confirm.Challenge is not { Length: 32 } || !ContentFingerprint.IsSha256Hex(confirm.ManifestSha256))
                    throw new InvalidDataException("冷备确认格式无效。");
                await pipe.ReadExactlyAsync(secret, approval.Token);
            }
            var path = export.Confirm(caller, confirm.RequestId, confirm.BundleId, Convert.FromHexString(confirm.ManifestSha256),
                confirm.Challenge, secret, confirm.ExplicitlyConfirmed, operation.Token);
            await SendFinalAsync(pipe, new(confirm.RequestId, "Published", request.BundleId, export.ManifestSha256,
                FileName: Path.GetFileName(path)), token);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            if (confirm?.Challenge is { } proof) CryptographicOperations.ZeroMemory(proof);
        }
    }

    internal static async Task<Reply> RunClientAsync(string pipeName, string release, Guid bundle, Stream? secretInput,
        bool verifyService, CancellationToken token)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("冷备需要已提升的本机管理员。");
        if (!ContentFingerprint.IsSha256Hex(release) || (bundle == Guid.Empty) != (secretInput is null))
            throw new ArgumentException("恢复包标识、源发行或恢复秘密入口无效。");

        using var operation = Deadline(token, OperationTimeout + TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeClientStream(".", pipeName + Suffix, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Impersonation, HandleInheritability.None);
        using (var connecting = Deadline(operation.Token, TimeSpan.FromSeconds(3)))
            await pipe.ConnectAsync(connecting.Token);
        if (verifyService) PipeServerIdentity.Verify(pipe);

        var request = new Request(Version, Guid.NewGuid(), secretInput is null ? "Status" : "Prepare", bundle, release);
        await Framing.WriteAsync(pipe, request, operation.Token);
        var reply = await Framing.ReadAsync<Reply>(pipe, operation.Token, maxBytes: 1024);
        try
        {
            if (reply.RequestId != request.RequestId || reply.BundleId != bundle || reply.Code != (secretInput is null ? "Ready" : "Prepared"))
                throw new InvalidDataException("冷备维护入口未确认请求。");
            if (secretInput is null) return reply;
            if (reply.Challenge is not { Length: 32 } || !ContentFingerprint.IsSha256Hex(reply.ManifestSha256))
                throw new InvalidDataException("冷备维护准备回执无效。");

            var secret = new byte[32];
            var extra = new byte[1];
            try
            {
                using var approval = Deadline(operation.Token, RecoveryExportSession.Lifetime);
                await secretInput.ReadExactlyAsync(secret, approval.Token);
                if (await secretInput.ReadAsync(extra, approval.Token) != 0) throw new InvalidDataException("恢复秘密长度无效。");
                var confirm = new Confirmation(Guid.NewGuid(), bundle, reply.ManifestSha256!, reply.Challenge, ExplicitlyConfirmed: true);
                await Framing.WriteAsync(pipe, confirm, approval.Token);
                await pipe.WriteAsync(secret, approval.Token);
                await pipe.FlushAsync(approval.Token);
                var result = await Framing.ReadAsync<Reply>(pipe, operation.Token, maxBytes: 1024);
                if (result.Code != "Published" || result.RequestId != confirm.RequestId || result.BundleId != bundle ||
                    result.ManifestSha256 != reply.ManifestSha256 || result.FileName != bundle.ToString("N") + WindowsSnapshotTransfer.Extension)
                    throw new InvalidDataException("冷备发布结果未确认。");
                return result;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
                CryptographicOperations.ZeroMemory(extra);
            }
        }
        finally { if (reply.Challenge is { } proof) CryptographicOperations.ZeroMemory(proof); }
    }

    private static BackgroundCaller ReadAdministrator(NamedPipeServerStream pipe)
    {
        BackgroundCaller? caller = null;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent(true) ?? throw new UnauthorizedAccessException();
            var principal = new WindowsPrincipal(identity);
            if (!identity.IsAuthenticated || identity.ImpersonationLevel < TokenImpersonationLevel.Impersonation ||
                principal.IsInRole(new SecurityIdentifier(WellKnownSidType.NetworkSid, null)) ||
                !principal.IsInRole(WindowsBuiltInRole.Administrator) || identity.User is not { } user)
                throw new UnauthorizedAccessException();
            caller = new BackgroundCaller(user.Value, CanManage: true);
        });
        return caller ?? throw new UnauthorizedAccessException();
    }

    private static NamedPipeServerStream CreatePipe(string name, bool console)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(identity.User!);
        var service = console ? identity.User! :
            (SecurityIdentifier)new NTAccount("NT SERVICE", "CRSBackgroundService").Translate(typeof(SecurityIdentifier));
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        foreach (var sid in new[] { service, new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null) })
            acl.AddAccessRule(new(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name + Suffix, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, acl);
    }

    private static async Task SendAsync(NamedPipeServerStream pipe, Reply response, CancellationToken token)
    {
        using var writing = Deadline(token, TimeSpan.FromSeconds(5));
        await Framing.WriteAsync(pipe, response, writing.Token);
    }

    private static async Task SendFinalAsync(NamedPipeServerStream pipe, Reply response, CancellationToken token)
    {
        await SendAsync(pipe, response, token);
        // Windows 断开管道会丢弃未读回执。客户端读完即关闭，服务端有界等待后再断开。
        using var consumed = Deadline(token, TimeSpan.FromSeconds(5));
        try { await pipe.ReadExactlyAsync(new byte[1], consumed.Token); }
        catch (EndOfStreamException) { }
    }

    private static CancellationTokenSource Deadline(CancellationToken token, TimeSpan duration)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(duration);
        return deadline;
    }
}
