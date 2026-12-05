using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CRS.Notifications;

/// <summary>Linux 适配现有渠道的只读配置端口，凭据由 systemd 解封到服务专用目录。</summary>
public sealed class WebhookSettingsStore
{
    internal const string CredentialName = "crs-worker-trial.webhook";
    private const int MaximumBytes = 16384;
    private static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private readonly Stored dingtalk;
    private readonly Stored wechat;

    private WebhookSettingsStore(CredentialPayload payload)
    {
        dingtalk = OpenChannel("dingtalk", payload.DingTalk, requiresSignature: true);
        wechat = OpenChannel("wechat", payload.PushPlus, requiresSignature: false);
    }

    internal bool Enabled => dingtalk.Settings.Enabled || wechat.Settings.Enabled;

    public WebhookSettings Read(string id) => Open(id).Settings;

    internal Stored Open(string id) => id switch
    {
        "dingtalk" => dingtalk,
        "wechat" => wechat,
        _ => throw new InvalidDataException("未知通知渠道。")
    };

    internal static async Task<WebhookSettingsStore> ReadAsync(Stream input, CancellationToken token)
    {
        var buffer = new byte[MaximumBytes + 1];
        try
        {
            var length = await input.ReadAtLeastAsync(buffer, buffer.Length, false, token);
            if (length == buffer.Length) throw new InvalidDataException("Webhook 凭据长度超限。");
            var payload = JsonSerializer.Deserialize<CredentialPayload>(buffer.AsSpan(0, length), Json) ??
                throw new InvalidDataException("Webhook 凭据为空。");
            return new(payload);
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static Stored OpenChannel(string id, CredentialChannel? channel, bool requiresSignature)
    {
        if (channel is null) return new(new(id), "", "");
        if (!Safe(channel.Token) || !Safe(channel.SigningSecret) || !requiresSignature && channel.SigningSecret.Length != 0 ||
            channel.Enabled && (channel.Token.Length == 0 || requiresSignature && channel.SigningSecret.Length == 0))
            throw new InvalidDataException("Webhook Token 或加签配置无效。");
        return new(new(id, channel.Enabled, channel.Token.Length != 0, channel.SigningSecret.Length != 0), channel.Token, channel.SigningSecret);

        // 和既有通道一致，凭据只能是受支持的 Token 字段，不能影响固定 URL 的查询参数边界。
        static bool Safe(string? value) => value is { Length: <= 512 } && value.All(char.IsAsciiLetterOrDigit);
    }

    internal sealed record Stored(WebhookSettings Settings, string Token, string SigningSecret)
    {
        public override string ToString() => "Stored { Credentials=[已隐藏] }";
    }

    private sealed class CredentialPayload
    {
        public CredentialChannel? DingTalk { get; init; }
        public CredentialChannel? PushPlus { get; init; }
    }

    private sealed class CredentialChannel
    {
        public required bool Enabled { get; init; }
        public string Token { get; init; } = "";
        public string SigningSecret { get; init; } = "";
    }
}
