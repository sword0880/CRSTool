using CRS.Common.Net;
namespace CRS.Worker.Abstractions;
public interface IBackgroundFinancialDataContext
{
    Task<FinancialDataReply> FetchFinancialDataAsync(FinancialDataRequest request,CancellationToken token);
}
