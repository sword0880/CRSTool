using System.Text.Json;
using CRS.Plugins.NationalTeam.Jobs;
using CRS.Plugins.NationalTeamWatch.Application;
using CRS.Plugins.NationalTeamWatch.Domain;
using CRS.Plugins.NationalTeamWatch.Infrastructure;

internal static class StructuredMarketChecks
{
    public static async Task RunAsync(string root)
    {
        var data=Path.Combine(root,"data");
        var rawPath=Path.Combine(root,"raw");
        var raw=new RawEvidenceStore(rawPath);
        var key=new EtfKey("SSE","510300");
        var day=new DateOnly(2026,10,14);
        var context=new ExitAlertJobChecks.Context(root);
        var sourceUri=new Uri("https://www.sse.com.cn/synthetic-structured-market");
        string original,normalized,shared,broken,activity;
        using(var repository=TestMarketData.Open(data,raw))
        {
            foreach(var fund in repository.Configuration().Where(x=>x.Ticker!=key.Ticker))
                repository.SetMembership(new(fund.Market,fund.Ticker),fund.Name,fund.IndexGroup,false,"结构化留存验证");
            shared=raw.Save("shared and retained by a different source"u8.ToArray());
            var calendar=repository.RecordFetch(shared,sourceUri.AbsoluteUri);
            repository.ImportCalendar(calendar,[(key.Market,day),(key.Market,day.AddDays(1))],default);

            original=raw.Save("ETF original"u8.ToArray());
            normalized=raw.Save("ETF normalized"u8.ToArray());
            var fetch=repository.RecordFetch(normalized,sourceUri.AbsoluteUri,original,"OfficialSseEtfJson","sse-etf-json-v1");
            repository.ImportShares(fetch,[new(key,day,100,"万份")],default);

            activity=raw.Save("SSE synthetic turnover"u8.ToArray());
            repository.SaveMarketActivity("SSE",day,new(sourceUri,"SSE synthetic turnover"u8.ToArray(),"SSE",day,new("SSE",day,100,10)));
            repository.SaveMarketActivity("SZSE",day,new(sourceUri,"shared and retained by a different source"u8.ToArray(),"SZSE",day,new("SZSE",day,200,20)));

            broken=raw.Save("corrupt fixture original"u8.ToArray());
            var missing=repository.RecordFetch(broken,sourceUri.AbsoluteUri,original,"OfficialSzseEtfJson","szse-etf-json-v1");
            File.WriteAllText(Path.Combine(rawPath,broken+".raw"),"corrupted content");
            repository.MarkFailed(missing);
            repository.ReconcileEvidenceIntegrity();
        }

        await using(var session=new NationalTeamBackgroundSession(context,new ExitAlertJobChecks.NoHttp()))
        {
            await session.StartAsync(default);
            var payload=JsonSerializer.Serialize(new EtfRequest("compact-daily-market"));
            var compact=await session.ExecuteAsync("evidence-integrity",payload,default);
            Require(compact.Status=="Succeeded"&&compact.Checkpoint!.Contains("records=3;files=2;"),"迁移只删除受信且无共享引用的文件");
            Require(raw.Verify(original)&&raw.Verify(shared)&&!raw.Verify(normalized)&&!raw.Verify(activity)
                &&File.Exists(Path.Combine(rawPath,broken+".raw")),"保留共享文件、异常登记及原件");
            var retry=await session.ExecuteAsync("evidence-integrity",payload,default);
            Require(retry.Checkpoint!.Contains("records=0;files=0;"),"重新执行无重复删除");
            Require((await session.ExecuteAsync("evidence-integrity",null,default)).Status=="Succeeded","完整性巡检接受显式的结构化留存");
        }

        using(var repository=TestMarketData.Open(data,raw))
        {
            Require(repository.Evidence().Single(x=>x.TradeDate==day.ToString("yyyy-MM-dd")).StructuredOnly,"ETF 证据保留结构化标记");
            Require(repository.Points(key).Any(x=>x.Date==day),"ETF 份额历史可读取");
            Require(repository.MarketActivity().Single().AmountYuan==300,"成交合计保持");
            var knowledge=repository.MarketActivityKnowledge(day,day,null);
            Require(knowledge.Revisions.All(x=>x.StructuredOnly&&!x.EvidenceHealthy&&x.State==MarketCycleObservationState.Accepted),"成交研究可读取，原件核验状态保持未保留");
            Require(!repository.AlertOverview().DataAcceptancePassed,"正式提醒验收门槛关闭");

            var next=day.AddDays(1);
            var newActivity="new turnover, structured only"u8.ToArray();
            repository.SaveMarketActivity("SSE",next,new(sourceUri,newActivity,"SSE",next,new("SSE",next,400,40)));
            Require(repository.MarketActivityRevisions().Any(x=>x.Date==next&&x.StructuredOnly)
                &&!raw.Verify(CRS.Common.Integrity.ContentFingerprint.Sha256(newActivity)),"新成交写入结构化记录且不产生原件");
        }

        await using var app=NationalTeamApplicationComposition.Create(new QueryOnlyContext(),()=>TestMarketData.Open(data,raw),raw);
        await app.InitializeAsync(default);
        var newShareDay=day.AddDays(1);
        var shareSource=new Shares(key,newShareDay,sourceUri);
        app.Etf.SetOfficialSource(shareSource);
        var count=Directory.GetFiles(rawPath).Length;
        var sync=await app.Etf.SyncAsync(newShareDay,newShareDay,default);
        Require(sync.ReceivedRows==1&&(await app.Etf.EvidenceAsync(key,newShareDay,newShareDay,default)).Single().StructuredOnly
            &&Directory.GetFiles(rawPath).Length==count,"新 ETF 份额保留结构化记录且不创建源响应或规范化文件");
        await NoOriginals(Path.Combine(root,"no-originals"));
    }

