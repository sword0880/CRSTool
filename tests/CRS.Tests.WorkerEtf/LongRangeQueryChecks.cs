using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRS.Plugin.Abstractions;
using CRS.Plugins.NationalTeam.Jobs;
using CRS.Plugins.NationalTeamWatch;
using CRS.Plugins.NationalTeamWatch.Application;
using CRS.Plugins.NationalTeamWatch.Domain;
using CRS.Plugins.NationalTeamWatch.Infrastructure;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;
using Microsoft.Data.Sqlite;

/// <summary>独立 SQLite 与真实后台会话。正式环境入口只读默认管道，不接触用户数据库。</summary>
internal static class LongRangeQueryChecks
{
    private static void Check(bool ok,string label)
    {
        if(!ok)throw new InvalidDataException(label);
        Console.WriteLine("PASS "+label);
    }

    public static async Task Live()
    {
        var client=new BackgroundPipeClient();
        using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token=stop.Token;
        var before=await client.SendAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetHealth"),token);
        var pages=new List<EtfQueryPageMeasurement>();
        var api=new WorkerEtfWorkspace(client,pages.Add);
        var today=DateOnly.FromDateTime(CRS.Timing.BeijingClock.Today);
        var start=today.AddDays(-365);
        var key=new EtfKey("SSE","510050");
        var coverage=await api.CoverageAsync(key,start,today,token);
        var attempts=await api.CollectionAttemptsAsync(key,start,today,token);
        Check(coverage.Days.Count==coverage.RegisteredTradingDays&&attempts.Select(x=>x.Id).Distinct().Count()==attempts.Count
            &&attempts.All(x=>x.Date>=start&&x.Date<=today&&x.Ticker==key.Ticker&&x.Market==key.Market),
            $"覆盖率 {coverage.Days.Count} 日，采集尝试 {attempts.Count} 条");
        var filter=new ExitAlertFilter(From:today.AddDays(-90),To:today);
        var events=await api.AlertEventsAsync(filter,token);
        Check(events.Select(x=>x.Id).Distinct().Count()==events.Count&&events.All(x=>x.FirstTradeDate<=today&&x.LastTradeDate>=filter.From),
            $"预警 {events.Count} 条，范围与去重");
        var overview=await api.AlertOverviewAsync(token);
        Console.WriteLine($"概览 {overview.MonitoredFunds} 只");
        var report=await api.IndustryPeReportAsync(today.AddDays(-400),today,token);
        var points=report.Rows.Sum(x=>x.Curve.Count(p=>p.RollingWeighted!=null));
        Check(report.Rows.SelectMany(r=>r.Curve).Where(x=>x.State=="QualityBlocked").All(x=>x.RollingWeighted==null&&x.RollingMedian==null)
            &&report.Rows.Where(x=>x.State=="QualityBlocked").All(x=>x.PublishedSeriesPercentile==null&&x.PublishedMedianSeriesPercentile==null),
            $"隔离 Q15 日期 {report.BlockedDays} 天");
        Check(report.Rows.Count==11&&report.Rows.All(x=>x.Curve.Select(p=>p.Date).SequenceEqual(report.Rows[0].Curve.Select(p=>p.Date))),
            $"行业 {report.Rows.Count} 个，每行业 {report.Rows[0].Curve.Count} 点，加权值 {points}，结构化 {report.StructuredOnly}");
        var after=await client.SendAsync(new(WorkerProtocol.Version,Guid.NewGuid(),"GetHealth"),token);
        Check(before.Health?.State=="Running"&&after.Health?.State=="Running"&&before.Health.ProcessId==after.Health.ProcessId,
            $"Worker PID {after.Health?.ProcessId}，合计 {pages.Count} 页");
    }

