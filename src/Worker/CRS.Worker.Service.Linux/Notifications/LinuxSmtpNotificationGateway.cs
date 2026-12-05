using CRS.Notifications;
using CRS.Worker.Abstractions;

namespace CRS.Worker.Service.Linux;

internal sealed class LinuxSmtpNotificationGateway(LinuxSmtpConfiguration configuration, IEmailTransport transport)
    : IDisposable
{
    private readonly SemaphoreSlim sending = new(1);
    private readonly EmailSettings settings = configuration.Settings();
    private const string Channel = "email";

    public WorkerEmailSettings Read() => new(settings.Enabled, settings.Host, settings.Port, settings.Security,
        settings.From, settings.Recipients?.ToArray(), settings.UserName, settings.HasPassword);

    public Task<IReadOnlyList<BackgroundNotificationChannel>> NotificationChannelsAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<BackgroundNotificationChannel>>([new(Channel, "邮件", settings.Enabled, settings.Enabled)]);
    }

    public async Task<BackgroundMailResult> TestAsync(Guid requestId, CancellationToken token)
    {
        var result = await SendAsync(new($"test.{requestId:N}@crs.local", "小财牛邮件通知测试", "这是管理员显式触发的 SMTP 测试。"), token);
        return new(result.State, result.Code, result.MessageId);
    }

    public async Task<BackgroundNotificationResult> SendNotificationAsync(string channelId, string profileId,
        BackgroundNotification message, CancellationToken token)
    {
        if (channelId != Channel || profileId != "default")
            return new(channelId, "Disabled", "NotificationChannelUnavailable", message.MessageId);
        var result = await SendAsync(new(message.MessageId + "@crs.local", message.Title, message.Body), token);
        return new(Channel, result.State, result.Code, message.MessageId);
    }

    private async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken token)
    {
        if (!settings.Enabled) return new("Disabled", "EmailNotEnabled");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try { await sending.WaitAsync(deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("Retry", "TimeoutOrCancelled"); }
        try { return await transport.SendAsync(settings, configuration.Password, message, deadline.Token); }
        finally { sending.Release(); }
    }

    public void Dispose() => sending.Dispose();
}