    private static async Task NoOriginals(string root)
    {
        var rawPath=Path.Combine(root,"raw");
        var raw=new RawEvidenceStore(rawPath);
        var key=new EtfKey("SSE","510300");
        var day=new DateOnly(2026,10,14);
        using(var repository=TestMarketData.Open(Path.Combine(root,"data"),raw))
        {
            var hash=raw.Save("shared manual original"u8.ToArray());
            var fetch=repository.RecordFetch(hash,"https://www.sse.com.cn/synthetic-manual");
            repository.ImportCalendar(fetch,[(key.Market,day)],default);
            repository.ImportShares(fetch,[new(key,day,100,"万份")],default);
        }
        Directory.CreateDirectory(Path.Combine(rawPath,"old"));
        File.WriteAllText(Path.Combine(rawPath,"old","unregistered.txt"),"legacy");
        var context=new ExitAlertJobChecks.Context(root);
        await using(var session=new NationalTeamBackgroundSession(context,new ExitAlertJobChecks.NoHttp()))
        {
            await session.StartAsync(default);
            var result=await session.ExecuteAsync("evidence-integrity",JsonSerializer.Serialize(new EtfRequest("discard-originals")),default);
            Require(result.Checkpoint!.Contains("files=2;")&&!Directory.EnumerateFileSystemEntries(rawPath).Any(),
                "永久留存禁用后清除共享原件和未登记文件");
            var pointRequest=new EtfRequest("evidence",key.Market,key.Ticker,day,day);
            var page=JsonSerializer.Deserialize<EtfQueryPage>(await session.QueryAsync(JsonSerializer.Serialize(pointRequest),default))!;
            var row=JsonSerializer.Deserialize<EvidenceRow[]>(page.Items)!.Single();
            Require(row.StructuredOnly&&row.State=="Accepted","原件弃用后结构化份额仍可读取");
            var denied=false;
            try{await session.QueryAsync(JsonSerializer.Serialize(new EtfRequest("export",Revision:row.RevisionId)),default);}
            catch(InvalidDataException e) when(e.Message.Contains("原件不可导出")){denied=true;}
            Require(denied,"弃用原件明确关闭导出");
        }
        await using var reopened=new NationalTeamBackgroundSession(context,new ExitAlertJobChecks.NoHttp());
        await reopened.StartAsync(default);
        File.WriteAllText(Path.Combine(rawPath,"leftover.tmp"),"legacy residue");
        var repeat=await reopened.ExecuteAsync("evidence-integrity",null,default);
        Require(repeat.Checkpoint!.Contains("originalRetention=Disabled;files=1;")&&!Directory.EnumerateFileSystemEntries(rawPath).Any(),
            "重启保留永久策略，后台巡检继续清理遗留文件");
    }

    private static void Require(bool result,string name)
    {
        if(!result)throw new InvalidDataException(name);
        Console.WriteLine("PASS "+name);
    }

    private sealed class Shares(EtfKey key,DateOnly day,Uri uri):IOfficialShareSource
    {
        public Task<SourceDay> FetchAsync(DateOnly date,CancellationToken token)
            =>Task.FromResult(new SourceDay(day,[new(uri,"new ETF original"u8.ToArray(),[new(key,day,101,"万份")])]));
    }
}
