using System.Net;
using System.Text;
using CRS.Application;
using CRS.Application.Abstractions;
using CRS.Domain;
using CRS.Infrastructure;

/// <summary>IBKR Flex 令牌保险库托管、官方错误码分类与单令牌节流。全部为合成数据，不访问 IBKR。</summary>
internal static class IbkrFlexCredentialChecks
{
    private const string Token = "123456789012345678901234";
    private const string Replacement = "987654321098765432109876";

    internal static async Task RunAsync(string root)
    {
        await VaultAsync(Path.Combine(root, "ibkr-flex-vault"));
        await ErrorCodesAsync();
        await PacingAsync();
        Console.WriteLine("IBKR Flex 令牌通过：保险库托管、锁定再解锁、替换与清除、备份恢复、官方错误码分类和单令牌节流。");
    }

    private static async Task VaultAsync(string path)
    {
        const string password = "Synthetic-Flex-Token-Password-2026";
        long now = 1_950_000_000;
        using var vault = new VaultManager { Clock = () => now };
        var created = await vault.CreateAsync(path, password); await TestStores.Enroll(vault);
        Check(vault.IbkrFlexCredential is null, "未保存时为空");

        foreach (var bad in new IbkrFlexEdit[] { new("abc", Token, null), new("123", "short", null), new("123", "has space 1234567", null), new("123", "x\r\ny123456789", null) })
            await Reject(() => vault.SaveIbkrFlexAsync(bad), "拒绝非法查询 ID 或令牌");
        await Reject(() => vault.SaveIbkrFlexAsync(new("123", null, null)), "首次保存必须提供令牌");

        await vault.SaveIbkrFlexAsync(new(" 778899 ", Token, new(2027, 12, 31)));
        var saved = vault.IbkrFlexCredential!;
        Check(saved is { QueryId: "778899", Token: Token } && saved.DeclaredExpiry == new DateOnly(2027, 12, 31), "保存查询 ID、令牌和声明到期日");
        Check(!saved.ToString().Contains(Token) && !new IbkrFlexEdit("1", Token, null).ToString().Contains(Token), "ToString 不含令牌");
        Check(saved.Status(new(2027, 12, 20)) is { ExpiresSoon: true, Expired: false } && saved.Status(new(2028, 1, 1)).Expired, "到期提醒");

        var xml = Path.Combine(path,"synthetic.xml");
        await File.WriteAllTextAsync(xml, """
          <FlexQueryResponse type="AF"><FlexStatements><FlexStatement accountId="U1234567" fromDate="20261201" toDate="20261220">
          <AccountInformation currency="USD"/>
          <EquitySummaryInBase><EquitySummaryByReportDateInBase reportDate="20261220" total="3000"/></EquitySummaryInBase>
          <Trades><Trade levelOfDetail="EXECUTION" tradeID="1" symbol="EXAMPLE" quantity="10" tradePrice="25"/>
          <Trade levelOfDetail="EXECUTION" tradeID="1" symbol="EXAMPLE" quantity="10" tradePrice="25"/>
          <Trade levelOfDetail="ORDER" tradeID="1" quantity="10"/></Trades>
          <OpenPositions><OpenPositionsSummary levelOfDetail="SUMMARY" symbol="EXAMPLE" currency="USD" position="10" positionValue="278" assetCategory="STK" listingExchange="NASDAQ"/></OpenPositions>
          <ConversionRates><ConversionRate fromCurrency="HKD" toCurrency="USD" reportDate="20261220" rate="0.125"/></ConversionRates>
          <CashReport><CashReportCurrency levelOfDetail="Currency" currency="USD" endingCash="2722"/></CashReport>
          </FlexStatement></FlexStatements></FlexQueryResponse>
          """);
        var snapshot=(await AccountReports.FileAsync(xml,default)).Single();
        Check(snapshot.NetAssets==3000 && snapshot.Lines.Length==3 && snapshot.Coverage.Contains("流水") &&
            !snapshot.Label.Contains("U1234567"),"账户投影、缺口、汇总过滤、成交去重、账号遮罩");
        await vault.StoreAccountAsync(snapshot.Key,snapshot,default);
        await vault.StoreAccountAsync(snapshot.Key,snapshot,default);
        Check((await vault.ReadAccountsAsync(default)).Single().Lines.Length==3,"快照幂等入库");
        var execution=snapshot.Lines.Single(x=>x.Section=="成交");
        Check(execution.EventKey?.Length==64 && snapshot.Rates?.Single().Rate==0.125m,"成交编号及报表汇率");
        var earlier=snapshot with {To=snapshot.To.AddDays(-1),NetAssets=12,Sync=new("test",[new(snapshot.From,snapshot.To.AddDays(-1))],DateTimeOffset.UtcNow),
            Lines=[execution,execution with {EventKey="other"},new("流水","","利息","USD",Value:1,Time:"2026-12-05")]};
        await vault.StoreAccountAsync(snapshot.Key,earlier,default);
        await vault.StoreAccountAsync(snapshot.Key,earlier,default);
        var history=(await vault.ReadAccountsAsync(default)).Single();
        Check(history.Sync?.Windows.Single()==new TransactionWindow(snapshot.From,snapshot.To.AddDays(-1)),"旧报表同步进度与成交原子保存");
        Check(history.To==snapshot.To && history.NetAssets==3000 && history.Lines.Length==5 &&
            history.Lines.Count(x=>x.Section=="成交")==2 && history.Lines.Single(x=>x.Section=="持仓").Quantity==10,"历史补录保留较新资产和同秒两笔成交");
        await Reject(()=>vault.StoreAccountAsync(snapshot.Key,snapshot with {Lines=[execution with {Quantity=999}],
            Sync=new("test",[new(snapshot.From,snapshot.To)],DateTimeOffset.UtcNow)},default),"冲突不能静默覆盖");
        Check((await vault.ReadAccountsAsync(default)).Single().Sync?.Windows.Single().To==snapshot.To.AddDays(-1),"冲突回滚查询进度");
        var options=new AccountPreferences{Currency="HKD",Rates=[new(snapshot.To,"USD","CNY",7.25m,"手工")],FileLinks=new(){{snapshot.Key,"other"}}};
        await vault.SaveAccountPreferencesAsync(options,default);
        PortfolioChecks.Run(snapshot);
        File.Delete(xml);
        // 令牌为空表示保留原令牌，只改查询 ID 与到期日。
        await vault.SaveIbkrFlexAsync(new("778900", "  ", null));
        Check(vault.IbkrFlexCredential is { QueryId: "778900", Token: Token, DeclaredExpiry: null }, "留空保留原令牌");

        // 锁定后不可读取；重新解锁后无需再次输入。
        vault.Lock();
        Check(vault.IbkrFlexCredential is null, "锁定后不可读取令牌");
        await vault.UnlockAsync(path, password); now += 30; await vault.VerifyTotpAsync(vault.CodeForTest());
        Check(vault.IbkrFlexCredential?.Token == Token, "重新解锁后令牌仍在");
        Check((await vault.ReadAccountsAsync(default)).Single() is { NetAssets:3000,Lines.Length:5 },"重新解锁后恢复快照和历史");
        var restoredOptions=await vault.ReadAccountPreferencesAsync(default);
        Check(restoredOptions.Currency=="HKD" && restoredOptions.Rates.Single().Rate==7.25m,"估值偏好持久化");
        await vault.StoreAccountAsync(snapshot.Key,null,default);
        Check((await vault.ReadAccountsAsync(default)).Length==0 && (await vault.ReadAccountPreferencesAsync(default)).FileLinks.Count==0,"移除账户缓存和关联");

        var fill=new AccountLine("成交","US.TEST","BUY OK","USD",40,10,EventKey:"US/one",Market:"US");
        var split=fill with {Quantity=60,EventKey="US/two"};
        var api=snapshot with {Key="api",Source="富途 API",Lines=[fill,split],Sync=earlier.Sync};
        await vault.StoreAccountAsync(api.Key,api,default);
        var fee=new OrderFee("order","USD",1,[new("佣金",0.75m),new("平台费",0.25m)],DateTimeOffset.UtcNow);
        var linked=api.Lines.Select(x=>x with {OrderKey=fee.OrderKey,FillWindow=new(api.From,api.To)}).ToArray();
        var delta=api with {HistoryOnly=true,Lines=linked,Sync=null,OrderFees=[fee]};
        await vault.StoreAccountAsync(api.Key,delta,default);
        await vault.StoreAccountAsync(api.Key,delta with {OrderFees=[fee with {Total=2,Checked=fee.Checked.AddMinutes(-1)}]},default);
        await vault.StoreAccountAsync(api.Key,api,default);
        await Reject(()=>vault.StoreAccountAsync(api.Key,delta with {Lines=[linked[0] with {OrderKey="changed"}]},default),"同一成交不能改绑订单");
        await Reject(()=>vault.StoreAccountAsync(api.Key,delta with {OrderFees=[fee with {OrderKey="absent"}]},default),"拒绝无成交的费用");
        var enriched=(await vault.ReadAccountsAsync(default)).Single();
        Check(enriched.Lines.Length==2 && enriched.Lines.All(x=>x.OrderKey=="order" && x.FillWindow!=null && x.Commission==null) &&
            enriched.OrderFees is [{Total:1,Items.Length:2}] && enriched.NetAssets==api.NetAssets &&
            enriched.Sync?.Windows.Single()==earlier.Sync!.Windows.Single(),"旧成交升级、按单存费、旧回执不覆盖、同步进度不变");
        await vault.StoreAccountAsync(api.Key,null,default);

        await vault.SaveIbkrFlexAsync(new("778900", Replacement, null));
        Check(vault.IbkrFlexCredential?.Token == Replacement, "替换令牌");

        // 数据库文件里不能出现明文令牌。
        vault.Lock();
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(file);
            Check(!Contains(bytes, Replacement) && !Contains(bytes, Token), "数据库文件不含明文令牌：" + Path.GetFileName(file));
        }
        await vault.UnlockAsync(path, password); now += 30; await vault.VerifyTotpAsync(vault.CodeForTest());

