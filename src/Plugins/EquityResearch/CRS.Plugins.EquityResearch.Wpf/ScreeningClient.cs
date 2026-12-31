using System.IO;
using System.Text.Json;
using CRS.Worker.Ipc;

namespace CRS.Plugins.EquityResearch.Wpf;

internal sealed class ScreeningException(string message) : Exception(message);

internal sealed partial class ScreeningClient(Func<BackgroundRequest, CancellationToken, Task<BackgroundResponse>> send)
{
    public ScreeningClient() : this(new BackgroundPipeClient().SendAsync) { }

    public Task<HongKongStatus?> HongKongAsync(CancellationToken token) =>
        AskAsync<HongKongStatus>(new(Operation.GetHongKong), token);

    /// <summary>返回 false 表示已有同一任务在执行或等待重试，本次没有新提交。</summary>
    public async Task<bool> RunScreenAsync(bool hongKong, CancellationToken token)
    {
        var reply = await send(new(WorkerProtocol.Version, Guid.NewGuid(), "RunNow", ScreeningProtocol.PluginId, hongKong ? "screen-hk" : "run-screening"), token);
        if (reply.Code is "UnknownJob" or "PlanNotFound" or "NotFound" or "JobUnavailable")
            throw new ScreeningException(hongKong ? "请先在任务中心添加“同步港交所目录与富途港股筛选”计划，可保持暂停。" : "请在任务中心添加“运行价值红利筛选”计划，可保持暂停。");
        if (reply.Code == "AlreadyRunning") return false;
        if (reply.Code is not ("Accepted" or "Ok")) throw Failure(reply.Code);
        return true;
    }

    public async Task<string> QueueFilingsAsync(string id,string? code,CancellationToken token)
    {
        var queue=await ReadAsync<FilingQueue>(new(Operation.QueueFilings,id,code),token);
        if(queue.Count==0) return "本批次没有可核实的入选股。";
        var response=await send(new(WorkerProtocol.Version,Guid.NewGuid(),"RunNow",ScreeningProtocol.PluginId,"verify-filings")
            { QueueIfRunning=true },token);
        var target=code==null?"财务排雷清单":"证据卡的“年报与公告”页";
        return response.Code switch
        {
            "Accepted" or "AlreadyRunning" or "AlreadyQueued" or "Ok" =>
                $"已提交 {queue.Count} 只，完成后请刷新{target}。",
            "UnknownJob" or "PlanNotFound" or "NotFound" or "JobUnavailable" =>
                "已保存请求，请在任务中心添加并运行“核实 A 股与港股年报及公告”，可保持暂停。",
            _ => "请求已保存，未确认调度状态。请在任务中心查看进度，如未运行可手动续跑。"
        };
    }

    public Task<FilingReview> FilingsAsync(Evidence card,CancellationToken token) =>
        FilingsAsync(card.RunId,card.Code,token);

    public async Task<FilingReview> FilingsAsync(string runId,string code,CancellationToken token)
    {
        var facts=new List<FilingFact>();
        FilingReview? first=null;
        while(facts.Count<=512)
        {
            var reply=await ReadAsync<FilingReview>(new(Operation.GetFilings,runId,code,Offset:facts.Count),token);
            first??=reply;
            if(reply.RunId!=runId || reply.Code!=code || reply.CheckedAt!=first.CheckedAt || reply.State!=first.State || reply.Facts.Length>12)
                throw new ScreeningException("核实结果已更新，请刷新。");
            facts.AddRange(reply.Facts);
            if(reply.Facts.Length<12) return first with {Facts=facts.ToArray()};
        }
        throw new InvalidDataException();
    }

    public Task<Coverage[]> CoverageAsync(CancellationToken token) =>
        ReadAsync<Coverage[]>(new(Operation.GetCoverage), token);

    public Task<RunSummary?> LatestAsync(CancellationToken token) =>
        AskAsync<RunSummary>(new(Operation.GetRun), token);

    public Task<RunSummary> RunAsync(string runId, CancellationToken token) =>
        ReadAsync<RunSummary>(new(Operation.GetRun, runId), token);

    public async Task<ShadowPortfolio?> PortfolioAsync(bool hongKong, CancellationToken token)
    {
        var data = await AskAsync<ShadowPortfolio>(new(hongKong ? Operation.GetHongKongPortfolio : Operation.GetPortfolio), token);
        if (data is not null && (data.RunId.StartsWith("HK-", StringComparison.Ordinal) != hongKong ||
            data.Holdings.Any(h => h.Stock.Code.StartsWith("HK.", StringComparison.Ordinal) != hongKong)))
            throw new InvalidDataException();
        return data;
    }

    public Task<HoldingExit> RemoveAsync(string runId, string code, RemovalRequest removal, CancellationToken token) =>
        ReadAsync<HoldingExit>(new(Operation.RemoveHolding, runId, code, Removal: removal), token);

    // 界面每页 250 只。Worker 单次最多返回 50 行，回复较大时还会缩页。
    private const int StocksPerPage = 250;

