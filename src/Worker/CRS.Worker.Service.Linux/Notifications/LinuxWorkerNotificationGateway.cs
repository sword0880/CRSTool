using CRS.Notifications;
using CRS.Worker.Abstractions;

namespace CRS.Worker.Service.Linux;

internal sealed class LinuxWorkerNotificationGateway(LinuxSmtpNotificationGateway? smtp, WebhookSettingsStore? webhooks,
    HttpClient? webhookClient = null) : IWorkerNotificationGateway, IDisposable
{
    private readonly NotificationDispatcher dispatcher = new(webhooks is null ? [] :
        [new DingTalkNotificationChannel(webhooks, webhookClient), new PushPlusNotificationChannel(webhooks, webhookClient)]);

    public WorkerEmailSettings Read() => smtp?.Read() ?? new();

    public WorkerEmailSettings Save(WorkerEmailUpdate update) => throw new InvalidDataException("邮件配置由 systemd 凭据提供。");

    public Task<BackgroundMailResult> TestAsync(Guid requestId, CancellationToken token) => smtp?.TestAsync(requestId, token) ??
        Task.FromResult(new BackgroundMailResult("Disabled", "EmailNotEnabled"));

    public WorkerWebhookSettings ReadWebhook(string id)
    {
        var status = webhooks?.Read(id) ?? new(id);
        return new(status.ChannelId, status.Enabled, status.HasToken, status.HasSigningSecret, status.Revision);
    }

    public WorkerWebhookSettings SaveWebhook(WorkerWebhookUpdate update) => throw new InvalidDataException("Webhook 配置由 systemd 凭据提供。");

    public Task<BackgroundNotificationResult> TestWebhookAsync(string id, Guid requestId, CancellationToken token) =>
        SendNotificationAsync(id, "default", new($"test.{requestId:N}", "小财牛通知测试", "这是管理员显式触发的 Webhook 测试。", "SystemTest"), token);

    public async Task<IReadOnlyList<BackgroundNotificationChannel>> NotificationChannelsAsync(CancellationToken token)
    {
        var email = smtp is null ? [] : await smtp.NotificationChannelsAsync(token);
        var status = await dispatcher.StatusAsync("default", token);
        return [.. email, .. dispatcher.Descriptors.Join(status, entry => entry.Id, entry => entry.ChannelId,
            (entry, value) => new BackgroundNotificationChannel(entry.Id, entry.Name, value.Enabled, value.Configured))];
    }

    public async Task<BackgroundNotificationResult> SendNotificationAsync(string channelId, string profileId,
        BackgroundNotification message, CancellationToken token)
    {
        if (channelId == "email" && smtp is not null)
            return await smtp.SendNotificationAsync(channelId, profileId, message, token);
        var result = await dispatcher.SendAsync(channelId, profileId,
            new(message.MessageId, message.Title, message.Body, message.Category, message.Attributes), token);
        return new(result.ChannelId, result.State.ToString(), result.Code, result.MessageId, result.ProviderReceipt);
    }

    public void Dispose() => smtp?.Dispose();
}
