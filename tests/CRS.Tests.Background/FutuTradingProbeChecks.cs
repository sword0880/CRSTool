using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRS.Common.Net;
using CRS.Worker.Ipc;
using CRS.Worker.Service;

/// <summary>富途交易只读诊断：签名、只读白名单、脱敏报告、停止条件与配置保护。全部使用模拟响应。</summary>
internal static class FutuTradingProbeChecks
{
    private const string AccountId = "281756476993717634";
    private const string CardNumber = "1001283068381087";
    private const string OrderId = "2024030100000001";
    private const string AppKey = "fixture-futu-trade";

    private static readonly string AccountsBody = $$$"""
        {"s":"ok","d":{"accounts":[{"account_id":{{{AccountId}}},"account_id_str":"{{{AccountId}}}","security_firm":"FUTUSECURITIES",
        "enable_market":[1,2],"univs_account_card_number":"{{{CardNumber}}}","display_name":"Margin Account (1087) - Securities",
        "acc_type":"margin","account_card_number":"1001305036210273"}]}}
        """;
    private const string PositionsBody = """
        {"s":"ok","d":[{"code":"HK.00700","stock_name":"TENCENT","qty":"2100","currency":"HKD","cost_price":"443.381",
        "market_val":"813960.00","pl_val":"-117140.0000","security_type":"STOCK","position_side":"LONG"}]}
        """;
    private static readonly string FillsBody = $$$"""
        {"s":"ok","d":{"order_fills":[{"trd_side":"BUY","deal_id":"F2024030100000001","order_id":"{{{OrderId}}}","code":"HK.00700",
        "stock_name":"TENCENT","qty":"100","price":"388.400","create_time":1709251210000000,"update_time":1709251210000000,
        "counter_broker_id":"9999","status":"OK"}],"page_flag":"","completed":true}}
        """;
    private static readonly string FeesBody = $$$"""
        {"s":"ok","d":{"order_id":"{{{OrderId}}}","currency":"HKD","total_fee":"18.71","fees":[{"type":"佣金","amount":"3.00"},{"type":"平台使用费","amount":"15.00"}]}}
        """;
    private const string CashBody = """
        {"s":"ok","d":{"cash_logs":[{"transaction_name":"股票买入成交","created_time":"09/29/2026 05:53:16","cash_change":"-38858.71",
        "balance":"100000.00","symbol":"00700","stock_name":"00700 TENCENT"}],"page_flag":"abc","completed":false}}
        """;

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "CRS.FutuTrading", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var repo = new EncryptedTaskRepository(Path.Combine(root, "scheduler-config.db"), key);
            var handler = new Handler();
            const string probeSid="S-1-5-21-900";

            // 未配置时不访问网络。
            using (var sources = Budget(root, key))
            {
                var service = Service(repo, sources, handler);
                Check((await service.ProbeFutuTradingAsync(probeSid,new("trades"), default)).Status == "NotConfigured" && handler.Calls == 0, "未配置不请求");
            }
            var generated = repo.SavePersonalFutu(probeSid,new(0, Generate: true));
            handler.PublicKey = generated.PublicKey;
            repo.SavePersonalFutu(probeSid,new(1, true, AppKey));

            // 非法参数在发起任何请求前拒绝。
            using (var sources = Budget(root, key))
            {
                var service = Service(repo, sources, handler);
                foreach (var bad in new FutuTradeProbeRequest[] { new("order"), new("trades", 25), new("trades", Market: "../x"), new("cash", Days: 0), new("trades", -1) })
                    Check((await service.ProbeFutuTradingAsync(probeSid,bad, default)).Status == "InvalidRequest", "非法参数被拒绝");
                Check(handler.Calls == 0, "非法参数不请求");
            }

