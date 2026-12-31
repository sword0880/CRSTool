using CRS.Application.Abstractions;
using CRS.Infrastructure;

namespace CRS.DesktopClient.Services;

internal static class InvestmentReportGateway
{
    internal static Task<AccountSnapshot[]> FileAsync(string path, CancellationToken token) =>
        AccountReports.FileAsync(path, token);

    internal static Task<AccountSnapshot[]> DownloadAsync(
        IbkrFlexCredential credential, TransactionWindow window, CancellationToken token) =>
        AccountReports.DownloadAsync(credential, window, token);

    internal static bool IsRateLimited(Exception error) =>
        error is FlexException { Kind: FlexFailure.RateLimited };
}
