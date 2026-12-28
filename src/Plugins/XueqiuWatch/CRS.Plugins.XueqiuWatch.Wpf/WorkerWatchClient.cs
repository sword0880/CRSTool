using System.IO;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed partial class WorkerWatchClient
{
    private readonly BackgroundPipeClient pipe = new();
    private WatchRequest? pending;
    private Guid pendingId;

    public async Task<WatchReply> AskAsync(WatchRequest request, CancellationToken token)
    {
        var payload = WatchProtocol.Encode(request);
        if (payload.Length > WatchProtocol.MaximumPayload)
            throw new ArgumentException("本次资料过长，请缩短内容或证据摘录。");
        var message = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(),
            WorkerProtocol.PrivatePluginData, WatchProtocol.PluginId, Payload: payload);
        var response = await pipe.SendAsync(message, token);
        if (IsBusy(response.Code))
        {
            using var retry = CancellationTokenSource.CreateLinkedTokenSource(token);
            retry.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                do
                {
                    await Task.Delay(250, retry.Token);
                    response = await pipe.SendAsync(message, retry.Token);
                } while (IsBusy(response.Code));
            }
            catch (OperationCanceledException) when (retry.IsCancellationRequested && !token.IsCancellationRequested)
            {
                throw new WatchAccessException(response.Code);
            }
        }
        if (response.Code != "Ok" || response.Payload is null)
            throw new WatchAccessException(response.Code);
        var reply = request.Operation == "author-directory"
            ? WatchProtocol.DecodeDirectory(response.Payload)
            : WatchProtocol.Decode<WatchReply>(response.Payload);
        if (reply.Error is { } error) throw new ArgumentException(error);
        return reply;
    }

    internal async Task<AuthorDirectoryPage> ReadDirectoryAsync(bool includeCoverage, CancellationToken token, string? account = null)
    {
        var authors = new List<Author>();
        var coverage = new List<AuthorCoverage>();
        var offset = 0;
        do
        {
            AuthorDirectoryPage page;
            try
            {
                page = (await AskAsync(new("author-directory", new(Account: account, Offset: offset) { IncludeCoverage = includeCoverage }), token)).AuthorDirectory
                    ?? throw new InvalidDataException("缺少作者分页响应。");
            }
            catch (ArgumentException error) when (offset == 0 && error.Message == "未知的观点追踪操作。")
            {
                if (!includeCoverage) return new((await AskAsync(new("authors"), token)).Authors ?? [], [], null);
                var legacy = (await AskAsync(new("leads", new(Account: account)), token)).Leads ?? throw new InvalidDataException("缺少作者采集状态。");
                return new(legacy.Authors, legacy.Coverage, null);
            }
            authors.AddRange(page.Authors);
            coverage.AddRange(page.Coverage);
            if (page.NextOffset is null) break;
            if (page.NextOffset <= offset) throw new InvalidDataException("作者分页游标异常。");
            offset = page.NextOffset.Value;
        } while (true);
        return new(authors.DistinctBy(a => a.Account).ToArray(), coverage.DistinctBy(a => a.Account).ToArray(), null);
    }

    internal async Task<AuthorMentionCount[]> ReadMentionAuthorsAsync(ReviewFilter filter, CancellationToken token)
    {
        var result = new List<AuthorMentionCount>();
        for (var offset = 0;;)
        {
            var page = (await AskAsync(new("mention-authors", filter with { Offset = offset }), token)).Mentions
                ?? throw new InvalidDataException("缺少作者发言统计。");
            var rows = page.AuthorCounts ?? [];
            result.AddRange(rows);
            offset = checked(offset + rows.Length);
            if (rows.Length == 0 || offset >= page.AuthorCountTotal) break;
        }
        return result.DistinctBy(a => a.Account).OrderByDescending(a => a.Count).ThenBy(a => a.Account, StringComparer.Ordinal).ToArray();
    }

    private static bool IsBusy(string code) => code is "RateLimited" or "Busy" or "PluginBusy";

    public Task SetStockHiddenAsync(Core.Security stock, bool hidden, CancellationToken token) =>
        SaveAsync(new("stock-visibility-save") { StockVisibility = new(stock, hidden) }, token);

    internal Task<string> RequestAuthorCollectionAsync(CancellationToken token) => StartBackfillAsync("", true, token);

    internal async Task<string> StartBackfillAsync(string account, bool isNew, CancellationToken token)
    {
        var run = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), "RunNow",
            WatchProtocol.PluginId, WatchProtocol.LeadJobId) { QueueIfRunning = true };
        try
        {
            if (!isNew)
            {
                var leads = (await AskAsync(new("leads", new(Account: account)), token)).Leads;
                if (leads?.BackfillSupported != true) return "作者已保存。当前 Worker 版本尚未支持 30 天回补。";
                if (!leads.Coverage.Any(row => row.Account == account && row.BackfillPending)) return "作者已保存。";
            }

            var response = await pipe.SendAsync(run, token);
            if (response.Code == "JobUnavailable")
            {
                string? cursor = null;
                do
                {
                    var options = await pipe.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(),
                        WorkerProtocol.GetPluginPlanOptions, Cursor: cursor), token);
                    if (options.Code != "Ok") break;
                    var plan = options.Jobs?.SingleOrDefault(job =>
                        job.PluginId == WatchProtocol.PluginId && job.JobId == WatchProtocol.LeadJobId);
                    if (plan is not null)
                    {
                        if (plan.Revision == 0)
                            await pipe.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(), WorkerProtocol.AddPluginPlan,
                                plan.PluginId, plan.JobId, Cron: plan.Cron, Payload: "Paused"), token);
                        response = await pipe.SendAsync(run, token);
                        break;
                    }
                    cursor = options.NextCursor;
                } while (cursor is not null);
            }
            if (response.Code is "Accepted" or "AlreadyQueued")
                return "作者已保存。近 30 天下载已提交。";
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is BackgroundServiceException or WatchAccessException)
        {
            return "作者已保存。回补已登记，等待 Worker 受理。";
        }
        return "作者已保存。回补已登记，等待下一次采集。";
    }

    public async Task SaveAsync(WatchRequest request, CancellationToken token)
    {
        if (pending != request)
        {
            pending = request;
            pendingId = Guid.NewGuid();
        }
        try
        {
            await AskAsync(request with { ChangeId = pendingId }, token);
            pending = null;
        }
        catch (ArgumentException)
        {
            pending = null;
            throw;
        }
    }
}

internal sealed class WatchAccessException(string code) : IOException(code)
{
    public string Code { get; } = code;
}