            // 账户、持仓、成交、费用：只读白名单、签名正确，报告不含账号、卡号、金额或订单号。
            handler.Reset(("/authorized_trd_accs", AccountsBody), ("/positions", PositionsBody), ("/fills_history", FillsBody), ("/fees", FeesBody));
            using (var sources = Budget(root, key))
            {
                var report = await Service(repo, sources, handler).ProbeFutuTradingAsync(probeSid,new("trades", Days: 30), default);
                Check(report.Status == "Completed" && report.Market == "HK" && handler.Calls == 4, "交易诊断完成四个只读请求");
                Check(report.Accounts is [{ Index: 0, Type: "margin", Firm: "FUTUSECURITIES", Markets: [1, 2] }], "账户只保留序号、类型与市场");
                var fills = report.Endpoints.Single(x => x.Name == "fills");
                Check(fills is { Status: "Ok", Records: 1, Completed: true } && fills.Earliest!.StartsWith("2024-03-01") &&
                      fills.Fields!.Contains("counter_broker_id") && fills.Labels!.SequenceEqual(["BUY", "OK"]), "成交只报告结构、条数和时间范围");
                var fees = report.Endpoints.Single(x => x.Name == "fees");
                Check(fees is { Status: "Ok", Records: 2 } && fees.Labels!.Contains("平台使用费") && fees.Fields!.Contains("total_fee"), "费用报告类型而非金额");
                Leak(report);
                Check(handler.Queries.Any(x => x.StartsWith("page_size=50&start=") && x.EndsWith("&trd_market=HK")), "成交查询带时间范围与市场");
            }

            // 资金流水单独一步；上游未声明时区，报告标明。
            handler.Reset(("/authorized_trd_accs", AccountsBody), ("/cash_logs", CashBody));
            using (var sources = Budget(root, key))
            {
                var report = await Service(repo, sources, handler).ProbeFutuTradingAsync(probeSid,new("cash", Days: 90), default);
                var cash = report.Endpoints.Single(x => x.Name == "cash-logs");
                Check(report.Status == "Completed" && cash is { Status: "Ok", Records: 1, Completed: false } &&
                      cash.Earliest == "2026-09-29 05:53:16（时区未声明）" && cash.Labels!.SequenceEqual(["股票买入成交"]), "资金流水报告");
                Leak(report);
            }

            // 业务错误只影响该接口；账户 ID 非数字视为异常响应。
            handler.Reset(("/authorized_trd_accs", AccountsBody), ("/positions", PositionsBody),
                ("/fills_history", """{"s":"error","errcode":485210001,"errmsg":"secret upstream text"}"""));
            using (var sources = Budget(root, key))
            {
                var report = await Service(repo, sources, handler).ProbeFutuTradingAsync(probeSid,new("trades", Market: "US"), default);
                Check(report.Status == "Completed" && report.Endpoints.Single(x => x.Name == "fills") is { Status: "BusinessError", ErrorCode: 485210001 } &&
                      report.Endpoints.Single(x => x.Name == "fees").Status == "NoOrder" && !Json(report).Contains("secret"), "业务错误不中止也不回传原文");
            }
            handler.Reset(("/authorized_trd_accs", """{"s":"ok","d":{"accounts":[{"account_id_str":"12ab"}]}}"""));
            using (var sources = Budget(root, key))
                Check((await Service(repo, sources, handler).ProbeFutuTradingAsync(probeSid,new("accounts"), default)).Endpoints.Single().Status == "InvalidResponse", "账户 ID 校验");

            // 限流立即停止后续请求，并写入来源冷却。
            handler.Reset(("/authorized_trd_accs", AccountsBody), ("/positions", "429"));
            using (var sources = Budget(root, key))
            {
                var report = await Service(repo, sources, handler).ProbeFutuTradingAsync(probeSid,new("trades"), default);
                Check(report.Status == "RateLimited" && handler.Calls == 2 &&
                      report.Endpoints.Where(x => x.Name is "fills").All(x => x.Status == "NotRun") &&
                      sources.Snapshot().Single(x => x.Source == "FUTU").State == "Cooldown", "限流停止并冷却");
            }

