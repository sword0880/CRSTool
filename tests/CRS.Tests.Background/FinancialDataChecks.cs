using CRS.Worker.Ipc;
using CRS.Common.Net;
using CRS.Worker.Service;
using System.Security.Cryptography;
using System.Net;
using System.Text.Json;
internal static class FinancialDataChecks
{
    public static async Task RunAsync()
    {
        await CheckHithinkTransportAsync();
        var root=Path.Combine(Path.GetTempPath(),"CRS.FinancialData",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path=Path.Combine(root,"scheduler-config.db");
        var key=RandomNumberGenerator.GetBytes(32);
        const string secret="synthetic-test-credential";
        try
        {
            using(var repo=new EncryptedTaskRepository(path,key))
            {
                Check(!repo.ReadFinancialData().Settings.HasKey);
                var saved=repo.SaveFinancialData(new(true,0,secret));
                Check(saved.Enabled && saved.HasKey && !JsonSerializer.Serialize(saved).Contains(secret));
                try { repo.SaveFinancialData(new(false,0,null)); throw new Exception("Expected revision conflict"); }
                catch(InvalidDataException) {}
                using var sources=new SourceBudgetRegistry(new SqliteSourceBudgetStore(root,key));
                await CheckFutuAsync(repo,sources);
                using var http=new HttpClient(new Handler(secret));
                var service=new FinancialDataService(repo,sources,new HithinkHttpClient(http));
                var reply=await service.FetchAsync("test",new("holders","510300.SH"),default);
                Check(reply.Status=="Ok" && reply.Response is not null && service.Read().LastSuccess is not null);
            }
            Check(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(secret));
            using(var repo=new EncryptedTaskRepository(path,key))
            {
                Check(repo.ReadFinancialData().Key==secret);
                using var stored=repo.ReadFutu();
                Check(stored.Settings.Configuration.HasKey && stored.PrivateKey.Length>0);
                var clearedFutu=repo.SaveFutu(new(stored.Settings.Configuration.Revision, Clear:true));
                using var empty=repo.ReadFutu();
                Check(!clearedFutu.Configuration.Enabled && !clearedFutu.Configuration.HasKey && empty.PrivateKey.Length==0 && empty.Settings.PublicKey=="");
                var previous=repo.ReadFinancialData().Settings.Revision;
                var cleared=repo.SaveFinancialData(new(false,previous,null,true));
                repo.RecordFinancialData(previous,"Connected",DateTimeOffset.Now);
                Check(!cleared.HasKey && repo.ReadFinancialData().Settings.Status=="Disabled");
            }
            Console.WriteLine("PASS encrypted financial settings, masked reads, revision protection, worker HTTP and clearing");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
    private static async Task CheckFutuAsync(EncryptedTaskRepository repo, SourceBudgetRegistry sources)
    {
        const string appKey = "fixture-futu-id";
        var handler = new FutuHandler();
        using var http = new HttpClient(handler);
        var service = new FinancialDataService(repo, sources, futu: new FutuQuoteClient(http));
        Check((await service.QueryFutuAsync(null, default)).Status=="NotConfigured" && handler.Calls==0);
        var key = service.SaveFutu(new(0, Generate:true));
        handler.PublicKey = key.PublicKey;
        foreach (var invalid in new FutuEdit[] { new(0, Clear:true), new(1, Generate:true), new(1,true,"bad\r\nheader"), new(1,true) })
        {
            try { service.SaveFutu(invalid); throw new Exception("错误的富途配置被接受"); }
            catch (InvalidDataException) { }
        }
        var edit = new FutuEdit(1,true,appKey);
        var saved = service.SaveFutu(edit);
        Check(!JsonSerializer.Serialize(saved).Contains(appKey) && !edit.ToString().Contains(appKey));
        Check(service.SaveFutu(new(2,true)).PublicKey==key.PublicKey);
        Check((await service.QueryFutuAsync("US.AAPL?x",default)).Status=="InvalidSymbol" && handler.Calls==0);
        handler.Body = """{"ret_code":0,"data":{"open_api_granted":false}}""";
        Check((await service.QueryFutuAsync(null, default)).Status=="PermissionDenied");
        handler.Body = """{"ret_code":0,"data":{"uid":123456,"open_api_granted":true,"quotas":{"sub_limit":40,"history_kline_limit":50},"markets":[{"market":"US","items":[{"category":"option","level":"LV3"},{"category":"stock","level":"LV1"}]}]}}""";
        var permission = await service.QueryFutuAsync(null, default);
        Check(permission.Permissions==new FutuPermissions("NONE","LV1",40,50) && !JsonSerializer.Serialize(permission).Contains("123456"));
        handler.Body = """{"ret_code":0,"data":{"snapshot_list":[{"code":"HK.00700","last_price":363.2,"update_time":1782357937000,"sec_status":"SUSPENDED"}]}}""";
        var quote = (await service.QueryFutuAsync("HK.00700", default)).Snapshot;
        Check(quote is { Price:363.2m, Suspended:true } && quote.Updated?.ToUnixTimeMilliseconds()==1782357937000);
        Check((await service.QueryFutuAsync("US.AAPL",default)).Status=="NoData");
        var batch = new FinancialDatasetRequest(1, "hk-snapshots", ["HK.00700","HK.00005"]);
        const string research = "crs.equity-research";
        Check((await service.FetchDatasetAsync("other", batch, default)).Status == "Forbidden");
        foreach (var invalid in new[] { batch with { Codes = ["US.AAPL"] }, batch with { Codes = ["HK.00700","HK.00700"] },
            batch with { Tag = "other" }, batch with { Codes = [] }, batch with { Codes = ["HK.700"] } })
            Check((await service.FetchDatasetAsync(research, invalid, default)).Status == "InvalidRequest");
        handler.Body = """{"ret_code":0,"data":{"snapshot_list":[{"code":"HK.00005","last_price":68,"sec_status":"NORMAL","pe_ttm_ratio":8,"pb_ratio":0.8,"dividend_ratio_ttm":5.5,"total_market_val":10000000000,"turnover":35000000,"secret":"omit"}]}}""";
        var reply = await service.FetchDatasetAsync(research, batch, default);
        Check(reply.Status == "Ok");
        using var doc = JsonDocument.Parse(reply.Response!);
        var row = doc.RootElement[0];
        Check(row.GetProperty("Yield").GetDecimal() == 0.055m && row.GetProperty("Code").GetString() == "HK.00005" &&
            row.GetProperty("MarketCap").GetInt64()==10000000000 && row.GetProperty("Turnover").GetInt64()==35000000 &&
            row.GetProperty("Pe").GetDecimal()==8 && row.GetProperty("Pb").GetDecimal()==0.8m && !row.TryGetProperty("secret", out _));
        using var unexpected = JsonDocument.Parse("""{"snapshot_list":[{"code":"HK.09999"}]}""");
        Check(FutuQuoteClient.ProjectSnapshots(unexpected.RootElement, batch.Codes) is null);
        handler.Body = """{"ret_code":-11,"ret_msg":"secret"}""";
        Check((await service.QueryFutuAsync(null,default)).Status=="RateLimited");
        Check((await service.QueryFutuAsync(null,default)).Status=="RateLimited" && handler.Calls==6);
        Check(service.ReadFutu().Configuration.LastSuccess!=null && sources.Snapshot().Single(x=>x.Source=="FUTU").State=="Cooldown");
        Console.WriteLine("PASS 富途公钥、签名验签、权限与额度、停牌、空行情、独立限频和配置保护");
    }

    private sealed class FutuHandler : HttpMessageHandler
    {
        public string PublicKey = "", Body = "";
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Calls++;
            var uri = request.RequestUri!;
            Check(uri.Scheme=="https" && uri.Host=="webapi.futunn.com" && uri.Query=="");
            Check(request.Headers.GetValues("X-Api-Key").Single()=="fixture-futu-id");
            Check(Guid.TryParseExact(request.Headers.GetValues("X-Nonce").Single(),"N",out _));
            var time = request.Headers.GetValues("X-Timestamp").Single();
            var sign = Convert.FromBase64String(request.Headers.GetValues("Authorization").Single());
            string content;
            if (request.Method==HttpMethod.Get)
            {
                Check(uri.AbsolutePath=="/api/v1.0/quote/permissions" && request.Content==null);
                content=time+"\nGET\n/api/v1.0/quote/permissions\n\n";
            }
            else
            {
                Check(request.Method==HttpMethod.Post && uri.AbsolutePath=="/api/v1.0/quote/snapshot");
                var bytes = await request.Content!.ReadAsByteArrayAsync(token);
                Check(System.Text.Encoding.UTF8.GetString(bytes) is """{"code_list":["HK.00700"]}""" or """{"code_list":["US.AAPL"]}""" or """{"code_list":["HK.00700","HK.00005"]}""");
                content=time+"\nPOST\n/api/v1.0/quote/snapshot\n\n"+Convert.ToHexStringLower(SHA256.HashData(bytes));
            }
            using var rsa = RSA.Create();
            rsa.ImportFromPem(PublicKey);
            Check(rsa.VerifyData(System.Text.Encoding.UTF8.GetBytes(content),sign,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1));
            return new(HttpStatusCode.OK){Content=new StringContent(Body)};
        }
    }
    private static void Check(bool result){if(!result)throw new InvalidOperationException("Financial data assertion failed");}
    private static async Task CheckHithinkTransportAsync()
    {
        const string secret = "synthetic-key";
        const string path = "/api/a-share-index/prices/historical?thscode=000300.SH";
        var handler = new Handler(secret);
        using var http = new HttpClient(handler);
        var provider = new HithinkHttpClient(http);
        foreach (var (body, status) in new[] {
            ("""{"code":2004,"data":null}""", 403), ("""{"code":4001}""", 429),
            ("{", 0), (new string('x', 4 * 1024 * 1024 + 1), 0) })
        {
            handler.Body = body;
            try { await provider.GetAsync(path, secret, default); throw new Exception("错误响应未拒绝"); }
            catch (HithinkFinanceException e) { Check(e.Status == status && !e.Message.Contains(secret)); }
        }
        try { await provider.GetAsync("/other", secret, default); throw new Exception("未登记路径未拒绝"); }
        catch (ArgumentException) { }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await provider.GetAsync(path, secret, cancelled.Token); throw new Exception("未响应取消"); }
        catch (OperationCanceledException) { }
        Check(handler.Calls == 4);
        Check(typeof(HithinkHttpClient).Assembly == typeof(FinancialDataService).Assembly &&
            typeof(FutuEdit).Assembly == typeof(BackgroundRequest).Assembly &&
            typeof(FinancialDataRequest).Assembly != typeof(FutuEdit).Assembly);
        Console.WriteLine("PASS 同花顺 Worker 独占传输、凭据、超限、取消及管理消息边界");
    }
    private sealed class Handler(string secret):HttpMessageHandler
    {
        public int Calls;
        public string Body = """{"code":0,"data":{}}""";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Calls++;
            Check(request.RequestUri is { Scheme: "https", Host: "fuyao.aicubes.cn" } &&
                request.Headers.GetValues("X-api-key").Single()==secret && !request.RequestUri.ToString().Contains(secret));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(Body)});
        }
    }
}
