using System.IO;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Worker.Ipc;
using CRS.Plugin.Telemetry;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed partial class WorkerWatchClient
{
    private readonly BackgroundPipeClient pipe;
    public WorkerWatchClient() : this(new BackgroundPipeClient()) { }
    internal WorkerWatchClient(BackgroundPipeClient pipe) => this.pipe = pipe;
    internal PageTrace Trace { get; init; } = new();
    /// <summary>可见行正文预读与用户操作共用 Worker 额度，预读让路，见 <see cref="BackgroundReadPacer"/>。</summary>
    internal BackgroundReadPacer Pacer { get; init; } = new();
    private WatchRequest? pending;
    private Guid pendingId;

    /// <summary>用户操作发起的请求。发送前等在途预读结束，期间暂停新预读。</summary>
    public async Task<WatchReply> AskAsync(WatchRequest request, CancellationToken token)
    {
        using var foreground = await Pacer.EnterForegroundAsync(token);
        return await AskTracedAsync(request, token);
    }

    /// <summary>后台预读请求。前台请求在途时等待，并受每 10 秒额度限制，不和用户操作抢 Worker 名额。</summary>
    internal async Task<WatchReply> AskInBackgroundAsync(WatchRequest request, CancellationToken token)
    {
        using var background = await Pacer.EnterBackgroundAsync(token);
        return await AskTracedAsync(request, token);
    }

    private async Task<WatchReply> AskTracedAsync(WatchRequest request, CancellationToken token)
    {
        var operation = request.Portfolio is { } command ? "portfolio-" + command.Action : request.Operation;
        var requestId = Guid.NewGuid();
        using var sample = Trace.Begin("接口", operation, requestId);
        try
        {
            var reply = await AskCoreAsync(request, token, requestId, sample);
            int? rows = reply switch
            {
                { Portfolio: { } p } => p.Events?.Length ?? p.OtherStates?.Length ?? p.Items.Length,
                { Overview: { } o } => o.Stocks.Length,
                { Mentions: { } m } => request.Operation == "mention-authors" ? m.AuthorCounts?.Length : m.Rows.Length,
                { Leads: { } l } => request.Filter?.LeadCountOnly == true ? l.Total : l.Rows.Length,
                { AuthorDirectory: { } a } => a.Authors.Length,
                _ => reply.Detail?.Rows.Length ?? reply.Authors?.Length ?? reply.Securities?.Length
                    ?? reply.HiddenStocks?.Rows.Length ?? reply.StockVisibility?.Rows.Length
            };
            sample.Complete(rows);
            return reply;
        }
        catch (Exception error)
        {
            sample.Fail(error, error switch
            {
                BackgroundServiceException transport => transport.Code,
                WatchAccessException access => access.Code == "Ok" ? "缺少响应" : access.Code,
                ArgumentException when sample.LastResponse == "业务拒绝" => "业务拒绝",
                _ => null
            });
            throw;
        }
    }

    private async Task<WatchReply> AskCoreAsync(WatchRequest request, CancellationToken token, Guid requestId,
        PageTrace.Measurement sample)
    {
        var payload = WatchProtocol.Encode(request);
        if (payload.Length > WatchProtocol.MaximumPayload)
            throw new ArgumentException("本次资料过长，请缩短内容或证据摘录。");
        var message = new BackgroundRequest(WorkerProtocol.Version, requestId,
            WorkerProtocol.PrivatePluginData, WatchProtocol.PluginId,
            JobId:request.Operation=="author-nickname" ? WatchProtocol.LeadJobId : null, Payload: payload);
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
                    sample.Retries++;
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
        if (reply.Error is { } error)
        {
            sample.LastResponse = "业务拒绝";
            throw new ArgumentException(error);
        }
        return reply;
    }

    internal Task<CollectionLogReport> ReadCollectionLogAsync(CancellationToken token) =>
        CollectionLogExport.ReadAsync(CommandAsync, DateTimeOffset.UtcNow, token);

    private async Task<BackgroundResponse> CommandAsync(BackgroundRequest request, CancellationToken token)
    {
        // 任务命令同样占用本机身份的管道额度，也要让预读让路。
        using var foreground = await Pacer.EnterForegroundAsync(token);
        using var sample = Trace.Begin("接口", request.Command, request.RequestId);
        try
        {
            var response = await pipe.SendAsync(request, token);
            sample.Complete(response.Jobs?.Count ?? response.History?.Count, response.Code);
            return response;
        }
        catch (Exception error)
        {
            sample.Fail(error, (error as BackgroundServiceException)?.Code);
            throw;
        }
    }

    /// <summary>
    /// 全部作者名单的短期共享缓存。标的页、最近消息和设置窗口打开时各自读取完整名单，
    /// 1200 位作者每次要分 24 页往返。保存作者后清除，其它情况最多沿用 30 秒。
    /// </summary>
    internal static readonly TimeSpan DirectoryCacheLifetime = TimeSpan.FromSeconds(30);
    private readonly object directoryGate = new();
    private (Author[] Authors, long ReadAt, long Generation)? directoryCache;
    private long directoryGeneration;

    /// <summary>作者名单可能已变化时调用，下次读取直接访问 Worker。</summary>
    internal void InvalidateDirectory()
    {
        lock (directoryGate) { directoryCache = null; directoryGeneration++; }
    }

    /// <summary>读取全部作者，30 秒内复用上次结果。<paramref name="refresh"/> 为 true 时强制重读。</summary>
    internal async Task<Author[]> ReadAuthorsAsync(CancellationToken token, bool refresh = false)
    {
        long generation;
        lock (directoryGate)
        {
            if (!refresh && directoryCache is { } cached &&
                System.Diagnostics.Stopwatch.GetElapsedTime(cached.ReadAt) < DirectoryCacheLifetime)
                return cached.Authors;
            generation = directoryGeneration;
        }
        var authors = (await ReadDirectoryAsync(false, token)).Authors;
        lock (directoryGate)
        {
            // 读取期间有保存时不缓存旧名单。
            if (generation == directoryGeneration)
                directoryCache = (authors, System.Diagnostics.Stopwatch.GetTimestamp(), generation);
        }
        return authors;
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

            var response = await CommandAsync(run, token);
            if (response.Code == "JobUnavailable")
            {
                string? cursor = null;
                do
                {
                    var options = await CommandAsync(new(WorkerProtocol.Version, Guid.NewGuid(),
                        WorkerProtocol.GetPluginPlanOptions, Cursor: cursor), token);
                    if (options.Code != "Ok") break;
                    var plan = options.Jobs?.SingleOrDefault(job =>
                        job.PluginId == WatchProtocol.PluginId && job.JobId == WatchProtocol.LeadJobId);
                    if (plan is not null)
                    {
                        if (plan.Revision == 0)
                            await CommandAsync(new(WorkerProtocol.Version, Guid.NewGuid(), WorkerProtocol.AddPluginPlan,
                                plan.PluginId, plan.JobId, Cron: plan.Cron, Payload: "Paused"), token);
                        response = await CommandAsync(run, token);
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
        finally
        {
            // 结果未知时 Worker 也可能已经保存，一律清除名单缓存。
            if (request.Operation == "author-save") InvalidateDirectory();
        }
    }
}

internal sealed class WatchAccessException(string code) : IOException(code)
{
    public string Code { get; } = code;
}