            using (var sources = Budget(root,key))
            {
                var service = Service(repo,sources,handler);
                const string owner = "S-1-5-21-123";
                Check((await service.ReadAccountAsync(owner,new("accounts"),default)).Status=="NotConfigured","行情授权不能读取个人账户");
                handler.PublicKey = repo.SavePersonalFutu(owner,new(0,Generate:true)).PublicKey;
                repo.SavePersonalFutu(owner,new(1,true,AppKey));
                handler.Reset(("authorized_trd_accs",AccountsBody),("/positions",PositionsBody),("/cash_logs",CashBody),
                    ("/funds","""{"s":"ok","d":{"currency":"USD","cash":"15.5","total_assets":"120.00"}}"""));
                var list = await service.ReadAccountAsync(owner,new("accounts"),default);
                var account = list.Accounts!.Single();
                Check(!JsonSerializer.Serialize(list).Contains(AccountId) && account.Label.Contains(AccountId[^4..]),"账户遮罩");
                var other = "S-1-5-21-124";
                repo.SavePersonalFutu(other,new(0,Generate:true));
                repo.SavePersonalFutu(other,new(1,true,AppKey));
                Check((await service.ReadAccountAsync(other,new("positions",account.Reference),default)).Status=="Expired","其他 SID 不可复用引用");
                var funds = await service.ReadAccountAsync(owner,new("funds",account.Reference),default);
                Check(funds.Rows![0].Value==120m && funds.Rows[1].Value==15.5m,"只读资金");
                var positions = await service.ReadAccountAsync(owner,new("positions",account.Reference),default);
                Check(positions.Rows!.Single() is { Symbol:"HK.00700", Quantity:2100, Cost:null },"未确认有效的成本留空");
                var cash = await service.ReadAccountAsync(owner,new("cash",account.Reference),default);
                Check(cash.Cursor!=null && cash.Rows!.Single().Value==-38858.71m,"资金首页");
                Check((await service.ReadAccountAsync(owner,new("US",account.Reference,cash.Cursor),default)).Status=="Expired","游标绑定数据集");
                Check((await service.ReadAccountAsync(owner,new("cash",account.Reference,cash.Cursor),default)).Status=="InvalidCursor","拒绝重复游标");
                var from=new DateOnly(2022,1,1);
                var to=from.AddDays(29);
                handler.Reset(("/cash_logs",CashBody));
                var history=new FutuAccountRead("cash",account.Reference,From:from,To:to);
                foreach (var invalid in new[]{history with {From=null},history with {To=from.AddDays(-1)},
                    history with {To=to.AddDays(1)},history with {Dataset="funds"},history with {From=DateOnly.MaxValue,To=DateOnly.MaxValue}})
                    Check((await service.ReadAccountAsync(owner,invalid,default)).Status=="InvalidRequest","查询范围校验");
                var old=await service.ReadAccountAsync(owner,history,default);
                Check(account.AccountKey==funds.AccountKey && account.Revision>0 && old.Cursor!=null &&
                    old.From==from && old.To==to && handler.Queries.Single().Contains("begin_time=1640966400000000&end_time=1643558400000000"),
                    "账户标识及北京时间历史区间");
                Check((await service.ReadAccountAsync(owner,history with {Cursor=old.Cursor,From=from.AddDays(1)},default)).Status=="Expired",
                    "拒绝跨区间游标");
                Check((await service.ReadAccountAsync(owner,history with {Cursor=old.Cursor},default)).Status=="InvalidCursor",
                    "原区间游标仍有效且拦截上游重复");
                Console.WriteLine("PASS 富途历史日期、微秒边界、游标区间隔离");
                foreach (var (dataset,section,size,route) in new[] { ("US","order_fills",50,"/fills_history"),("cash","cash_logs",20,"/cash_logs") })
                {
                    string Page(int start,int count,bool complete) => JsonSerializer.Serialize(new { s="ok",d=new Dictionary<string,object>
                    {
                        ["completed"]=complete, ["page_flag"]=complete ? "" : "next1",
                        [section]=Enumerable.Range(start,count).Select(i=>new { deal_id="d"+i,code="US.TEST",qty=i,
                            create_time=1709251210000000,cash_change=i,created_time="01/01/2026 10:00:00" })
                    }});
                    handler.Reset((route,Page(1,size,false)));
                    var request=history with {Dataset=dataset};
                    var original=await service.ReadAccountAsync(owner,request,default);
                    Check(handler.Queries.Single().Contains("1640966400000000"),"历史翻页首窗");
                    handler.Reset((route,Page(size+1,1,true)));
                    var values=new List<decimal?>();
                    while (true)
                    {
                        Check(original.Status=="Ok" && original.Rows!.Length<=10,"本机管道每页上限");
                        values.AddRange(original.Rows!.Select(x=>x.Quantity??x.Value));
                        if (original.Cursor==null) break;
                        original=await service.ReadAccountAsync(owner,request with {Cursor=original.Cursor},default);
                    }
                    Check(values.SequenceEqual(Enumerable.Range(1,size+1).Select(n=>(decimal?)n)) &&
                        handler.Queries.Single().Contains("page_flag=next1") && handler.Queries.Single().Contains("1640966400000000"),"上下游拆页无重漏");
                }
                Console.WriteLine("PASS 富途账户资金、持仓、SID 隔离、重复游标拦截、51 笔成交与 21 笔流水分页");
                handler.Reset(("/fills_history",FillsBody),("/fees",FeesBody));
                var filled=await service.ReadAccountAsync(owner,history with {Dataset="HK"},default);
                var orderKey=filled.Rows!.Single().OrderKey!;
                Check(orderKey.Length==64 && !JsonSerializer.Serialize(filled).Contains(OrderId),"成交只返回订单摘要");
                var feeRequest=new FutuAccountRead("fees",account.Reference,OrderKey:orderKey);
                foreach (var invalid in new[]{feeRequest with {OrderKey=new string('A',64)},feeRequest with {OrderKey=OrderId},
                    feeRequest with {From=from},feeRequest with {Cursor="page"},feeRequest with {Dataset="positions"}})
                    Check((await service.ReadAccountAsync(owner,invalid,default)).Status=="InvalidRequest","只接受同授权成交的费用查询");
                Check((await service.ReadAccountAsync(other,feeRequest,default)).Status=="Expired" && handler.Calls==1,"费用授权隔离");
                var feePage=await service.ReadAccountAsync(owner,feeRequest,default);
                Check(feePage.AccountKey==account.AccountKey && feePage.Fee is {Currency:"HKD",Total:18.71m,Items.Length:2} &&
                    feePage.Fee.OrderKey==orderKey && feePage.AsOf==filled.AsOf && !JsonSerializer.Serialize(feePage).Contains(OrderId),
                    "费用总额与分项分别保留");
                foreach (var malformed in new[]{FeesBody.Replace(OrderId,"other"),FeesBody.Replace("total_fee","missing"),FeesBody.Replace("18.71","")})
                {
                    handler.Reset(("/fees",malformed));
                    Check((await service.ReadAccountAsync(owner,feeRequest,default)).Status=="InvalidResponse","错单或缺金额拒绝入账");
                }
                handler.Reset(("authorized_trd_accs",AccountsBody));
                var fresh=(await service.ReadAccountAsync(owner,new("accounts"),default)).Accounts!.Single();
                Check((await service.ReadAccountAsync(owner,feeRequest with {Reference=fresh.Reference},default)).Status=="InvalidRequest"
                    && handler.Calls==1,"新授权必须再次核对成交");
                Console.WriteLine("PASS 富途订单费用授权、摘要、金额与错单保护");
                repo.SavePersonalFutu(owner,new(2,true));
                Check((await service.ReadAccountAsync(owner,new("positions",account.Reference),default)).Status=="Expired","配置修订号失效");
            }