    public async Task<RowPage> StockPageAsync(string runId, RowFilter filter, int offset, CancellationToken token)
    {
        var rows = new List<StockRow>(StocksPerPage);
        var codes = new HashSet<string>(StringComparer.Ordinal);
        int? total = null;
        do
        {
            token.ThrowIfCancellationRequested();
            var limit = Math.Min(ScreeningProtocol.PageSize, StocksPerPage - rows.Count);
            var batch = await ReadRowsAsync(runId, filter, offset + rows.Count, limit, token);
            total ??= batch.Total;
            if (total != batch.Total || batch.Rows.Any(row => !codes.Add(row.Code)))
                throw new InvalidDataException();
            rows.AddRange(batch.Rows);
        } while (rows.Count < StocksPerPage && offset + rows.Count < total);
        return new RowPage(runId, offset, total.Value, rows.ToArray());
    }

    public Task<RowPage> RowsAsync(string runId, RowFilter filter, int offset, CancellationToken token) =>
        ReadRowsAsync(runId, filter, offset, ScreeningProtocol.PageSize, token);

    private async Task<RowPage> ReadRowsAsync(string runId, RowFilter filter, int offset, int limit, CancellationToken token)
    {
        var page = await ReadAsync<RowPage>(new(Operation.GetRows, runId, Filter: filter, Offset: offset, Limit: limit), token);
        if (page.RunId != runId || page.Offset != offset || page.Total < offset ||
            page.Rows.Length > limit || page.Rows.Length > page.Total - offset ||
            (page.Rows.Length == 0 && offset < page.Total) ||
            page.Rows.Any(row => row is null || string.IsNullOrWhiteSpace(row.Code)))
            throw new InvalidDataException();
        return page;
    }

    public async Task<Evidence> SecurityAsync(string runId, string code, CancellationToken token)
    {
        var evidence = await ReadAsync<Evidence>(new(Operation.GetSecurity, runId, code), token);
        if (evidence.RunId != runId || evidence.Code != code) throw new InvalidDataException();
        return evidence;
    }

    public async Task<ManualCheck> SaveAsync(string runId, string code, CheckInput input, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(input.Note)) throw new ScreeningException("请填写检查依据。");
        var saved = await ReadAsync<SavedCheck>(new(Operation.SaveManualCheck, runId, code, Check: input), token);
        if (saved.RunId != runId || saved.Code != code || saved.Check.Item != input.Item ||
            saved.Check.Decision != input.Decision || saved.Check.Note != input.Note)
            throw new ScreeningException("保存回执与提交内容不符，请重新打开证据卡核对。");
        return saved.Check;
    }

    private async Task<T> ReadAsync<T>(ScreeningRequest request, CancellationToken token) where T : class =>
        await AskAsync<T>(request, token) ?? throw new InvalidDataException();

    private async Task<T?> AskAsync<T>(ScreeningRequest request, CancellationToken token) where T : class
    {
        var write = request.Operation is Operation.SaveManualCheck or Operation.RemoveHolding or Operation.QueueFilings;
        var payload = JsonSerializer.Serialize(request, ScreeningProtocol.Json);
        if (payload.Length > 4096) throw new ScreeningException("检查依据过长，请缩短后保存。");
        var message = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(),
            write ? WorkerProtocol.PrivatePluginData : "QueryPlugin", ScreeningProtocol.PluginId, Payload: payload);
        for (var attempt = 0; ; attempt++)
        {
            var response = await send(message, token);
            token.ThrowIfCancellationRequested();
            if (!write && attempt < 5 && response.Code is "PluginBusy" or "Busy" or "RateLimited")
            {
                await Task.Delay(250 * (attempt + 1), token);
                continue;
            }
            if (response.Code != "Ok") throw Failure(response.Code);
            var reply = JsonSerializer.Deserialize<Reply<T>>(response.Payload ?? "", ScreeningProtocol.Json);
            if (reply?.Version != ScreeningProtocol.Version) throw Failure("UnsupportedVersion");
            if (reply.Error is not null) throw Failure(reply.Error);
            return reply.Data;
        }
    }

    private static ScreeningException Failure(string code) => new(code switch
    {
        "Forbidden" or "AccessDenied" => "无操作权限。保存人工检查需要管理员权限。",
        "UnknownQuery" or "UnsupportedVersion" => "后台尚未提供配套的价值红利选股接口，请检查 Worker 和研究插件版本。",
        "Busy" or "PluginBusy" or "RateLimited" or "Maintenance" => "后台繁忙或正在维护，请稍后重试。",
        "ExitConflict" => "持仓或检查依据已变化，请刷新组合并重新核对。",
        "RunNotFound" => "这次筛选记录已不可用，请返回并刷新。",
        "CommandOutcomeUnknown" => "保存结果未确认，请重新打开证据卡核对。",
        _ => "后台未能完成请求，请稍后重试或检查插件状态。"
    });
}