    public static async Task Run()
    {
        var date=new DateOnly(2025,1,2);
        var root=Path.Combine(Path.GetTempPath(),"CRS.LongRanges",Guid.NewGuid().ToString("N"));
        var data=Path.Combine(root,"data");
        var context=new Context(root);
        using(var repo=new MarketRepository(data,new RawEvidenceStore(Path.Combine(root,"raw")),approvalAuditKey:context.Key))
            repo.SetMembership(new("SSE","510050"),"测试","测试",true,"测试");
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(data,"market.db"),Pooling=false}.ToString());
        db.Open();
        var sample=new ExitAlertEvent("id","rule","scope","1",AlertLane.DataQuality,AlertSeverity.Info,AlertEvidenceKind.PendingQualityReview,
            date,date,"Resolved","Complete",true,"2025-01-02T01:00:00Z","2025-01-02T02:00:00Z","测试","描述","fingerprint",["omit"]);
        using(var cmd=db.CreateCommand())
        {
            cmd.CommandText="""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<10001)
                INSERT INTO etf_collection_attempt SELECT printf('%032d',i),'SSE','510050','2025-01-02','2025-01-02T02:00:00Z' FROM n;
                INSERT INTO etf_collection_transition(attempt_id,state,reason,updated_at)
                SELECT id,'Expected','ReviewedTradingDay','2025-01-02T02:00:00Z' FROM etf_collection_attempt;
                INSERT INTO nt_risk_event SELECT id,'rule',id,'1',trade_date,trade_date,'DataQuality','Resolved',started_at,
                json_set($payload,'$.Id',id) FROM etf_collection_attempt LIMIT 1201;
                """;
            cmd.Parameters.AddWithValue("$payload",JsonSerializer.Serialize(sample));
            cmd.ExecuteNonQuery();
        }
        await using var session=new NationalTeamBackgroundSession(context,new NoHttp());
        await session.StartAsync(default);
        async Task<List<T>> Read<T>(EtfRequest query)
        {
            var chunks=new List<ResearchRowBlock>();
            while(true)
            {
                var json=await session.QueryAsync(EtfBusinessProtocol.WriteRequest(query with{UseRowBlocks=true}),default);
                if(Encoding.UTF8.GetByteCount(json)>46000)throw new InvalidDataException("分页超限");
                var page=EtfBusinessProtocol.ReadResponse<EtfQueryPage>(json);
                chunks.AddRange(JsonSerializer.Deserialize<ResearchRowBlock[]>(page.Items)!);
                if(page.NextOffset is not {} next)break;
                query=query with{Offset=next,Snapshot=page.Snapshot};
            }
            return ResearchRowBlock.Unpack<T>(chunks,default);
        }
        var attempts=await Read<CollectionAttempt>(new("collection-attempts","SSE","510050",date,date,Count:2));
        Check(attempts.Count==10001&&attempts.Select(x=>x.Id).Distinct().Count()==10001,"超过万条与 2 MiB 的采集尝试完整回读");
        var alerts=await Read<ExitAlertEvent>(new("alert-events",AlertFilter:new(From:date,To:date),Count:1));
        Check(alerts.Count==1201&&alerts.All(x=>x.RevisionIds.Count==0),"超过千条的预警保留原有摘要投影");
        Check((await Read<ExitAlertEvent>(new("alert-events",AlertFilter:new(State:"Active")))).Count==0,"零匹配无旧行");
        var chunks=ResearchRowBlock.Pack(attempts,x=>JsonSerializer.Serialize(x),default).Select(x=>JsonSerializer.Deserialize<ResearchRowBlock>(x)!).ToArray();
        foreach(var broken in new[]{chunks[1..],chunks[..^1],chunks.Reverse().ToArray(),[chunks[0] with{Bytes=int.MaxValue}]})
        {
            try{ResearchRowBlock.Unpack<CollectionAttempt>(broken,default);throw new Exception("错误块被接受");}
            catch(InvalidDataException){}
        }
        Check(true,"拒绝缺首、缺尾、乱序和超限块");
        var at=new DateTimeOffset(2025,1,3,0,0,0,TimeSpan.Zero);
        var revision=new IndustryPeRevision("id",date,new("C01","能源",1,12m,13m,null,null),1,"Accepted",at,at,"cap",false);
        IndustryPeReport Calculate(IndustryPeRevision r)=>IndustryPeResearch.Calculate(date,date,at,[r],new Dictionary<DateOnly,bool?>{{date,true}},new string('A',64));
        try{Calculate(revision);throw new Exception("未留存策略不明确时仍使用损坏原件");}catch(InvalidDataException){}
        var blocked=Calculate(revision with{QualityBlocked=true});
        var row=blocked.Rows.Single(x=>x.Code=="C01");
        Check(blocked.BlockedDays==1&&row.Curve.Single() is {State:"QualityBlocked",RollingWeighted:null,RollingMedian:null}
            &&row.LatestRollingWeighted==null&&row.PublishedSeriesPercentile==null&&row.PriorSamples==0,"Q15 记录按日断线，拒绝将受阻数据计入样本");
        var report=Calculate(revision with{StructuredOnly=true});
        Check(report.StructuredOnly&&report.Rows.Single(x=>x.Code=="C01").LatestRollingWeighted==12m&&report.Rows.All(x=>x.PublishedSeriesPercentile==null),
            "仅结构化研究保留公布值与样本门槛，非策略性原件异常仍拒绝");
    }
    private sealed class Context(string path):IBackgroundHostContext
    {
        public readonly byte[] Key=RandomNumberGenerator.GetBytes(32);
        public string PluginId=>"crs.national-team";
        public string DataDirectory=>path;
        public byte[] OpenDataKey()=>Key.ToArray();
    }
    private sealed class NoHttp:IPluginHttpGateway
    {
        public Task<PublicHttpResponse> GetAsync(Uri uri,CancellationToken token)=>throw new Exception("禁止联网");
    }
}