            // 停用后不再请求。
            repo.SavePersonalFutu(probeSid,new(2, false));
            using (var sources = Budget(root, key))
            {
                var before = handler.Calls;
                Check((await Service(repo, sources, handler).ProbeFutuTradingAsync(probeSid,new("accounts"), default)).Status == "NotConfigured" && handler.Calls == before, "停用后不请求");
            }
            Console.WriteLine("PASS 富途交易只读诊断：签名、GET 白名单、脱敏报告、业务错误隔离、限流停止和配置保护");
            const string user="S-1-5-21-700", stranger="S-1-5-21-701";
            void Reject(Action action)
            {
                try { action(); throw new Exception("应拒绝富途配置写入"); }
                catch (InvalidDataException) { }
            }
            repo.SaveFutu(new(0,Generate:true));
            var quote=repo.SaveFutu(new(1,true,AppKey));
            using (var account=repo.ReadPersonalFutu(user)) Check(!account.Settings.Configuration.Enabled,"未授权前不沿用行情密钥");
            var merge=new FutuConnectionEdit(new(2,true),0,true,true);
            Reject(()=>repo.SaveFutuConnection(user,merge with {AccountConfirmed=false}));
            var unified=repo.SaveFutuConnection(user,merge);
            Check(unified.Shared && unified.Quote.PublicKey==quote.PublicKey && unified.Account.PublicKey==quote.PublicKey &&
                unified.Account.Configuration.Enabled && !JsonSerializer.Serialize(unified).Contains(AppKey),"行情密钥一次授权共享");
            Reject(()=>repo.SaveFutuConnection(user,merge));
            Reject(()=>repo.SaveFutu(new(3,Clear:true)));
            Reject(()=>repo.SavePersonalFutu(user,new(1,Clear:true)));
            Reject(()=>repo.SaveFutuConnection(stranger,new(new(3,true),0,true,true)));
            handler.PublicKey=quote.PublicKey;
            handler.Reset(("authorized_trd_accs",AccountsBody));
            using (var sources=Budget(root,key))
            {
                var service=Service(repo,sources,handler);
                Check((await service.ReadAccountAsync(stranger,new("accounts"),default)).Status=="NotConfigured" &&
                    (await service.ProbeFutuTradingAsync(stranger,new("accounts"),default)).Status=="NotConfigured" && handler.Calls==0,"账户和诊断均按 SID 隔离");
                var list=await service.ReadAccountAsync(user,new("accounts"),default);
                Check(list.Status=="Ok" && handler.Calls==1,"同一公钥实际签名账户读取");
                var off=repo.SaveFutuConnection(user,new(new(3,true),1,false));
                Check(!off.Account.Configuration.Enabled && off.Quote.Configuration.Enabled &&
                    (await service.ReadAccountAsync(user,new("accounts"),default)).Status=="NotConfigured","账户单独停用");
                repo.SaveFutuConnection(user,new(new(4,false,"changed-key"),2,true,true));
                Check((await service.ReadAccountAsync(user,new("positions",list.Accounts!.Single().Reference),default)).Status=="Expired","更换密钥撤销引用");
            }
            using (var account=repo.ReadPersonalFutu(user))
                Check(account.AppKey=="changed-key" && account.Settings.Configuration.Enabled,"账户单独启用");
            var cleared=repo.SaveFutuConnection(user,new(new(5,Clear:true),3,false));
            Check(!cleared.Shared && cleared.Account.PublicKey=="" && cleared.Quote.PublicKey=="","统一清除");
            var oldPair=repo.SavePersonalFutu(user,new(4,Generate:true));
            repo.SavePersonalFutu(user,new(5,true,"old-id"));
            repo.SaveFutu(new(6,Generate:true));
            repo.SaveFutu(new(7,true,AppKey));
            var conflict=repo.ReadFutuConnection(user);
            Check(conflict.NeedsChoice && conflict.Account.PublicKey!=conflict.Quote.PublicKey,"识别两套旧公钥");
            Reject(()=>repo.SaveFutuConnection(user,new(new(8,true),6,true,true)));
            Check(repo.ReadFutuConnection(user)==conflict,"未选公钥拒绝覆盖");
            var migrated=repo.SaveFutuConnection(user,new(new(8,true),6,true,true,true));
            using (var q=repo.ReadFutu())
            using (var a=repo.ReadPersonalFutu(user))
                Check(migrated.Shared && q.Settings.PublicKey==oldPair.PublicKey && q.AppKey=="old-id" &&
                    q.PrivateKey.SequenceEqual(a.PrivateKey),"保留账户原有 AppKey 与配对私钥");
            Console.WriteLine("PASS 富途统一凭据、只读确认、用户隔离、独立停用、旧配置冲突保护和统一清除");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static SourceBudgetRegistry Budget(string root, byte[] key)
    {
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return new(new SqliteSourceBudgetStore(directory, key));
    }

