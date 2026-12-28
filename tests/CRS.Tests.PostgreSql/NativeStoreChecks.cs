using CRS.Domain;
using CRS.Storage.Native;
using System.Security.Cryptography;
using System.Data.Common;
using CRS.Application;
using CRS.Application.Abstractions;
using CRS.ExchangeRates;
using CRS.Infrastructure;
using CRS.Plugins.NationalTeam.Jobs;
using CRS.Plugins.NationalTeamWatch.Application;
using CRS.Plugins.NationalTeamWatch.Infrastructure;
using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Jobs;
using Dapper;
using Npgsql;

/// <summary>只使用为本次运行创建的随机测试库。任何错误均不允许复用已有数据库。</summary>
internal static class NativeStoreChecks
{
    internal static async Task Run()
    {
        var root=Directory.CreateTempSubdirectory("crs-native-").FullName;
        var database="crs_isolated_"+Guid.NewGuid().ToString("N");
        var cfg=new NpgsqlConnectionStringBuilder
        {
            Host="127.0.0.1", Port=56339, Username="crstest", Database="postgres", Pooling=false,
            SslMode=SslMode.Disable,Timeout=5,RequireAuth="ScramSHA256",
            Password=Environment.GetEnvironmentVariable("CRS_TEST_PG_PASSWORD")??throw new InvalidOperationException("需要临时实例口令。")
        };
        using var admin=new NpgsqlConnection(cfg.ConnectionString);
        admin.Execute("CREATE DATABASE "+database);
        cfg.Database=database;
        DbConnection Connect()=>new NpgsqlConnection(cfg.ConnectionString);
        var failed=false;
        TaxSummary? baseline=null;
        try
        {
            using(var first=Connect()) Check(NativeSession.Target(first)==database);
            foreach(var invalid in new[]{
                new NpgsqlConnectionStringBuilder(cfg.ConnectionString){Database="postgres"},
                new NpgsqlConnectionStringBuilder(cfg.ConnectionString){Host="192.0.2.1"},
                new NpgsqlConnectionStringBuilder(cfg.ConnectionString){RequireAuth=null}})
            {
                using var bad=new NpgsqlConnection(invalid.ConnectionString);
                try { NativeSession.Target(bad); }
                catch(InvalidOperationException e) when(!e.Message.Contains(cfg.Password!,StringComparison.Ordinal)) { continue; }
                throw new InvalidOperationException("隔离实例限制失效。");
            }
            Console.WriteLine("PASS 拒绝普通库、远程主机和缺少 SCRAM 的配置");
            var badLogin=new NpgsqlConnectionStringBuilder(cfg.ConnectionString){Password=Convert.ToHexString(RandomNumberGenerator.GetBytes(24))};
            var invalidFolder=Path.Combine(root,"invalid");
            try
            {
                using var rejected=new WatchStore(invalidFolder,new byte[32],native:()=>new NpgsqlConnection(badLogin.ConnectionString));
                throw new InvalidOperationException("错误口令被接受。");
            }
            catch(PostgresException e) when(e.SqlState=="28P01")
            {
                Check(!e.ToString().Contains(badLogin.Password!,StringComparison.Ordinal) && !File.Exists(Path.Combine(invalidFolder,"opinions.db")));
                Console.WriteLine("PASS 错误口令拒绝、无凭据回显和本地库回退");
            }
            foreach(var pg in new[]{false,true})
            {
                var folder=Path.Combine(root,pg?"pg":"local");
                Func<DbConnection>? factory=pg?Connect:null;
                foreach(var area in new[]{"watch","national","ledger"})
                {
                    try
                    {
                        switch(area)
                        {
                            case "watch": Watch(folder,factory);break;
                            case "national": National(folder,factory);break;
                            case "ledger":
                                var summary=await Ledger(folder,factory);
                                if(pg) Check(summary==baseline);
                                else baseline=summary;
                                break;
                        }
                        Console.WriteLine($"PASS {area} {(pg?"PostgreSQL":"SQLite")}");
                    }
                    catch(Exception e)
                    {
                        failed=true;
                        Console.WriteLine($"FAIL {area} {pg} {e.GetType().Name} {e.Message}");
                        Console.WriteLine(string.Join('\n',(e.StackTrace??"").Split('\n')
                            .Where(line=>line.Contains("CRS.")).Take(4)));
                    }
                }
            }
            using var inspect=Connect();
            foreach(var schema in new[]{"crs_ledger","crs_watch","crs_national","crs_sources"})
            {
                var count=inspect.ExecuteScalar<int>("SELECT count(*) FROM pg_tables WHERE schemaname=@schema",new{schema});
                Console.WriteLine($"{schema} tables={count}");
                if(count<2)failed=true;
            }
            if(failed)throw new InvalidOperationException("原生库回归未通过。");
            Check(inspect.ExecuteScalar<int>("SELECT count(*) FROM crs_ledger.calculations")==3);
            Check(inspect.ExecuteScalar<int>("SELECT count(*) FROM crs_ledger.performance_documents")==1);
            Check(!inspect.ExecuteScalar<string>("SELECT cookie FROM crs_watch.login_session")!.Contains("fixture"));
            Check(inspect.ExecuteScalar<int>("SELECT count(*) FROM crs_watch.opinions")==1);
            Check(inspect.ExecuteScalar<int>("SELECT count(*) FROM crs_national.security_master WHERE ticker='799999'")==1);
            Check(!Directory.EnumerateFiles(Path.Combine(root,"pg"),"*.db",SearchOption.AllDirectories)
                .Any(path=>Path.GetFileName(path)!="crs.db"));
            Reject(()=>new WatchStore(Path.Combine(root,"local","watch"),new byte[32],native:Connect).Dispose());
            Console.WriteLine("PASS 原生表独立回读，未建立插件 SQLite 影子库");
            // 在所有连接释放后复制本次临时库。篡改副本，确认来源不受影响。
            var replica="crs_isolated_"+Guid.NewGuid().ToString("N");
            admin.Execute($"CREATE DATABASE {replica} TEMPLATE {database}",commandTimeout:180);
            try
            {
                var copy=new NpgsqlConnectionStringBuilder(cfg.ConnectionString){ Database=replica };
                using var recovered=new NpgsqlConnection(copy.ConnectionString);
                foreach(var table in new[]{"crs_ledger.calculations","crs_ledger.performance_documents","crs_watch.opinions",
                    "crs_national.security_master","crs_sources.crs_meta"})
                {
                    var digest=$"SELECT md5(string_agg(to_jsonb(t)::text,',' ORDER BY to_jsonb(t)::text)) FROM {table} t";
                    var expected=inspect.ExecuteScalar<string>(digest);
                    Check(expected!=null && expected==recovered.ExecuteScalar<string>(digest));
                }
                var providers=NationalTeamStorageProviders.IsolatedPostgres(()=>new NpgsqlConnection(copy.ConnectionString));
                using(var policy=providers.Create("postgresql").OpenSourcePolicy(Path.Combine(root,"restore")))
                    Check(policy.Read("www.sse.com.cn").Failures==1);
                recovered.Execute("UPDATE crs_watch.crs_meta SET format=999");
                Reject(()=>new WatchStore(Path.Combine(root,"restore"),new byte[32],native:()=>new NpgsqlConnection(copy.ConnectionString)).Dispose());
                Check(inspect.ExecuteScalar<int>("SELECT format FROM crs_watch.crs_meta")==1);
                Console.WriteLine("PASS 隔离整库副本数据核对、重开和异常格式拒绝");
            }
            finally { admin.Execute("DROP DATABASE "+replica); }
        }
        finally
        {
            admin.Execute("DROP DATABASE "+database,commandTimeout:180);
            // 只回收本次生成的合成目录，不接受调用方提供的路径。
            Directory.Delete(root,recursive:true);
        }
    }

