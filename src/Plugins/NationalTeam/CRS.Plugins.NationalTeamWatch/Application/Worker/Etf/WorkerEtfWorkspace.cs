using System.Security.Cryptography;
using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using CRS.Worker.Ipc;
using CRS.Plugins.NationalTeamWatch.Application;
using CRS.Plugins.NationalTeamWatch.Domain;
using CRS.Common.Concurrency;
namespace CRS.Plugins.NationalTeamWatch;

/// <summary>客户端只访问授权管道，不打开市场库或向服务提交桌面文件路径。</summary>
public sealed partial class WorkerEtfWorkspace(BackgroundPipeClient? connection=null):INationalTeamWorkspace
{
    private readonly Action<EtfQueryPageMeasurement>? pageMeasurement;
    internal PageTrace Trace { get; init; } = new();
    /// <summary>可选只读测量入口，保留原构造签名；仅记录阶段耗时/行数，不携带账户、URL、金融值或凭据。</summary>
    public WorkerEtfWorkspace(BackgroundPipeClient connection,Action<EtfQueryPageMeasurement> pageMeasurement):this(connection)
        =>this.pageMeasurement=pageMeasurement??throw new ArgumentNullException(nameof(pageMeasurement));
    private const string Plugin="crs.national-team";
    private readonly BackgroundPipeClient client=connection??new();
    private readonly BackgroundCommandTracker commands=new();
    private readonly BoundedWorkAdmission shortQueries=new(2,4,TimeSpan.FromSeconds(1));
    private readonly BoundedWorkAdmission researchQueries=new(1,1,TimeSpan.FromSeconds(2));
    private readonly BoundedWorkAdmission legacyQueries=new(1,1,TimeSpan.FromSeconds(2));
    private readonly BoundedWorkAdmission capabilityNegotiation=new(1,4,TimeSpan.FromSeconds(1));
    private EtfQueryCapabilities? queryCapabilities;
    private bool capabilitiesResolved;
    public string NetworkStatus{get;private set;}="公开采集由独立后台服务执行，关闭桌面后继续运行。";
    public bool CanManage=>new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    /// <summary>限流后有界等待令牌；连接失败不以桌面空库代替。</summary>
    private async Task<BackgroundResponse> SendAsync(BackgroundRequest request,CancellationToken token, string? operation = null)
    {
        using var sample = Trace.Begin("接口", operation ?? request.Command, request.RequestId);
        try
        {
            var response = await SendCoreAsync(request, token, sample);
            sample.Complete(response.History?.Count,
                request.Command == "QueryPlugin" && response.Code == "Ok" && response.Payload is null
                    ? "缺少响应" : response.Code);
            return response;
        }
        catch (Exception error)
        {
            sample.Fail(error, (error as BackgroundServiceException)?.Code ?? sample.LastResponse);
            throw;
        }
    }
    private async Task<BackgroundResponse> SendCoreAsync(BackgroundRequest request,CancellationToken token, PageTrace.Measurement sample)
    {
        var started=Stopwatch.GetTimestamp();
        while(true)
        {
            var response=await client.SendAsync(request,token);
            if(response.Code=="RateLimited"||request.Command=="QueryPlugin"&&response.Code=="PluginBusy")
            {
                if(Stopwatch.GetElapsedTime(started)>=TimeSpan.FromSeconds(response.Code=="RateLimited"?10:2))
                {
                    sample.LastResponse = response.Code;
                    throw new InvalidDataException("后台繁忙，等待预算已用完，请稍后重试。");
                }
                await Task.Delay(250,token);sample.Retries++;continue;
            }
            if(response.Code=="Forbidden")
            {
                sample.LastResponse = response.Code;
                throw new InvalidDataException("操作需要管理员权限；查询公开结果无需管理员权限。");
            }
            return response;
        }
    }
    private async Task<T> QueryAsync<T>(EtfRequest query,CancellationToken token)
    {
        if(query.Operation!="query-capabilities")await EnsureCapabilitiesAsync(token);
        var shortRead=query.Snapshot is not null||query.Operation is "status" or "release-query" or "query-capabilities"
            ||queryCapabilities?.ShortReadOperations?.Contains(query.Operation,StringComparer.Ordinal)==true;
        var admission=shortRead?shortQueries:queryCapabilities?.ShortReadOperations is null?legacyQueries:researchQueries;
        using(await EnterClientAsync(admission,token))
        {
            var reply=await SendAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"QueryPlugin",Plugin,Payload:EtfBusinessProtocol.WriteRequest(query)),token,query.Operation);
            if(query.Operation=="dashboard"&&reply.Code=="UnknownQuery")throw new UnsupportedDashboardException();
            if(query.Operation=="query-capabilities"&&reply.Code=="UnknownQuery")throw new UnsupportedQueryCapabilitiesException();
            // 旧后台存在且可通信，只是缺少新指标；不能误报未安装，也不能回退到旧买入曲线。
            if(query.Operation=="southbound-net-annual"&&reply.Code=="UnknownQuery")throw new NotSupportedException("当前后台版本尚不支持南向累计净买入，请更新后台服务后刷新曲线。");
            if(reply.Code=="UnknownQuery")
                throw new InvalidDataException("后台未识别或拒绝了该查询（UnknownQuery），请核对插件版本和查询范围。");
            if(reply.Code=="InvalidRequest")
                throw new InvalidDataException("后台未接受本次查询（InvalidRequest），请核对筛选条件或缩短日期区间后重试。");
            if(reply.Code!="Ok" || reply.Payload is null)throw new InvalidDataException("后台查询失败："+reply.Code+"；请确认服务和ETF后台插件已安装。");
            try{return EtfBusinessProtocol.ReadResponse<T>(reply.Payload);}
            catch(EtfContractException error) when(error.Code=="ResultLimit")
            {throw new InvalidDataException("查询结果超过安全限额，请缩小日期区间或增加筛选条件。",error);}
            catch(EtfContractException error){throw new InvalidDataException("ETF业务契约校验失败："+error.Code+"；请核对桌面与后台插件版本。",error);}
        }
    }
    private async Task<EtfQueryCapabilities?> EnsureCapabilitiesAsync(CancellationToken token)
    {
        if(Volatile.Read(ref capabilitiesResolved))return queryCapabilities;
        using(await EnterClientAsync(capabilityNegotiation,token))
        {
            if(Volatile.Read(ref capabilitiesResolved))return queryCapabilities;
            try
            {
                var rows=(await ReadPagesAsync<EtfQueryCapabilities>(new("query-capabilities"),token)).Rows;
                if(rows.Count!=1||rows[0].Version!=EtfQueryCapabilities.CurrentVersion||rows[0].Capabilities is null||rows[0].MaximumPageCount is <1 or >256
                    ||rows[0].ShortReadOperations is {} names&&(names.Count>128||names.Distinct(StringComparer.Ordinal).Count()!=names.Count||names.Any(x=>string.IsNullOrWhiteSpace(x)||x.Length>40)))
                    throw new InvalidDataException("后台查询能力版本或限额无效，请更新后台插件。");
                queryCapabilities=rows[0];
            }
            catch(UnsupportedQueryCapabilitiesException){queryCapabilities=null;}
            Volatile.Write(ref capabilitiesResolved,true);return queryCapabilities;
        }
    }
    private static async ValueTask<IDisposable> EnterClientAsync(BoundedWorkAdmission admission,CancellationToken token)
    {
        try{return await admission.EnterAsync(token);}
        catch(WorkAdmissionException error){throw new InvalidDataException("当前查询繁忙，等待预算已用完，请稍后重试。",error);}
    }
    private sealed class UnsupportedQueryCapabilitiesException:Exception;
    // 旧后台保持逐行协议。协商后先完整校验同一快照的所有块，再交给业务层。
    private async Task<(List<T> Rows,string? Metadata)> ReadRangeAsync<T>(EtfRequest query,CancellationToken token)
    {
        var caps=await EnsureCapabilitiesAsync(token);
        if(caps?.Capabilities.Contains(ResearchRowBlock.Capability,StringComparer.Ordinal)!=true)
            return await ReadPagesAsync<T>(query,token);
        var packed=await ReadPagesAsync<ResearchRowBlock>(query with{UseRowBlocks=true},token);
        using var sample = Trace.Begin("解包",query.Operation);
        try
        {
            var rows = ResearchRowBlock.Unpack<T>(packed.Rows,token);
            sample.Complete(rows.Count);
            return(rows,packed.Metadata);
        }
        catch(Exception e) when(e is FormatException or JsonException)
        {sample.Fail(e);throw new InvalidDataException("后台研究数据块格式无效。",e);}
        catch(Exception error) { sample.Fail(error); throw; }
    }

    /// <summary>同一次读取沿用快照，任何分页失败都不把半份结果交给页面。</summary>
    private async Task<(List<T> Rows,string? Metadata)> ReadPagesAsync<T>(EtfRequest query,CancellationToken token)
    {
        var rows=new List<T>();string? metadata=null;int? totalRows=null;
        using var load = Trace.Begin(query.UseRowBlocks == true ? "数据块" : "加载", query.Operation);
        string? snapshot=null;
        try
        {
            while(true)
            {
                var pageStarted=Stopwatch.GetTimestamp();
                var page=await QueryAsync<EtfQueryPage>(query,token);
                if(string.IsNullOrWhiteSpace(page.Snapshot)||snapshot is not null&&snapshot!=page.Snapshot)throw new InvalidDataException("分页快照身份改变，拒绝混合查询结果。");
                snapshot=page.Snapshot;
                var received=JsonSerializer.Deserialize<List<T>>(page.Items)??throw new InvalidDataException("分页为空。");
                pageMeasurement?.Invoke(new(query.Operation,query.Offset,query.Count,received.Count,System.Text.Encoding.UTF8.GetByteCount(page.Items),(long)Stopwatch.GetElapsedTime(pageStarted).TotalMilliseconds));
                if(received.Count>query.Count||metadata is not null&&page.Metadata is not null&&metadata!=page.Metadata)throw new InvalidDataException("分页行数或元数据不一致。");
                rows.AddRange(received);metadata??=page.Metadata;
                if(rows.Count>10000)throw new InvalidDataException("查询行数超限。");
                if(page.TotalRows is {} total)
                {
                    if(total is <0 or >10000||totalRows.HasValue&&totalRows!=total||rows.Count>total)throw new InvalidDataException("分页总行数发生变化或超限。");
                    totalRows=total;
                }
                if(page.MaximumPageCount is {} maximum&&maximum is <1 or >256)throw new InvalidDataException("后台分页能力超出已知限额。");
                if(page.NextOffset is not { } next)
                {
                    if(totalRows.HasValue&&rows.Count!=totalRows)throw new InvalidDataException("分页提前结束，拒绝不完整结果。");
                    load.Complete(rows.Count);
                    return(rows,metadata);
                }
                if(next<=query.Offset||next!=query.Offset+received.Count)throw new InvalidDataException("分页游标未连续前进，拒绝缺行结果。");
                // 首页仍用旧V1十行；只在服务明确声明能力后增大后续页，旧服务无需猜测或重试。
                query=query with{Snapshot=page.Snapshot,Offset=next,Count=page.MaximumPageCount??query.Count};
            }
        }
        catch(Exception error)
        {
            load.Fail(error, error is BackgroundServiceException service ? service.Code :
                error.InnerException is EtfContractException contract ? contract.Code : null);
            if(snapshot is not null)_=ReleaseSnapshotAsync(snapshot);
            throw;
        }
    }
    public async Task<List<EtfSummary>> OverviewAsync(CancellationToken token)
    {
        var result=await ReadPagesAsync<EtfSummary>(new("overview"),token);
        NetworkStatus=await QueryAsync<string>(new("status"),token);return result.Rows;
    }
    public async Task<List<EvidenceRow>> EvidenceAsync(CancellationToken token)=>(await ReadPagesAsync<EvidenceRow>(new("evidence"),token)).Rows;
    public async Task<List<EvidenceRow>> EvidenceAsync(EtfKey key,CancellationToken token)=>(await ReadPagesAsync<EvidenceRow>(new("evidence",key.Market,key.Ticker),token)).Rows;
    public async Task<List<MarketActivityPoint>> MarketActivityAsync(CancellationToken token)=>(await ReadPagesAsync<MarketActivityPoint>(new("market-activity"),token)).Rows;
    public async Task<List<MarketActivityRevision>> MarketActivityRevisionsAsync(CancellationToken token)=>(await ReadPagesAsync<MarketActivityRevision>(new("activity-revisions"),token)).Rows;
    public Task ReviewMarketActivityAsync(string id,bool accept,string reviewer,CancellationToken token)=>RunAsync("activity-review",new("activity-review",Revision:id,Accept:accept,Reviewer:reviewer),token);
    public Task SyncMarketActivityAsync(DateOnly from,DateOnly to,CancellationToken token)=>RunAsync("market-activity-sync",new("market-sync",From:from,To:to),token);
    public async Task<List<EtfConfiguration>> ConfigurationAsync(CancellationToken token)=>(await ReadPagesAsync<EtfConfiguration>(new("configuration"),token)).Rows;
    public async Task<List<EquityWatch>> EquityWatchlistAsync(CancellationToken token)=>(await ReadPagesAsync<EquityWatch>(new("equity-watchlist"),token)).Rows;
    public async Task<List<EquityHoldingRow>> EquityHoldingsAsync(string? search,string? institution,string? nature,bool favorites,CancellationToken token)=>(await ReadPagesAsync<EquityHoldingRow>(new("equity-holdings",Search:search,Institution:institution,Nature:nature,Favorites:favorites),token)).Rows;
    public async Task<List<EquityDisclosure>> EquityDisclosuresAsync(EtfKey key,CancellationToken token)=>(await ReadPagesAsync<EquityDisclosure>(new("equity-disclosures",key.Market,key.Ticker),token)).Rows;
    public async Task<List<EquityHoldingRow>> EquityEventsAsync(EtfKey key,CancellationToken token)=>(await ReadPagesAsync<EquityHoldingRow>(new("equity-events",key.Market,key.Ticker),token)).Rows;
    public async Task<List<EquityReportDocument>> EquityReportsAsync(EtfKey key,CancellationToken token)=>(await ReadPagesAsync<EquityReportDocument>(new("equity-reports",key.Market,key.Ticker),token)).Rows;
    private BackgroundRequest? pendingReportSearch;
    private EtfKey? pendingReportKey;
    private readonly Dictionary<EtfKey,BackgroundRequest> reportSearches=[];
    public async Task<EquityReportSearch> QueueEquityReportsAsync(EtfKey key,CancellationToken token)
    {
        var today=DateOnly.FromDateTime(CRS.Timing.BeijingClock.Now.DateTime);
        var payload=JsonSerializer.Serialize(new EtfRequest("equity-report-search",key.Market,key.Ticker,From:today.AddDays(-400),To:today));
        if(pendingReportSearch is not null&&pendingReportKey!=key)throw new InvalidDataException("上次报告检索受理情况未确认，请先用原股票重试。");
        pendingReportKey=key;
        var request=pendingReportSearch??=(reportSearches.TryGetValue(key,out var existing)?existing:new(WorkerProtocol.Version,Guid.NewGuid(),"RunNow",Plugin,"equity-report-search",Payload:payload));
        var reply=await SendAsync(request,token);
        if(reply.Code is not ("Accepted" or "Succeeded" or "RetryDeferred")&&reply.Receipt is null){pendingReportSearch=null;pendingReportKey=null;throw new InvalidDataException("后台未接受报告检索："+reply.Code);}
        pendingReportSearch=null;pendingReportKey=null;
        if(reply.Receipt?.State=="Completed")reportSearches.Remove(key);else reportSearches[key]=request;
        return new(request.RequestId,reply.Receipt?.State??reply.Code,reply.Receipt?.Code??reply.Code);
    }
    public Task SaveEquityWatchAsync(EquityWatch watch,CancellationToken token)=>RunAsync("equity-watch",new("equity-watch",EquityWatch:watch),token);
    public Task SyncEquityAsync(CancellationToken token)=>RunAsync("equity-disclosure-sync",new("equity-sync"),token);
    // 独立操作名让旧Worker明确拒绝；不能让它忽略新增基线字段后按旧规则批准。
    public Task ReviewEquityAsync(EquityReview review,CancellationToken token)=>RunAsync("equity-review",new("equity-review-bound",EquityReview:review),token);
    public Task SaveConfigurationAsync(EtfKey key,string name,string index,bool active,string reason,long expectedRevision,CancellationToken token)=>RunAsync("watchlist",new("watchlist",key.Market,key.Ticker,Name:name,Index:index,Active:active,Reason:reason,ConfigurationRevision:expectedRevision),token);
    public async Task<List<EtfHistoryPoint>> HistoryAsync(EtfKey? key,CancellationToken token)=>(await ReadPagesAsync<EtfHistoryPoint>(new("history",key?.Market,key?.Ticker),token)).Rows;
    public async Task<List<SharePoint>> PointsAsync(EtfKey key,CancellationToken token)=>(await ReadPagesAsync<SharePoint>(new("points",key.Market,key.Ticker),token)).Rows;
    public async Task<CoverageReport> CoverageAsync(EtfKey key,DateOnly from,DateOnly to,CancellationToken token)
    {
        var result=await ReadPagesAsync<CoverageDay>(new("coverage",key.Market,key.Ticker,from,to),token);
        var metadata=JsonSerializer.Deserialize<CoverageReport>(result.Metadata??"")??throw new InvalidDataException("覆盖率口径缺失。");
        return metadata with{Days=result.Rows};
    }
    public async Task<List<CollectionAttempt>> CollectionAttemptsAsync(EtfKey key,DateOnly from,DateOnly to,CancellationToken token)
        =>(await ReadRangeAsync<CollectionAttempt>(new("collection-attempts",key.Market,key.Ticker,from,to),token)).Rows;
    public async Task<List<EtfAcceptance>> AcceptanceAsync(DateOnly through,CancellationToken token)
    {
        var capabilities=await EnsureCapabilitiesAsync(token);
        if(capabilities is null||!capabilities.Capabilities.Contains(EtfQueryCapabilities.BatchAcceptance,StringComparer.Ordinal))
            throw new InvalidDataException("后台未声明已知版本的批量验收能力，请更新后台插件。");
        var query=new EtfRequest("acceptance-batch",To:through,Count:capabilities.MaximumPageCount);
        var result=capabilities.Capabilities.Contains(EtfQueryCapabilities.AsyncResearch,StringComparer.Ordinal)
            ?await ReadResearchPagesAsync<EtfAcceptance>(query,token)
            :await ReadPagesAsync<EtfAcceptance>(query,token);
        var metadata=JsonSerializer.Deserialize<EtfAcceptanceBatchMetadata>(result.Metadata??"null");
        if(metadata is null||metadata.Version!=1||metadata.Through!=through||metadata.ExpectedEtfs!=result.Rows.Count
            ||result.Rows.Any(x=>x.Through!=through)||result.Rows.Select(x=>(x.Market,x.Ticker)).Distinct().Count()!=result.Rows.Count
            ||metadata.PoolFingerprint!=EtfAcceptanceBatchMetadata.Fingerprint(result.Rows))
            throw new InvalidDataException("批量验收版本、配置池或分页结果不完整，拒绝返回部分验收。");
        return result.Rows;
    }
    /// <summary>写操作先持久接受；响应丢失后沿用原ID、原参数，禁止新操作冒充重试。</summary>
    private async Task<Guid> RunAsync(string job,EtfRequest value,CancellationToken token)
    {
        var payload=EtfBusinessProtocol.WriteRequest(value);
        var previous=commands.Find(Plugin,job);
        if(previous is not null&&previous.Payload!=payload)
        {
            // 参数改变前只核对旧请求；UnknownRequest不证明旧提交从未到达，不能借此换ID。
            var status=await SendAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetCommand",RelatedRequestId:previous.RequestId),token);
            if(status.Code!="Ok"||status.Receipt is not{State:"Completed"} prior||prior.RequestId!=previous.RequestId)
                throw new InvalidDataException("该任务的上次结果尚未确认，请保留原参数或到任务中心核对；其它任务仍可操作。");
            commands.Forget(previous);
        }
        BackgroundCommandTracker.Lease lease;
        try{lease=commands.Acquire(Plugin,job,payload);}
        catch(BackgroundCommandTrackingException error)
        {throw new InvalidDataException(error.Reason=="Capacity"?"待确认操作已达上限，请先到任务中心核对。":"该任务仍有待确认操作，请保留原参数重试或到任务中心核对。",error);}
        using var tracking=lease;var request=lease.Request;
        var reply=await SendAsync(request,token);
        if(reply.Receipt is{} initial&&initial.RequestId!=request.RequestId)throw new InvalidDataException("后台回执身份不一致，请保留原请求核对。");
        if(reply.Code is not ("Accepted" or "Succeeded" or "RetryDeferred") && reply.Receipt?.State!="Completed")
        {
            var rejected=reply.Code is "Forbidden" or "InvalidRequest" or "ManualOnly" or "ParametersRequired" or "JobUnavailable" or "PluginBusy" or "Maintenance";
            if(lease.FirstAttempt&&rejected){commands.Forget(request);throw new InvalidDataException("后台未接受本次操作："+reply.Code);}
            throw new InvalidDataException("无法确认后台是否受理，请保留原请求到任务中心核对。");
        }
        while(reply.Receipt?.State!="Completed")
        {
            if(reply.Receipt is {State:"Pending",Code:"RetryDeferred"})
            {
                throw new InvalidDataException("后台已尝试执行，当前等待重试；原请求已保留，无需重复提交。请到“任务中心 → 当前任务”查看等待原因和重试时间。");
            }
            await Task.Delay(750,token);
            reply=await SendAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetCommand",RelatedRequestId:request.RequestId),token);
            if(reply.Code!="Ok" || reply.Receipt is null||reply.Receipt.RequestId!=request.RequestId)throw new InvalidDataException("无法确认后台任务，请保留原参数重试。");
        }
        commands.Forget(request);
        if(reply.Receipt.Code=="AlreadyRunning")throw new InvalidDataException("同一任务已有执行中或待执行请求，本次未重复创建。请到“任务中心 → 当前任务”查看实际状态；原请求及日期区间保持不变。");
        if(reply.Receipt.Code=="Rejected")throw new InvalidDataException("配置未保存：输入不符合要求或已被其它窗口修改，请刷新目录后重新选择并重试。");
        if(reply.Receipt.Code!="Succeeded")throw new InvalidDataException("后台任务结果："+reply.Receipt.Code+"；已提交事实保留，详情见执行记录。");
        return request.RequestId;
    }
    public async Task<SyncReport> SyncAsync(DateOnly from,DateOnly to,CancellationToken token)
    {await RunAsync("official-share-sync",new("sync",From:from,To:to),token);return new(to.DayNumber-from.DayNumber+1,0);}
    public Task ReviewAsync(string id,bool accept,string reviewer,bool comparable,CancellationToken token)=>RunAsync("review",new("review",Revision:id,Accept:accept,Reviewer:reviewer,Comparable:comparable),token);
    public Task MembershipAsync(EtfKey key,string name,string index,bool active,string reason,CancellationToken token)=>RunAsync("watchlist",new("watchlist",key.Market,key.Ticker,Name:name,Index:index,Active:active,Reason:reason),token);

    /// <summary>只写用户选择的本地导出文件，完整哈希匹配后原子替换目标。</summary>
    public Task ExportEvidenceAsync(string revision,bool original,string destination,CancellationToken token)=>ExportEvidenceCoreAsync(new("export",Revision:revision,Original:original),destination,token);
    private async Task ExportEvidenceCoreAsync(EtfRequest request,string destination,CancellationToken token)
    {
        var target=Path.GetFullPath(destination);
        // 即使管理员选择错误位置，也不能让导出覆盖程序、服务库或桌面私有数据。
        foreach(var directory in new[]{AppContext.BaseDirectory,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"CRS","Background"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CRS")})
            if(target.StartsWith(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("不能把导出文件写入程序或受保护的数据目录。");
        for(var parent=new DirectoryInfo(Path.GetDirectoryName(target)!);parent is not null;parent=parent.Parent)
            if(parent.Exists && parent.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException("导出目录不能包含链接。");
        var temporary=target+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,16384,true);
            var offset=0;string? expected=null;long? length=null;
            while(true)
            {
                var chunk=await QueryAsync<EvidenceChunk>(request with{Offset=offset},token);
                expected??=chunk.Hash;length??=chunk.Length;
                if(chunk.Hash!=expected || chunk.Length!=length || chunk.Length>8*1024*1024 || chunk.Offset!=offset || chunk.Bytes.Length>16384 || offset+chunk.Bytes.Length>length)
                    throw new InvalidDataException("证据分块不一致。");
                hash.AppendData(chunk.Bytes);await output.WriteAsync(chunk.Bytes,token);offset+=chunk.Bytes.Length;
                if(offset==length)break;
                if(chunk.Bytes.Length==0)throw new InvalidDataException("证据分块未前进。");
            }
            if(Convert.ToHexString(hash.GetHashAndReset())!=expected)throw new InvalidDataException("证据哈希不匹配。");
            output.Flush(true);await output.DisposeAsync();token.ThrowIfCancellationRequested();File.Move(temporary,target,true);
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
}
