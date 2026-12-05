using System.Text.Encodings.Web;
using System.Text.Json;

namespace CRS.Worker.Ipc;

/// <summary>仅暴露雪球登录设置的固定操作，响应只保留保存时间和平台冷却截止时间。</summary>
internal static class LinuxXueqiuLoginCommands
{
    internal const string Status = "GetXueqiuLoginStatus";
    internal const string Set = "SetXueqiuLogin";
    internal const string Clear = "ClearXueqiuLogin";
    internal const int MaximumCookieLength = 2800; // 与雪球登录设置契约一致。
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static bool Handles(string command) => command is Status or Set or Clear;
    internal static bool IsWrite(string command) => command is Set or Clear;

    internal static bool TryMap(BackgroundRequest request, BackgroundRequest basic, out BackgroundRequest dispatch)
    {
        dispatch = request;
        string payload;
        if (request.Command == Set)
        {
            if (request != basic with { Payload = request.Payload } || request.Payload is not { Length: > 0 and <= MaximumCookieLength } cookie ||
                !cookie.All(c => c is >= ' ' and <= '~')) return false;
            payload = JsonSerializer.Serialize(new { operation = "login-save", login = new { cookie } }, Json);
            if (payload.Length > 4096) return false;
        }
        else
        {
            if (request != basic) return false;
            payload = request.Command == Status ? """{"operation":"login-status"}""" : """{"operation":"login-clear"}""";
        }
        dispatch = basic with { Command = WorkerProtocol.PrivatePluginData, PluginId = "crs.xueqiu-watch", Payload = payload };
        return true;
    }

    internal static BackgroundResponse FilterReply(BackgroundRequest request, BackgroundResponse response)
    {
        BackgroundResponse Reply(string code, string? payload = null) => new(WorkerProtocol.Version, request.RequestId, code, Payload: payload);
        var unconfirmed = IsWrite(request.Command) ? "CommandOutcomeUnknown" : "RequestFailed";
        if (response.Code != "Ok") return Reply(response.Code is "PluginQueryFailed" or "InvalidRequest" ? unconfirmed : response.Code);
        if (response.Payload is not { } payload) return Reply(unconfirmed);

        try
        {
            using var parsed = JsonDocument.Parse(payload);
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Reply(unconfirmed);
            // 插件的校验失败只映射到固定错误码，不透传私有业务错误正文。
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                return Reply("InvalidXueqiuLogin");
            if (root.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.Object &&
                login.TryGetProperty("updatedAt", out _) && login.TryGetProperty("restrictedUntil", out _) &&
                login.Deserialize<LoginStatus>(Json) is { } status)
                return Reply("Ok", JsonSerializer.Serialize(status, Json));
        }
        catch (JsonException) { }
        return Reply(unconfirmed);
    }

    private sealed record LoginStatus(DateTimeOffset? UpdatedAt, DateTimeOffset? RestrictedUntil);
}
