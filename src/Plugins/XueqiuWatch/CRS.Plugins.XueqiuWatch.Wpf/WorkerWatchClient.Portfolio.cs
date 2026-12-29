using System.IO;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed record PortfolioStatus(bool Available, bool Busy, ExecutionRecord[] History);

internal sealed partial class WorkerWatchClient
{
    internal async Task<PortfolioPage> PortfoliosAsync(PortfolioCommand command, CancellationToken token)
    {
        var answer = await AskAsync(new("portfolio") { Portfolio = command }, token);
        return answer.Portfolio ?? throw new InvalidDataException("请更新 Worker 后使用组合追踪。");
    }

    internal async Task RequestPortfolioSyncAsync(CancellationToken token)
    {
        var request = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "RunNow",
            WatchProtocol.PluginId, PortfolioCommand.SyncJob) { QueueIfRunning = true };
        var result = await CommandAsync(request, token);
        if (result.Code is not ("Accepted" or "AlreadyQueued" or "AlreadyRunning")) throw new WatchAccessException(result.Code);
    }

    private const string PortfolioJob = "portfolio-readonly-probe";

    // 只读查询与提交严格分开。页面不接触 Cookie，也不向 Worker 传递任意网址。
    internal async Task<PortfolioStatus> ReadPortfolioAsync(CancellationToken token)
    {
        var jobs = await CommandAsync(new(WorkerProtocol.Version, Guid.NewGuid(), "GetDiagnosticJobs"), token);
        if (jobs.Code != "Ok") throw new WatchAccessException(jobs.Code);
        var available = jobs.Jobs?.Any(x => x.PluginId == WatchProtocol.PluginId &&
            x.JobId == PortfolioJob && !x.Enabled) == true;
        if (!available) return new(false, false, []);

        var page = await CommandAsync(new(WorkerProtocol.Version, Guid.NewGuid(), "GetFilteredHistory",
            WatchProtocol.PluginId, PortfolioJob, PageSize: 5), token);
        if (page.Code != "Ok") throw new WatchAccessException(page.Code);
        var rows = page.History?.Where(x => x.PluginId == WatchProtocol.PluginId && x.JobId == PortfolioJob).ToArray() ?? [];
        return new(true, page.PendingRequests?.Count > 0 || rows.Any(x => x.EndedUtc == null), rows);
    }

    internal async Task<Guid> StartPortfolioAsync(CancellationToken token)
    {
        var request = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "RunNow", WatchProtocol.PluginId, PortfolioJob);
        var response = await CommandAsync(request, token);
        if (response.Code != "Accepted") throw new WatchAccessException(response.Code);
        return request.RequestId;
    }

    internal async Task<ExecutionRecord> WaitForPortfolioAsync(Guid request, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromMinutes(4));
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), wait.Token);
                var reply = await CommandAsync(new(WorkerProtocol.Version, Guid.NewGuid(),
                    "GetCommand", RelatedRequestId: request), wait.Token);
                if (reply.Receipt is not { } receipt || receipt.RequestId != request) throw new WatchAccessException(reply.Code);
                if (receipt.State != "Completed") continue;
                if (receipt.ExecutionId == null) throw new WatchAccessException(receipt.Code);
                var detail = await CommandAsync(new(WorkerProtocol.Version, Guid.NewGuid(),
                    "GetExecution", ExecutionId: receipt.ExecutionId), wait.Token);
                if (detail.Execution is not { } row || row.PluginId != WatchProtocol.PluginId ||
                    row.JobId != PortfolioJob || row.ExecutionId != receipt.ExecutionId)
                    throw new InvalidDataException("组合诊断回执与执行记录不一致。");
                return row;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("等待诊断结果超时。");
        }
    }
}
