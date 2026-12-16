using System.Net;
using System.Text;
using System.Text.Json;
using CRS.Infrastructure;

/// <summary>阻塞真实HTTP适配器的合成传输，验证并行、正文准入、失败取消和稳定冻结。</summary>
internal static class PerformanceMarketConcurrencyChecks
{
    private const string Json="""{"chart":{"result":[{"meta":{"exchangeTimezoneName":"UTC"},"timestamp":[1735776000,1735862400],"indicators":{"quote":[{"close":[100,110]}]}}]}}""";
    private static TaskCompletionSource Signal()=>new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Check(bool value,string name)
    {if(!value)throw new InvalidOperationException(name);Console.WriteLine("PASS 行情并发："+name);}
    public static async Task RunAsync()
    {
        await ParallelAndStable();await Cancel();await FailedSibling();await BodyAdmission();await HithinkContractAsync();await HithinkGatewayAsync();
    }
    private static async Task HithinkContractAsync()
    {
        var from=new DateOnly(2025,1,2);var to=new DateOnly(2025,1,3);
        var first=CRS.Common.Net.HithinkFinanceClient.BeijingMilliseconds(from);
        var second=CRS.Common.Net.HithinkFinanceClient.BeijingMilliseconds(to);
        var json=JsonSerializer.Serialize(new{code=0,request_id="synthetic",data=new{adjust=(string?)null,item=new[]{new{date_ms=first,close_price=3100.25m},new{date_ms=second,close_price=3110.5m}}}});
        {
            using var http=new HttpClient(new Handler((request,_)=>
            {
                Check(request.RequestUri!.Host==CRS.Common.Net.HithinkFinanceClient.Host&&request.Headers.GetValues("X-api-key").Single()=="synthetic-key"&&!request.RequestUri.Query.Contains("synthetic-key"),"同花顺凭据仅进入请求头");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(json)});
            }));
            var bytes=await new CRS.Common.Net.HithinkFinanceClient(http).GetAsync("/api/a-share-index/prices/historical?thscode=000300.SH","synthetic-key",default);
            var quotes=HithinkPerformanceMarketData.Parse(bytes,from,to);
            Check(quotes.SequenceEqual(new[]{(from,3100.25m),(to,3110.5m)}),"同花顺毫秒时间戳按北京时间转换与收盘价一致");
            try{HithinkPerformanceMarketData.Parse(Encoding.UTF8.GetBytes(json.Replace(second.ToString(),first.ToString())),from,to);throw new InvalidOperationException("重复指数日线未拒绝");}catch(CRS.Domain.CrsException){}
            using var denied=new HttpClient(new Handler((_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("""{"code":2004,"request_id":"synthetic","data":null}""")})));
            try{await new CRS.Common.Net.HithinkFinanceClient(denied).GetAsync("/api/fund/holders/top?thscode=510300.SH","synthetic-key",default);throw new InvalidOperationException("业务错误未拒绝");}
            catch(CRS.Common.Net.HithinkFinanceException error){Check(error.Status==403,"HTTP 200 的业务授权错误被识别");}
        }
    }
    private static async Task HithinkGatewayAsync()
    {
        var gateway=new TestFinancialGateway();
        var to=DateOnly.FromDateTime(CRS.Timing.BeijingClock.Now.DateTime).AddDays(-1);
        var from=to.AddDays(-370);
        var report=await new HithinkPerformanceMarketData(gateway).FetchAsync("CSI300",from,to,"CNY",default);
        Check(gateway.Requests.Count==3 && gateway.Requests.All(r=>r.Code=="000300.SH" && r.Kind=="index"),"同花顺通过Worker分段请求沪深300");
        using var raw=JsonDocument.Parse(report.Raw);
        Check(raw.RootElement.GetProperty("Responses").GetArrayLength()==3 && report.Data.Prices.Length==378,"同花顺分段原始响应和完整报价合并");
    }
    private sealed class TestFinancialGateway : CRS.Common.Net.IFinancialDataGateway
    {
        public List<CRS.Common.Net.FinancialDataRequest> Requests {get;}=[];
        public Task<CRS.Common.Net.FinancialDataSettings> ReadSettingsAsync(CancellationToken token)
            =>Task.FromResult(new CRS.Common.Net.FinancialDataSettings(true,true,1,"Connected",null));
        public Task<CRS.Common.Net.FinancialDataReply> FetchAsync(CRS.Common.Net.FinancialDataRequest request,CancellationToken token)
        {
            Requests.Add(request);
            var from=request.From!.Value;
            var to=request.To!.Value;
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new{code=0,data=new{adjust=(string?)null,item=Enumerable.Range(0,to.DayNumber-from.DayNumber+1).Select(i=>new{date_ms=CRS.Common.Net.HithinkFinanceClient.BeijingMilliseconds(from.AddDays(i)),close_price=3000m+i})}});
            return Task.FromResult(new CRS.Common.Net.FinancialDataReply("Ok",bytes));
        }
    }
    private static async Task ParallelAndStable()
    {
        var both=Signal();var release=Signal();var calls=0;
        using var http=new HttpClient(new Handler(async(request,token)=>
        {if(Interlocked.Increment(ref calls)==2)both.TrySetResult();await release.Task.WaitAsync(token);return Response();}));
        var running=new YahooPerformanceMarketData(http).FetchAsync("SPX",new(2025,1,2),new(2025,1,3),"CNY",default);
        try{await both.Task.WaitAsync(TimeSpan.FromSeconds(5));Check(!running.IsCompleted,"指数与换汇响应同时在途");}
        finally{release.TrySetResult();}
        var document=await running.WaitAsync(TimeSpan.FromSeconds(5));
        using var frozen=JsonDocument.Parse(document.Raw);
        Check(frozen.RootElement.GetProperty("Responses").EnumerateObject().Select(p=>p.Name).SequenceEqual(["^GSPC","USDCNY=X"])
            &&document.Hash==PerformanceCodec.Hash(document.Raw)&&document.Data.Prices.Length==4,"完成次序不改变指数在前、汇率在后的冻结来源及摘要");
        calls=0;await new YahooPerformanceMarketData(http).FetchAsync("SPX",new(2025,1,2),new(2025,1,3),"USD",default);
        Check(calls==1,"同币种不创建多余汇率请求");
    }
    private static async Task Cancel()
    {
        var both=Signal();var calls=0;var active=0;using var stop=new CancellationTokenSource();
        using var http=new HttpClient(new Handler(async(request,token)=>
        {
            Interlocked.Increment(ref active);
            try{if(Interlocked.Increment(ref calls)==2)both.TrySetResult();await Task.Delay(Timeout.Infinite,token);return Response();}
            finally{Interlocked.Decrement(ref active);}
        }));
        var running=new YahooPerformanceMarketData(http).FetchAsync("SPX",new(2025,1,2),new(2025,1,3),"CNY",stop.Token);
        await both.Task.WaitAsync(TimeSpan.FromSeconds(5));stop.Cancel();
        try{await running.WaitAsync(TimeSpan.FromSeconds(5));throw new InvalidOperationException("用户取消未生效。");}catch(OperationCanceledException){}
        Check(active==0,"用户取消同时终止指数和汇率，返回前排空请求");
    }
    private static async Task FailedSibling()
    {
        var both=Signal();var calls=0;var cancelled=0;
        using var http=new HttpClient(new Handler(async(request,token)=>
        {
            if(Interlocked.Increment(ref calls)==2)both.TrySetResult();await both.Task.WaitAsync(token);
            if(request.RequestUri!.AbsolutePath.Contains("GSPC",StringComparison.Ordinal))return new(HttpStatusCode.ServiceUnavailable);
            try{await Task.Delay(Timeout.Infinite,token);return Response();}catch(OperationCanceledException){Interlocked.Increment(ref cancelled);throw;}
        }));
        try{await new YahooPerformanceMarketData(http).FetchAsync("SPX",new(2025,1,2),new(2025,1,3),"CNY",default).WaitAsync(TimeSpan.FromSeconds(5));throw new InvalidOperationException("来源失败应拒绝整份报告。");}
        catch(CRS.Domain.CrsException){}
        Check(cancelled==1,"一个来源失败立即取消同次查询的另一请求，不返回部分报告");
    }
    private static async Task BodyAdmission()
    {
        var four=Signal();var release=Signal();var headers=0;
        using var http=new HttpClient(new Handler((request,token)=>
        {
            if(Interlocked.Increment(ref headers)==4)four.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(new PausedBody(release,Encoding.UTF8.GetBytes(Json)))});
        }));
        var requests=Enumerable.Range(0,6).Select(_=>new YahooPerformanceMarketData(http).FetchAsync("SPX",new(2025,1,2),new(2025,1,3),"CNY",default)).ToArray();
        try
        {
            await four.Task.WaitAsync(TimeSpan.FromSeconds(5));await Task.Delay(100);
            Check(headers==4,"六个实例共用最多4个在途HTTP额度，正文未读完不释放额度");
        }
        finally{release.TrySetResult();}
        var documents=await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5));
        Check(headers==12&&documents.All(d=>d.Data.Prices.Length==4),"排队请求在正文完成后推进，所有报告完整");
    }
    private static HttpResponseMessage Response()=>new(HttpStatusCode.OK){Content=new StringContent(Json)};
    private sealed class Handler(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> next):HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)=>next(request,token);}
    private sealed class PausedBody(TaskCompletionSource release,byte[] bytes):MemoryStream(bytes,false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
        {await release.Task.WaitAsync(token);return await base.ReadAsync(buffer,token);}
    }
}
