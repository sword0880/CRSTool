using CRS.Common.Net;

namespace CRS.Worker.Ipc;

// 管理消息仅在桌面与 Worker 间传递，不属于插件共享的数据请求接口。
public sealed record FinancialDataEdit(bool Enabled, long Revision, string? ApiKey, bool ClearKey = false)
{
    public override string ToString() => $"FinancialDataEdit {{ Enabled={Enabled}, Revision={Revision} }}";
}


// 桌面只接触公钥和脱敏状态，Worker 从不通过管道传回 AppKey 或私钥。
public sealed record FutuSettings(FinancialDataSettings Configuration, string PublicKey);
public sealed record FutuEdit(long Revision, bool Enabled = false, string? AppKey = null, bool Generate = false, bool Clear = false)
{
    public override string ToString() => $"FutuEdit {{ Revision={Revision}, Enabled={Enabled} }}";
}
public sealed record FutuPermissions(string HongKong, string UnitedStates, int SubscriptionLimit, int HistoryLimit);
public sealed record FutuSnapshot(string Code, decimal Price, DateTimeOffset? Updated, bool Suspended);
public sealed record FutuResult(string Status, FutuPermissions? Permissions = null, FutuSnapshot? Snapshot = null);
