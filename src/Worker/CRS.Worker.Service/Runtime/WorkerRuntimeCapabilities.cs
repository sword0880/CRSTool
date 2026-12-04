using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;

namespace CRS.Worker.Service;

public interface IWorkerNotificationGateway : IBackgroundNotificationContext
{
    WorkerEmailSettings Read();
    WorkerEmailSettings Save(WorkerEmailUpdate update);
    Task<BackgroundMailResult> TestAsync(Guid requestId, CancellationToken token);
    WorkerWebhookSettings ReadWebhook(string id);
    WorkerWebhookSettings SaveWebhook(WorkerWebhookUpdate update);
    Task<BackgroundNotificationResult> TestWebhookAsync(string id, Guid requestId, CancellationToken token);
}

internal interface IWorkerVpn
{
    Task<VpnSettingsStatus> SettingsAsync(string sid, bool admin, string? update, bool refresh, CancellationToken token, bool showAddress = false);
    Task<VpnProxyAccess> OpenAsync(string node, string? sid, bool admin, CancellationToken token);
}

internal class WorkerVpnException(string code) : Exception(code)
{
    internal string Code => Message;
}

internal static class VpnNode
{
    internal const string Group = "crs-selected-node";

    internal static bool IsValid(string node) =>
        node.Length is > 0 and <= 256 && !string.IsNullOrWhiteSpace(node) && !node.Any(char.IsControl) &&
        node is not ("DIRECT" or "REJECT" or "PASS" or "COMPATIBLE" or Group) &&
        VpnSubscriptionDetail.Parse(node) is null;
}