        // 加密备份恢复后令牌随保险库恢复。
        var backup = path + ".crsbak"; await vault.BackupAsync(backup);
        // 恢复库与原库共享 TOTP 秘密，原库已用过当前时间窗的代码，恢复库须使用下一个时间窗。
        using (var restored = new VaultManager { Clock = () => now + 30 })
        {
            var target = path + "-restored";
            await restored.RestoreAsync(backup, target, created.RecoveryKey, true, password);
            await restored.UnlockAsync(target, password); await TestStores.Authenticate(restored);
            Check(restored.IbkrFlexCredential?.Token == Replacement, "加密备份恢复保留令牌");
            restored.Lock();
        }

        await vault.SaveIbkrFlexAsync(new("778900", null, null, Clear: true));
        Check(vault.IbkrFlexCredential is null, "清除本机令牌");
        vault.Lock();
    }

    private static async Task ErrorCodesAsync()
    {
        var cases = new (string Code, FlexFailure Kind, bool UserAction)[]
        {
            ("1012", FlexFailure.TokenInvalid, true), ("1015", FlexFailure.TokenInvalid, true), ("1013", FlexFailure.IpRestricted, true),
            ("1014", FlexFailure.Configuration, true), ("1016", FlexFailure.Configuration, true), ("1018", FlexFailure.RateLimited, false),
            ("1003", FlexFailure.Rejected, false)
        };
        foreach (var (code, kind, action) in cases)
        {
            var handler = new Handler(send: $"<FlexStatementResponse><Status>Fail</Status><ErrorCode>{code}</ErrorCode><ErrorMessage>secret {Token}</ErrorMessage></FlexStatementResponse>");
            var error = await Fail(handler, new FlexPacing());
            Check(error.Kind == kind && error.Code == code && error.RequiresUserAction == action && !error.Message.Contains("secret") && !error.Message.Contains(Token),
                $"SendRequest 错误码 {code} 分类与脱敏");
            Check(handler.Sends == 1 && handler.Gets == 0, $"错误码 {code} 不进入下载");
        }

        // 1019、1004 等未就绪码只对同一引用码轮询，不重复 SendRequest，随后成功。
        var waiting = new Handler(getCodes: ["1019", "1004", "1009"]);
        var bytes = await new FlexClient(new HttpClient(waiting), pacing: Fast()).DownloadAsync("123", Token, new(2026, 1, 1), new(2026, 12, 31), default);
        Check(bytes.Length > 0 && waiting.Sends == 1 && waiting.Gets == 4 && waiting.References.All(x => x == "REF1"), "未就绪码只轮询同一引用码");

        // 下载阶段的令牌失效同样分类。
        var expired = new Handler(getCodes: ["1012"]);
        Check((await Fail(expired, Fast())).Kind == FlexFailure.TokenInvalid && expired.Gets == 1, "下载阶段令牌失效立即停止");

        // 一直未就绪：有限轮询后报告未就绪，不无限重试。
        var never = new Handler(getCodes: Enumerable.Repeat("1019", 20).ToArray());
        Check((await Fail(never, Fast())).Kind == FlexFailure.NotReady && never.Gets == 6, "轮询有上限");

        // HTTP 失败与网络失败归为不可用。
        Check((await Fail(new Handler(status: HttpStatusCode.ServiceUnavailable), Fast())).Kind == FlexFailure.Unavailable, "HTTP 503 为不可用");
    }

    private static async Task PacingAsync()
    {
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-29T00:00:00Z"));
        var pacing = new FlexPacing(clock);
        for (var i = 0; i < 10; i++)
        {
            var wait = pacing.WaitAsync(Token, default);
            if (!wait.IsCompleted) { clock.Advance(TimeSpan.FromMilliseconds(1100)); }
            await wait;
        }
        // 第 11 次需要等到第 1 次满一分钟；等待超过 20 秒时直接提示稍后重试，不阻塞界面。
        try { await pacing.WaitAsync(Token, default); throw new Exception("超出每分钟 10 次仍被放行"); }
        catch (FlexException e) when (e.Kind == FlexFailure.RateLimited) { }
        // 其他令牌独立计数。
        var other = pacing.WaitAsync(Replacement, default);
        Check(other.IsCompleted, "不同令牌独立计数");
        await other;
        // 1018 冷却后整体拒绝，冷却结束恢复。
        pacing.Cooldown(TimeSpan.FromMinutes(1));
        try { await pacing.WaitAsync(Replacement, default); throw new Exception("冷却期间仍被放行"); }
        catch (FlexException e) when (e.Kind == FlexFailure.RateLimited) { }
        clock.Advance(TimeSpan.FromMinutes(2));
        await pacing.WaitAsync(Token, default);
    }

    private static FlexPacing Fast() => new(new ManualClock(DateTimeOffset.Parse("2026-12-29T00:00:00Z"), autoAdvance: true));

    private static async Task<FlexException> Fail(Handler handler, FlexPacing pacing)
    {
        try { await new FlexClient(new HttpClient(handler), pacing: pacing).DownloadAsync("123", Token, new(2026, 1, 1), new(2026, 12, 31), default); }
        catch (FlexException e) { return e; }
        throw new Exception("预期 Flex 失败");
    }

    private static bool Contains(byte[] haystack, string needle)
    {
        var target = Encoding.UTF8.GetBytes(needle);
        for (var i = 0; i + target.Length <= haystack.Length; i++)
            if (haystack.AsSpan(i, target.Length).SequenceEqual(target)) return true;
        return false;
    }

    private static async Task Reject(Func<Task> action, string name)
    {
        try { await action(); } catch (CrsException) { return; }
        throw new Exception("应拒绝：" + name);
    }

    private static void Check(bool ok, string name) { if (!ok) throw new Exception("IBKR Flex 断言失败：" + name); }

    private sealed class Handler(string? send = null, string[]? getCodes = null, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        private const string Report = """<FlexQueryResponse type="AF"><FlexStatements><FlexStatement accountId="TEST"/></FlexStatements></FlexQueryResponse>""";
        public int Sends, Gets;
        public readonly List<string> References = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (request.Method != HttpMethod.Get || uri.Host != "ndcdyn.interactivebrokers.com" || !uri.AbsolutePath.StartsWith("/AccountManagement/FlexWebService/"))
                throw new Exception("Flex 只允许固定主机上的 GET");
            if (status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(status));
            string body;
            if (uri.AbsolutePath.EndsWith("/SendRequest"))
            {
                Sends++;
                body = send ?? "<FlexStatementResponse><Status>Success</Status><ReferenceCode>REF1</ReferenceCode><Url>https://evil.example/</Url></FlexStatementResponse>";
            }
            else
            {
                Check(uri.AbsolutePath.EndsWith("/GetStatement"), "只调用 SendRequest 与 GetStatement");
                References.Add(System.Web.HttpUtility.ParseQueryString(uri.Query)["q"] ?? "");
                var code = getCodes is not null && Gets < getCodes.Length ? getCodes[Gets] : null;
                Gets++;
                body = code is null ? Report : $"<FlexStatementResponse><Status>Warn</Status><ErrorCode>{code}</ErrorCode></FlexStatementResponse>";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    /// <summary>手动时钟。autoAdvance 时 Delay 立即到期，用于让轮询测试不真实等待。</summary>
    private sealed class ManualClock(DateTimeOffset start, bool autoAdvance = false) : TimeProvider
    {
        private DateTimeOffset now = start;
        private readonly List<(DateTimeOffset Due, TimerCallback Callback, object? State)> timers = [];
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by)
        {
            now += by;
            foreach (var t in timers.Where(x => x.Due <= now).ToArray()) { timers.Remove(t); t.Callback(t.State); }
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (autoAdvance) { now += dueTime; ThreadPool.QueueUserWorkItem(_ => callback(state)); return new Timer(); }
            timers.Add((now + dueTime, callback, state));
            return new Timer();
        }
        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
