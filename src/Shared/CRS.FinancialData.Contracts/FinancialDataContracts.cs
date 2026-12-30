namespace CRS.Common.Net;

public sealed record FinancialDataSettings(bool Enabled, bool HasKey, long Revision, string Status, DateTimeOffset? LastSuccess);
public sealed record FinancialDataRequest(string Kind, string Code, DateOnly? From = null, DateOnly? To = null);
public sealed record FinancialDataReply(string Status, byte[]? Response = null);

/// <summary>研究插件的数据集请求。Worker 按 Dataset 查白名单拼接路径，调用方不能提供路径或 URL。</summary>
public sealed record FinancialDatasetRequest(int Version, string Dataset, IReadOnlyList<string> Codes,
    string? Report = null, string? Period = null, int? Limit = null, int? Offset = null, string? Tag = null)
{
    public const int CurrentVersion = 1;
}
/// <summary>全市场文件请求。Worker 下载到调用插件的数据目录，只返回文件名。</summary>
public sealed record FinancialDumpRequest(int Version, string Dump)
{
    public const int CurrentVersion = 1;
}
public sealed record FinancialDumpReply(string Status, string? FileName = null, string? Sha256 = null,
    long Length = 0, DateTimeOffset? RetrievedAt = null);

public interface IFinancialDataGateway
{
    Task<FinancialDataSettings> ReadSettingsAsync(CancellationToken token);
    Task<FinancialDataReply> FetchAsync(FinancialDataRequest request, CancellationToken token);
}