    private static FinancialDataService Service(EncryptedTaskRepository repo, SourceBudgetRegistry sources, Handler handler) =>
        new(repo, sources, futuTrade: new FutuTradeClient(new HttpClient(handler, disposeHandler: false)));

    private static string Json(FutuTradeProbeReport report) => JsonSerializer.Serialize(report);

    private static void Leak(FutuTradeProbeReport report)
    {
        var text = Json(report);
        foreach (var secret in new[] { AccountId, CardNumber, "1001305036210273", OrderId, "F2024030100000001", "HK.00700", "00700", "TENCENT",
                     "813960", "443.381", "388.400", "18.71", "38858", "100000", "9999", "Margin Account", AppKey })
            Check(!text.Contains(secret, StringComparison.Ordinal), "报告泄露 " + secret);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public string PublicKey = "";
        public int Calls;
        public readonly List<string> Queries = [];
        private (string Suffix, string Body)[] routes = [];

        public void Reset(params (string Suffix, string Body)[] next) { routes = next; Calls = 0; Queries.Clear(); }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            var uri = request.RequestUri!;
            Check(request.Method == HttpMethod.Get && request.Content is null, "只允许 GET 且无请求体");
            Check(uri.Scheme == "https" && uri.Host == "webapi.futunn.com" && uri.AbsolutePath.StartsWith("/api/v1.0/accounts/"), "固定主机与路径前缀");
            Check(!uri.AbsolutePath.Contains("order_confirm") && !uri.AbsolutePath.EndsWith("/orders") && !uri.AbsolutePath.Contains("/orders/detail"), "不触及交易执行接口");
            Check(request.Headers.GetValues("X-Api-Key").Single() == AppKey, "AppKey 头");
            var query = uri.Query.TrimStart('?');
            Queries.Add(query);
            var message = $"{request.Headers.GetValues("X-Timestamp").Single()}\nGET\n{uri.AbsolutePath}\n{query}\n";
            using (var rsa = RSA.Create())
            {
                rsa.ImportFromPem(PublicKey);
                Check(rsa.VerifyData(Encoding.UTF8.GetBytes(message), Convert.FromBase64String(request.Headers.GetValues("Authorization").Single()),
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), "签名原文含原始查询串");
            }
            var route = routes.FirstOrDefault(x => uri.AbsolutePath.EndsWith(x.Suffix, StringComparison.Ordinal));
            if (route.Body is null) throw new InvalidOperationException("未登记的路径 " + uri.AbsolutePath);
            if (route.Body == "429")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(5)) } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(route.Body) });
        }
    }

    private static void Check(bool result, string name) { if (!result) throw new InvalidOperationException("富途交易诊断断言失败：" + name); }
}
