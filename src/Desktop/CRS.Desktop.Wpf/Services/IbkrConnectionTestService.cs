using CRS.Application.Abstractions;
using CRS.Infrastructure;

namespace CRS.DesktopClient.Services;

/// <summary>
/// IBKR settings connection probe. The View handles only presentation;
/// infrastructure downloads and parses the Flex report here.
/// </summary>
internal static class IbkrConnectionTestService
{
    internal static async Task<string> TestAsync(IbkrFlexCredential credential, CancellationToken token)
    {
        var reports = await AccountReports.DownloadAsync(credential, token);
        token.ThrowIfCancellationRequested();
        if (reports.Length == 0)
            return "连接成功，但 IBKR 未返回账户报表。请检查 Flex 查询范围及权限。";

        return $"已读取 {reports.Length} 份账户报表 · 截至 {reports.Max(x => x.To):yyyy-MM-dd}。" +
            string.Join(" / ", reports.Select(x => x.Coverage).Distinct().Take(3));
    }
}
