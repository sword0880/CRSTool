using System.Security.Cryptography;
using System.Text;
using CRS.Application;
using CRS.Application.Abstractions;
using CRS.Domain;
using CRS.Infrastructure;
using CRS.Plugins.NationalTeam.Jobs;
using CRS.Plugins.NationalTeamWatch.Infrastructure;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Jobs;
using Dapper;

Console.OutputEncoding=new UTF8Encoding(false);
if(args is not ["--isolated"] || !Console.IsInputRedirected || !Console.IsOutputRedirected)return 2;
try
{
    using(var cluster=new LocalCluster())
    {
        cluster.Start();
        using var vault=await DesktopSmokeVault.CreateIsolatedAsync(cluster.Root,cluster.Connect);
        using var db=cluster.Connect();
        var store=(LocalStore)vault.Repository;
        var jobs=NationalTeamStorageProviders.IsolatedPostgres(cluster.Connect).Create("postgresql");
        var marketPath=Path.Combine(cluster.Root,"national");
        var raw=new RawEvidenceStore(Path.Combine(cluster.Root,"raw"));
        var marketKey=RandomNumberGenerator.GetBytes(32);
        var watchKey=RandomNumberGenerator.GetBytes(32);
        WatchStore Watch()=>new(Path.Combine(cluster.Root,"watch"),watchKey,native:cluster.Connect);
        using(Watch()){}
        using(jobs.OpenMarket(marketPath,raw,marketKey)){}
        using(jobs.OpenSourcePolicy(marketPath)){}
        var operations=new DesktopOperations(store,"",vault);
        var number=0;
        Console.WriteLine("ready");
        while(Console.ReadLine() is {} command && command!="exit")
        {
            try
            {
                number++;
                if(command=="ledger")
                {
                    using var batch=operations.BeginCalculation(new Rates(),"IBKR",2025);
                    var result=batch.Calculator.Calculate([Path.Combine(AppContext.BaseDirectory,"ibkr_activity.xml")],2025,true,true);
                    batch.Commit(result,default);
                    var summary=store.Load(result.SnapshotId).Summary;
                    var count=db.ExecuteScalar<int>("SELECT count(*) FROM crs_ledger.calculations");
                    var workspace=await vault.CreatePerformanceUseCases(false).LoadAsync();
                    if(summary!=result.Summary || workspace.Data.Events.Length<2 || summary.GainCny==0 || count==0)throw new InvalidDataException();
                    Console.WriteLine($"ok {count} 次计算 · 收益 {summary.GainCny:N2} 元 · 股息 {summary.DividendCny:N2} 元");
                }
                else if(command=="watch")
                {
                    var id=(9000000000L+number).ToString();
                    using(var watch=Watch())
                    {
                        void Ask(WatchRequest request)=>watch.Access(request,WatchProtocol.Encode(request),default);
                        Ask(new("author-save",Author:new Author(id,"测试作者 "+number),ChangeId:Guid.NewGuid()));
                        var opinion=new Opinion(Guid.NewGuid(),id,new("沪市","600001","样本","合成"),WatchProtocol.BeijingNow.AddMinutes(-1),
                            Stance.Bullish,Attribution.Author,"合成观点","合成来源",$"https://xueqiu.com/{id}/111");
                        Ask(new("opinion-save",Opinion:opinion,ChangeId:Guid.NewGuid()));
                    }
                    using var again=Watch();
                    var count=db.ExecuteScalar<int>("SELECT count(*) FROM crs_watch.opinions");
                    if(!again.IsActiveAuthor(id)||db.ExecuteScalar<int>("SELECT count(*) FROM crs_watch.opinions WHERE account=@id",new{id})!=1)
                        throw new InvalidDataException();
                    Console.WriteLine($"ok 测试作者 {number} · 已回读 {count} 条观点");
                }
                else if(command=="national")
                {
                    var day=new DateOnly(2025,1,1).AddDays(number);
                    using(var market=jobs.OpenMarket(marketPath,raw,marketKey))
                    {
                        var source=new CRS.Plugins.NationalTeamWatch.Application.MarketActivitySource(
                            new("https://www.sse.com.cn/synthetic-activity"),Encoding.UTF8.GetBytes("sample"+number),"SSE",day,new("SSE",day,12345.67m,98765));
                        market.SaveMarketActivity("SSE",day,source);
                        market.SaveMarketActivity("SSE",day,source);
                    }
                    using var again=jobs.OpenMarket(marketPath,raw,marketKey);
                    var rows=again.MarketActivityRevisions();
                    var row=rows.Single(r=>r.Date==day);
                    if(row.AmountYuan!=12345.67m || row.VolumeShares!=98765 || !again.VerifiedMarketActivityDates(day,day).Contains(("SSE",day)))
                        throw new InvalidDataException();
                    Console.WriteLine($"ok {rows.Count} 条成交记录 · {row.AmountYuan:N2} 元 · 去重及原件校验通过");
                }
                else Console.WriteLine("invalid");
            }
            catch(Exception){Console.WriteLine("failed");}
        }
    }
    Console.WriteLine("closed");
    return 0;
}
catch(Exception e)
{
    Console.WriteLine(e is InvalidOperationException && e.Message is "initdb" or "pg_ctl" ? "failed "+e.Message : "failed");
    return 1;
}

internal sealed class Rates:IExchangeRateProvider
{
    public string Fingerprint=>"synthetic";
    public AppliedRate Get(int year,string currency)=>new(year,currency,1,"synthetic","","",null,null,false,true);
}
