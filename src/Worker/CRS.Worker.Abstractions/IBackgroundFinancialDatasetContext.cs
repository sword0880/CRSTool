using CRS.Common.Net;
namespace CRS.Worker.Abstractions;

/// <summary>
/// 研究插件使用的同花顺数据集与全市场文件。按插件 ID 授权，未授权插件得到 Forbidden。
/// 全市场文件写入调用插件自己的 datasets 目录，插件只拿到 Worker 生成的文件名。
/// </summary>
public interface IBackgroundFinancialDatasetContext
{
    Task<FinancialDataReply> FetchDatasetAsync(FinancialDatasetRequest request, CancellationToken token);
    Task<FinancialDumpReply> StageDumpAsync(FinancialDumpRequest request, CancellationToken token);
}
