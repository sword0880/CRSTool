using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CRS.Notifications;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;
using CRS.Worker.PluginHost;
using CRS.Worker.Service;
using CRS.Worker.Service.Linux;

internal static class LinuxWebhookChecks
{
    internal static async Task RunAsync(string workspace, CancellationToken token)
    {
        const string configuration = """
            {
                "DingTalk":{"Enabled":true,"Token":"fixtureDingToken","SigningSecret":"fixtureDingSignature"},
                "PushPlus":{"Enabled":true,"Token":"fixturePushToken"}
            }
            """;
        var settings = await ReadAsync(configuration, token);
        Require(settings.Enabled && !(await ReadAsync("{}", token)).Enabled, "凭据未正确区分开启和停用。");
        await RejectAsync(configuration.Replace("fixtureDingToken", "fixture&other=1", StringComparison.Ordinal), token);
        await RejectAsync(configuration.Replace("fixtureDingSignature", "", StringComparison.Ordinal), token);
        await RejectAsync(configuration.Replace("\"DingTalk\":", "\"Destination\":", StringComparison.Ordinal), token);

        using var key = new TestKey();
        using var repository = new EncryptedTaskRepository(Path.Combine(workspace, "linux-webhook.db"), key.Bytes);
        await using var catalog = new BackgroundPluginCatalog();
        using var http = new HttpClient(new ProviderResponses());
        using var gateway = new LinuxWorkerNotificationGateway(null, settings, http);
        await using var runtime = new BackgroundRuntime(repository, catalog, notifications: gateway);
        await runtime.StartAsync(token);
        var root = new BackgroundCaller("uid:0", CanManage: true);
        var query = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "GetWebhookSettings", Payload: "dingtalk");
        Require(LinuxWorkerControlPolicy.Validate(query) is null &&
            LinuxWorkerControlPolicy.Validate(query with { Payload = "https://other.invalid" }) == "InvalidRequest" &&
            LinuxWorkerControlPolicy.Validate(query with { Command = "SaveWebhookSettings" }) == "Forbidden" &&
            (await runtime.HandleAsync(query, root with { CanManage = false }, token)).Code == "Forbidden", "Webhook 管理边界不符。");

        var status = await runtime.HandleAsync(query, root, token);
        Require(status is { Code: "Ok", Payload: { } payload } && !payload.Contains("fixtureDing", StringComparison.Ordinal) &&
            JsonSerializer.Deserialize<WorkerWebhookSettings>(payload) is { Enabled: true, HasToken: true, HasSigningSecret: true },
            "Webhook 状态缺失或泄露凭据。");

        var attempt = query with { Command = LinuxWorkerControlPolicy.TestWebhookSettings, RequestId = Guid.NewGuid() };
        Require(LinuxWorkerControlPolicy.IsMutation(attempt.Command), "测试投递未登记外部操作语义。");
        var accepted = await TestAsync(attempt);
        Require(accepted is { State: "Accepted", Code: "ProviderAccepted", ProviderReceipt: null } &&
            accepted.MessageId == $"test.{attempt.RequestId:N}", "钉钉受理错误或伪造了提供商回执。");
        var limited = await TestAsync(attempt with { Payload = "wechat", RequestId = Guid.NewGuid() });
        var waiting = await TestAsync(attempt with { Payload = "wechat", RequestId = Guid.NewGuid() });
        Require(limited is { State: "RetryableFailure", Code: "ProviderRateLimited" } &&
            waiting is { State: "RetryableFailure", Code: "LocalRateLimited" }, "PushPlus 429 没有按渠道冷却。");
        Console.WriteLine("Linux Webhook 通过凭据拒绝、授权、脱敏、模拟提供商受理与 429 冷却检查。");

        async Task<BackgroundNotificationResult> TestAsync(BackgroundRequest request)
        {
            var response = await runtime.HandleAsync(request, root, token);
            Require(response is { Code: "Ok", Payload: not null }, "未取得 Webhook 投递结果。");
            return JsonSerializer.Deserialize<BackgroundNotificationResult>(response.Payload!)!;
        }
    }

    private static async Task<WebhookSettingsStore> ReadAsync(string json, CancellationToken token)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await WebhookSettingsStore.ReadAsync(stream, token);
    }

    private static async Task RejectAsync(string json, CancellationToken token)
    {
        try { _ = await ReadAsync(json, token); }
        catch (Exception error) when (error is JsonException or InvalidDataException) { return; }
        throw new InvalidOperationException("接受了无效的 Webhook 凭据。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ProviderResponses : HttpMessageHandler
    {
        private int pushRequests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request is not { Method: { } method, RequestUri: { Scheme: "https" } address, Content: { } content } || method != HttpMethod.Post)
                throw new InvalidOperationException("Webhook 未使用固定的 HTTPS POST。");
            using var payload = JsonDocument.Parse(await content.ReadAsStringAsync(token));
            if (address.Host == "oapi.dingtalk.com" && address.AbsolutePath == "/robot/send")
            {
                Require(address.Query.Contains("access_token=fixtureDingToken", StringComparison.Ordinal) &&
                    address.Query.Contains("&sign=", StringComparison.Ordinal) && payload.RootElement.GetProperty("msgtype").GetString() == "text",
                    "钉钉请求缺少固定的签名与内容结构。");
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"errcode":0}""") };
            }
            if (address.Host == "www.pushplus.plus" && address.AbsolutePath == "/send")
            {
                Require(Interlocked.Increment(ref pushRequests) == 1 && address.Query.Length == 0 &&
                    payload.RootElement.GetProperty("token").GetString() == "fixturePushToken", "PushPlus 冷却期重复请求或把 token 放进了 URL。");
                var reply = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                reply.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(10));
                return reply;
            }
            throw new InvalidOperationException("使用了未允许的提供商地址。");
        }
    }
}
