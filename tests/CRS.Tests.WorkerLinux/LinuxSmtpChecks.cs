using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CRS.Notifications;
using CRS.Worker.Ipc;
using CRS.Worker.PluginHost;
using CRS.Worker.Service;
using CRS.Worker.Service.Linux;

internal static class LinuxSmtpChecks
{
    internal static async Task RunAsync(string workspace, CancellationToken token)
    {
        const string secret = "synthetic-smtp-only";
        const string valid = """
            {"Enabled":true,"Host":"mail.example.invalid","From":"from@example.invalid","Recipients":["to@example.invalid"],
             "UserName":"fixture","Password":"synthetic-smtp-only"}
            """;
        var configuration = await ParseAsync(valid, token);
        if ((await ParseAsync("""{"Enabled":false}""", token)).Enabled)
            throw new InvalidOperationException("停用 SMTP 凭据意外启用了投递。");
        await RejectAsync(valid.Replace("\"Enabled\":true", "\"Security\":\"None\",\"Enabled\":true", StringComparison.Ordinal), token);
        await RejectAsync(valid.Replace(secret, "", StringComparison.Ordinal), token);
        await RejectAsync(valid.Replace("to@example.invalid", "Name <to@example.invalid>", StringComparison.Ordinal), token);
        await RejectClearTextAsync(configuration.Settings(), token);

        using var key = new TestKey();
        using var repository = new EncryptedTaskRepository(Path.Combine(workspace, "linux-smtp.db"), key.Bytes);
        var fixtureId = Guid.NewGuid().ToString("N");
        repository.QueueFailureNotice(fixtureId, "fixture", "collect", "Failed");
        await using var catalog = new BackgroundPluginCatalog();
        await using (var disabled = new BackgroundRuntime(repository, catalog))
        {
            await disabled.StartAsync(token);
            await disabled.ReconcileAsync(token);
        }
        if (repository.NextFailureNotice()?.Id != fixtureId)
            throw new InvalidOperationException("停用邮件的宿主丢失了待处理通知。");
        var transport = new CapturingTransport();
        using var gateway = new LinuxWorkerNotificationGateway(new(configuration, transport), null);
        await using var runtime = new BackgroundRuntime(repository, catalog, notifications: gateway);
        await runtime.StartAsync(token);
        var root = new BackgroundCaller("uid:0", CanManage: true);
        var request = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "GetEmailSettings");
        if ((await runtime.HandleAsync(request, root with { CanManage = false }, token)).Code != "Forbidden" ||
            LinuxWorkerControlPolicy.Validate(request with { Payload = valid }) != "InvalidRequest" ||
            LinuxWorkerControlPolicy.Validate(request with { Command = "SaveEmailSettings" }) != "Forbidden")
            throw new InvalidOperationException("Linux SMTP 设置允许了未经授权的读取或写入。");
        var status = await runtime.HandleAsync(request, root, token);
        if (status is not { Code: "Ok", Payload: { } payload } || payload.Contains(secret, StringComparison.Ordinal))
            throw new InvalidOperationException("SMTP 设置读取失败或泄露了密码。");
        var queued = await transport.FirstDelivery.Task.WaitAsync(token);
        if (queued.MessageId != $"job-failure.{fixtureId}@crs.local" || !queued.Body.Contains("fixture/collect", StringComparison.Ordinal) ||
            queued.Body.Contains(secret, StringComparison.Ordinal))
            throw new InvalidOperationException("Linux SMTP 投递未沿用失败通知的稳定标识和脱敏正文。");
        var test = await runtime.HandleAsync(request with { Command = LinuxWorkerControlPolicy.TestEmailSettings, RequestId = Guid.NewGuid() }, root, token);
        if (test is not { Code: "Ok", Payload: { } result } ||
            JsonSerializer.Deserialize<CRS.Worker.Abstractions.BackgroundMailResult>(result)?.State != "SmtpAccepted")
            throw new InvalidOperationException("测试邮件的传输受理结果未回读。");
        Console.WriteLine("Linux SMTP 通过凭据校验、管理员访问、脱敏和模拟传输队列测试。");
    }

    private static async Task RejectClearTextAsync(EmailSettings settings, CancellationToken token)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var connect = new SmtpEmailTransport().SendAsync(settings with
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Security = "SslOnConnect"
        }, "synthetic-smtp-only", new("fixture@crs.local", "fixture", "fixture"), timeout.Token);
        var accepting = listener.AcceptTcpClientAsync(timeout.Token).AsTask();
        if (await Task.WhenAny(accepting, connect) == connect && !accepting.IsCompletedSuccessfully)
            throw new InvalidOperationException($"未连到回环 SMTP 夹具：{(await connect).Code}。");
        using var plain = await accepting;
        // 假端点只提供明文。真实传输必须在 SMTP 身份验证和邮件提交之前失败。
        await plain.GetStream().WriteAsync("220 fixture.local ESMTP ready\r\n"u8.ToArray(), timeout.Token);
        if (await connect is not { State: "Failed", Code: "TlsVerificationFailed" })
            throw new InvalidOperationException("真正的 SMTP 传输没有拒绝明文端点。");
    }

    private static async Task<LinuxSmtpConfiguration> ParseAsync(string json, CancellationToken token)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await LinuxSmtpConfiguration.ReadAsync(input, token);
    }

    private static async Task RejectAsync(string json, CancellationToken token)
    {
        try { _ = await ParseAsync(json, token); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("接受了无效的 SMTP 凭据。");
    }

    private sealed class CapturingTransport : IEmailTransport
    {
        internal TaskCompletionSource<EmailMessage> FirstDelivery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<EmailSendResult> SendAsync(EmailSettings settings, string password, EmailMessage message, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (settings.Security != "StartTls" || settings.Host != "mail.example.invalid" || password != "synthetic-smtp-only")
                throw new InvalidOperationException("模拟 SMTP 未收到正确的 TLS 及身份配置。");
            FirstDelivery.TrySetResult(message);
            return Task.FromResult(new EmailSendResult("SmtpAccepted", "ServerAccepted", message.MessageId));
        }
    }
}