    private static void Watch(string folder, Func<DbConnection>? factory)
    {
        var key=RandomNumberGenerator.GetBytes(32);
        var path=Path.Combine(folder,"watch");
        const string id="9000000001";
        using(var watch=new WatchStore(path,key,native:factory))
        {
            WatchReply Ask(WatchRequest request)=>watch.Access(request,WatchProtocol.Encode(request),default);
            var req=new WatchRequest("author-save",Author:new Author(id,"合成 O'Brien $tag"){Group="测试组"},ChangeId:Guid.NewGuid());
            Ask(req);Ask(req);
            Check(Ask(new("authors")).Authors!.Count(a=>a.Account==id)==1);
            var stock=new Security("沪市","600001","合成样本","样例行业");
            var opinion=new Opinion(Guid.NewGuid(),id,stock,WatchProtocol.BeijingNow.AddHours(-1),Stance.Bullish,
                Attribution.Author,"合成观点","合成来源",$"https://xueqiu.com/{id}/111");
            Ask(new("opinion-save",Opinion:opinion,ChangeId:Guid.NewGuid()));
            Check(Ask(new("collection-monitor"){ MonitorFilter=new(Search:id) }).Monitor!.Rows.Single().Account==id);
            Ask(new("overview",new(Account:id)));
            Ask(new("stock-visibility",new()));
            var login=new WatchRequest("login-save"){Login=new(){Cookie="u=9000000001; xq_is_login=1; xq_a_token=fixture"}};
            Ask(login); Ask(login);
            Ask(new("portfolio"){Portfolio=new("ZH162137","preview",Group:"合成")});
            Check(Ask(new("portfolio"){Portfolio=new("",Group:"合成")}).Portfolio!.Total==1);
            watch.SaveTimeline(id,new("Read",WatchProtocol.BeijingNow,[],1),default);
        }
        using var again=new WatchStore(path,key,native:factory);
        Check(again.IsActiveAuthor(id));
        Check(again.ReadLoginCookie()!.Contains("fixture") && again.GetPortfolio(id,"ZH162137")!=null);
        if(factory!=null) Reject(()=>new WatchStore(path,RandomNumberGenerator.GetBytes(32),native:factory).Dispose());
    }

