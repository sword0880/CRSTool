using CRS.Common.Net;

namespace CRS.Worker.Ipc;

// 管理消息仅在桌面与 Worker 间传递，不属于插件共享的数据请求接口。
public sealed record FinancialDataEdit(bool Enabled, long Revision, string? ApiKey, bool ClearKey = false)
{
    public override string ToString() => $"FinancialDataEdit {{ Enabled={Enabled}, Revision={Revision} }}";
}


// 桌面只接触公钥和脱敏状态，Worker 从不通过管道传回 AppKey 或私钥。
public sealed record FutuSettings(FinancialDataSettings Configuration, string PublicKey);
// 仅管理员可读取。旧配置可能使用两把公钥，合并时必须明确指定保留哪一把。
public sealed record FutuConnection(FutuSettings Quote, FutuSettings Account, bool Shared, bool OtherOwner)
{
    public bool NeedsChoice => !Shared && Quote.PublicKey.Length>0 && Account.PublicKey.Length>0;
}
public sealed record FutuConnectionEdit(FutuEdit Quote,long AccountRevision,bool AccountEnabled,
    bool AccountConfirmed=false,bool? UseAccountKey=null)
{
    public override string ToString() => $"FutuConnectionEdit {{ AccountRevision={AccountRevision}, AccountEnabled={AccountEnabled} }}";
}
public sealed record FutuEdit(long Revision, bool Enabled = false, string? AppKey = null, bool Generate = false, bool Clear = false)
{
    public override string ToString() => $"FutuEdit {{ Revision={Revision}, Enabled={Enabled} }}";
}
public sealed record FutuPermissions(string HongKong, string UnitedStates, int SubscriptionLimit, int HistoryLimit);
public sealed record FutuSnapshot(string Code, decimal Price, DateTimeOffset? Updated, bool Suspended);
public sealed record FutuResult(string Status, FutuPermissions? Permissions = null, FutuSnapshot? Snapshot = null);

// 同花顺研究数据集探测：只含字段名、JSON 类型、计数和不超过 3 个截断样本；全市场文件只含下载主机名和过期时间。
// Tag=stage 时把小文件下载到研究插件目录，只回传 Worker 生成的文件名、摘要和字节数。
public sealed record FinancialDatasetProbeReport(string Status, int Bytes = 0, int Records = 0, string? DataKind = null,
    string[]? TopLevel = null, FinancialDatasetProbeField[]? Fields = null, string? LinkHost = null, string? LinkExpiresAt = null,
    string? StagedFile = null, string? StagedSha256 = null, long StagedBytes = 0);
public sealed record FinancialDatasetProbeField(string Name, string[] Kinds, int Count, int Nulls, string[] Samples);

// 交易只读诊断：Step 为 accounts、trades 或 cash；Account 是授权账户列表中的序号，不传账户 ID。
public sealed record FutuTradeProbeRequest(string Step, int Account = 0, string? Market = null, int Days = 30);
// 报告只含结构、条数、时间范围、状态码和分类标签；不含账户 ID、卡号、金额、订单号或上游错误文本。
public sealed record FutuTradeProbeReport(string Status, FutuTradeAccountInfo[] Accounts, FutuTradeEndpoint[] Endpoints,
    string? Market = null, int Days = 0);
public sealed record FutuTradeAccountInfo(int Index, string Type, string Firm, int[] Markets);
public sealed record FutuTradeEndpoint(string Name, string Status, int Http, int? ErrorCode, long ElapsedMs,
    int Records = 0, bool? Completed = null, string? Earliest = null, string? Latest = null,
    string[]? Fields = null, string[]? Labels = null);
