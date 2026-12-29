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

// 交易只读诊断：Step 为 accounts、trades 或 cash；Account 是授权账户列表中的序号，不传账户 ID。
public sealed record FutuTradeProbeRequest(string Step, int Account = 0, string? Market = null, int Days = 30);
// 报告只含结构、条数、时间范围、状态码和分类标签；不含账户 ID、卡号、金额、订单号或上游错误文本。
public sealed record FutuTradeProbeReport(string Status, FutuTradeAccountInfo[] Accounts, FutuTradeEndpoint[] Endpoints,
    string? Market = null, int Days = 0);
public sealed record FutuTradeAccountInfo(int Index, string Type, string Firm, int[] Markets);
public sealed record FutuTradeEndpoint(string Name, string Status, int Http, int? ErrorCode, long ElapsedMs,
    int Records = 0, bool? Completed = null, string? Earliest = null, string? Latest = null,
    string[]? Fields = null, string[]? Labels = null);