    private static void National(string folder, Func<DbConnection>? factory)
    {
        var key=RandomNumberGenerator.GetBytes(32);
        var path=Path.Combine(folder,"national");
        var provider=factory==null?new NationalTeamStorageProviders().Create("sqlite"):
            NationalTeamStorageProviders.IsolatedPostgres(factory).Create("postgresql");
        var raw=new RawEvidenceStore(Path.Combine(folder,"raw"));
        using(var market=provider.OpenMarket(path,raw,key))
        {
            market.SetMembership(new("SSE","799999"),"合成 ETF","合成",true,"隔离测试");
            Reject(()=>market.SaveConfiguration(new("SSE","799999"),"冲突","合成",false,"隔离测试",-1));
            var snapshot=(IMarketReadSessions)market;
            Check(snapshot.Read(m=>m.Configuration().Single(row=>row.Ticker=="799999").Active,default));
            market.Overview();
            var day=new DateOnly(2025,1,3);
            market.RecordSyncCursor(day);
            market.RecordSyncCursor(day.AddDays(-1));
            Check(market.ReadSyncCursor()==day);
            market.RecordMarketActivityCursor(day);
            market.RecordMarketActivityCursor(day.AddDays(-1));
            Check(market.ReadMarketActivityCursor()==day);
            // 仅作为合成记录的来源字段，测试不发起网络访问。
            var activity=new MarketActivitySource(new("https://www.sse.com.cn/synthetic-activity"),"synthetic"u8.ToArray(),
                "SSE",day,new("SSE",day,12345.67m,98765));
            market.SaveMarketActivity("SSE",day,activity);
            market.SaveMarketActivity("SSE",day,activity);
            var receipt=market.MarketActivityRevisions().Single();
            Check(receipt.AmountYuan==12345.67m && receipt.VolumeShares==98765);
            Check(market.VerifiedMarketActivityDates(day,day).Contains(("SSE",day)));
            var alerts=(IExitAlertEvaluationRepository)market;
            var version=alerts.CaptureExitAlertEvaluationVersion();
            using(raw.HoldVerifiedEvidence())
            using(var plan=snapshot.Read(reader=>((IExitAlertEvaluationRepository)reader).PrepareExitAlertEvaluation(version,true),default))
                alerts.CommitExitAlertEvaluation(plan??throw new InvalidOperationException("缺少预警计划。"));
        }
        using(var policy=provider.OpenSourcePolicy(path))
            policy.Failure("www.sse.com.cn",DateTimeOffset.UtcNow,429);
        using(var policy=provider.OpenSourcePolicy(path))
            Check(policy.Read("www.sse.com.cn").Failures==1);
        using var again=provider.OpenMarket(path,raw,key);
        Check(again.Configuration().Any(row=>row.Ticker=="799999"));
    }

    private static async Task<TaxSummary> Ledger(string folder, Func<DbConnection>? factory)
    {
        var path=Path.Combine(folder,"vault");
        var pass=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        VaultManager Open()=>factory==null?new():new(databaseProvider:"postgresql",providers:VaultStorageProviders.IsolatedPostgres(factory));
        using var vault=Open();
        await vault.CreateAsync(path,pass);
        await TestStores.Enroll(vault);
        var store=(LocalStore)vault.Repository;
        _=vault.CreatePerformanceUseCases(false);
        var result=new CalculationResult {Year=2025,Broker="FUTU",SnapshotId="SYNTHETIC-LEDGER",
            Summary=new(100,0,0,20,0,0,20),CoveredAccounts=["DEMO"]};
        store.Save(result);
        Check(store.Load(result.SnapshotId).Summary==result.Summary);
        Check(store.QueryHistory(1,30).Rows.Count==1);
        store.AddReview(result.SnapshotId,"测试","O'Brien $account");
        Check(store.Reviews(result.SnapshotId).Single().Evidence=="O'Brien $account");
        var operations=new DesktopOperations(vault.Repository,"",vault);
        var original=Path.Combine(AppContext.BaseDirectory,"ibkr_activity.xml");
        string Import()
        {
            using var batch=operations.BeginCalculation(new Rates(),"IBKR",2025);
            var calculation=batch.Calculator.Calculate([original],2025,true,true);
            batch.Commit(calculation,default);
            return calculation.SnapshotId;
        }
        if(factory!=null)
        {
            using var check=factory();
            check.Execute("ALTER TABLE crs_ledger.calculations ADD CONSTRAINT reject_import CHECK (id='SYNTHETIC-LEDGER')");
            try{Import();throw new InvalidOperationException("应回滚联合导入。");}
            catch(PostgresException ex) when(ex.SqlState=="23514" && ex.ConstraintName=="reject_import"){}
            Check(check.ExecuteScalar<int>("SELECT count(*) FROM crs_ledger.performance_documents")==0);
            check.Execute("ALTER TABLE crs_ledger.calculations DROP CONSTRAINT reject_import");
            Console.WriteLine("PASS PostgreSQL 税务写入失败同步回滚绩效原件");
        }
        var first=Import();
        var second=Import();
        Check(store.CompareImportHistory(second,default).Count==2);
        store.SetHistoryArchived(first,true);
        Check(store.QueryArchivedHistory(1,10).Rows.Count==1);
        store.SetHistoryArchived(first,false);
        vault.Lock();
        Reject(()=>store.History());
        using var again=Open();
        await again.UnlockAsync(path,pass);
        await TestStores.Authenticate(again);
        Check(((LocalStore)again.Repository).Load(result.SnapshotId).Summary==result.Summary);
        var workspace=await again.CreatePerformanceUseCases(false).LoadAsync();
        Check(workspace.Sources.Length==1 && workspace.Data.Events.Length>=2);
        if(factory!=null)
        {
            using var local=again.OpenForTest();
            Check(local.ExecuteScalar<int>("SELECT count(*) FROM calculations")==0);
        }
        var reloaded=((LocalStore)again.Repository).Load(second).Summary;
        Check(reloaded.GainCny!=0 && reloaded.DividendCny!=0);
        return reloaded;
    }

    private sealed class Rates:IExchangeRateProvider
    {
        public string Fingerprint=>"synthetic";
        public AppliedRate Get(int year,string currency)=>new(year,currency,1,"synthetic","","",null,null,false,true);
    }

    private static void Reject(Action work)
    {
        try{work();} catch(Exception e) when(e is InvalidDataException or CRS.Domain.CrsException){return;}
        throw new InvalidOperationException("未拒绝冲突或无效会话。");
    }
    private static void Check(bool value)
    {
        if(!value)throw new InvalidOperationException("双库契约结果不一致。");
    }
}
