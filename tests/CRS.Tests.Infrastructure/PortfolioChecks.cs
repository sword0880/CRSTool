using CRS.Application;

internal static class PortfolioChecks
{
    public static void Run(AccountSnapshot ibkr)
    {
        SettlementChecks.Run(ibkr);
        QuantityReviewChecks.Run(ibkr);
        var date=ibkr.To;
        var start=date.AddDays(-399);
        var plan=TransactionCoverage.Plan(null,"US",start,date,30);
        if (plan.Any(x=>x.To.DayNumber-x.From.DayNumber>=30) || plan[^1].From!=start ||
            plan.Sum(x=>x.To.DayNumber-x.From.DayNumber+1)!=400 || plan[0].From!=date.AddDays(-2))
            throw new Exception("跨年首次回填窗口不完整");
        var coverage=new TransactionCoverage("US",plan.Where((_,i)=>i!=2).ToArray(),DateTimeOffset.UtcNow);
        if (!TransactionCoverage.Plan(coverage,"US",start,date,30).SequenceEqual(new[]{plan[0],plan[2]}) ||
            !TransactionCoverage.Plan(coverage,"HK",start,date,30).SequenceEqual(plan))
            throw new Exception("缺口重试或分区隔离失败");
        var complete=TransactionCoverage.Merge(coverage,new("US",[plan[2]],DateTimeOffset.UtcNow))!;
        if (complete.Windows.Single()!=new TransactionWindow(start,date) ||
            TransactionCoverage.Plan(complete,"US",start,date.AddDays(1),30).Length!=1 ||
            TransactionCoverage.Plan(complete,"US",start,date.AddDays(7),30)[1]!=new TransactionWindow(date.AddDays(1),date.AddDays(4)))
            throw new Exception("增量回看、跨日补齐失败");
        foreach (var wrong in new[]{ibkr with {Key="another"},ibkr with {ExecutionSection=false},ibkr with {To=date.AddDays(-1)}})
        {
            try { TransactionCoverage.CheckFlex([wrong],ibkr.Key,new(ibkr.From,date)); throw new Exception("错误报表推进覆盖"); }
            catch (CRS.Domain.CrsException) { }
        }
        TransactionCoverage.CheckFlex([ibkr],ibkr.Key,new(ibkr.From,date));
        Console.WriteLine("PASS 400 天自动补齐、断点续传、跨日增量、市场分区与 Flex 不完整报表拦截");
        var api=ibkr with { Key="api",Label="富途",Source="富途 API",Currency="HKD",NetAssets=8000,Lines=[
            new("持仓","US.EXAMPLE","LONG STOCK","USD",20,Value:556),
            new("持仓","HK.00700","LONG STOCK","HKD",25,Value:6000),
            new("成交","US.EXAMPLE","BUY OK","USD",20,Time:"2026-12-01",EventKey:"US/0001"),
            new("成交","US.EXAMPLE","BUY OK","USD",6,Time:"2025-12-01",EventKey:"US/0000")]};
        var fx=new AccountValuation("CNY",[new(date,"USD","CNY",7m,"手工"),new(date,"HKD","CNY",0.875m,"手工")]);
        var accounts=new[]{api,ibkr};
        var net=AccountValuation.Total(accounts.Select(a=>fx.Convert(a.To,a.Currency,a.NetAssets)));
        var combined=fx.Holdings(accounts,net);
        if (!net.Complete || net.Amount!=28000 || combined.Length!=2 ||
            combined.Single(x=>x.Symbol=="US.EXAMPLE") is not {Quantity:30, NativeValue:834,ReportValue:5838,Accounts.Length:2})
            throw new Exception("跨账户持仓或统一估值错误");
        if (AccountPortfolio.Listing(new("持仓","700","STK SEHK","HKD",1))!="HK.00700" ||
            AccountPortfolio.Listing(new("持仓","EXAMPLE","OPT NASDAQ","USD",1))!=null ||
            AccountPortfolio.Listing(new("持仓","EXAMPLE","CFD NASDAQ","USD",1))!=null ||
            AccountPortfolio.Listing(new("持仓","EXAMPLE","STK","USD",1))!=null)
            throw new Exception("上市证券识别错误");
        var cross=new AccountValuation("HKD",[new(date,"USD","CNY",7m,"手工"),new(date,"HKD","CNY",0.875m,"手工")]);
        if (cross.Convert(date,"USD",1)!=8 || cross.Convert(date,"CNY",7)!=8 || cross.Convert(date.AddDays(1),"USD",1)!=null)
            throw new Exception("交叉汇率、反向汇率或日期错误");
        var conflict=new AccountValuation("CNY",[new(date,"USD","CNY",7m,"IBKR"),new(date,"USD","CNY",7.2m,"IBKR")]);
        if (conflict.Convert(date,"USD",100)!=null || AccountValuation.Total([1,null]).Complete) throw new Exception("缺率或冲突误报为完整");
        var file=api with { Key="file",Source="年度 XLSX",To=new(2025,12,31),Lines=[
            new("成交","EXAMPLE","BUY","USD",6,Time:"2025-12-01")] };
        var noId=file with {Lines=[file.Lines[0],file.Lines[0]]};
        if (AccountHistory.Merge(noId,noId).Lines.Length!=2 || AccountHistory.Merge(file,noId).Lines.Length!=2)
            throw new Exception("无编号成交多重集去重失败");
        var legacy=api with {Lines=api.Lines.Select(x=>x with {EventKey=null}).ToArray()};
        if (AccountHistory.Merge(legacy,api).Lines.Length!=4) throw new Exception("旧格式升级后重复");
        var tradesOnly=api with {To=api.To.AddDays(3),HistoryOnly=true,NetAssets=null,Lines=[
            new("成交","TEST","BUY","USD",3,Time:"2026-12-02",EventKey:"US/0002")]};
        foreach (var merged in new[]{AccountHistory.Merge(api,tradesOnly),AccountHistory.Merge(tradesOnly,api)})
            if (merged.To!=api.To || merged.Lines.Length!=5 || merged.NetAssets!=api.NetAssets)
                throw new Exception("仅含成交的报表覆盖了资产");
        var withCash=api with {Lines=[..api.Lines,new("流水","","Deposit","USD",Value:25,Time:"2025-07-01")]};
        var cash=AccountPortfolio.Combine([withCash,file with {CashYears=[]}],new(){FileLinks=new(){{"file","api"}}});
        if (cash.Accounts.Single().Lines.Single(l=>l.Section=="流水").Origin!="富途 API" ||
            !cash.Accounts.Single().Lines.Any(l=>l.Section=="成交" && l.Origin=="年度 XLSX"))
            throw new Exception("缺少年报资金表时应保留 API 流水及逐笔来源");
        var pending=AccountPortfolio.Combine([api,file,ibkr],new());
        var linked=AccountPortfolio.Combine([api,file,ibkr],new(){FileLinks=new(){{"file","api"}}});
        var separate=AccountPortfolio.Combine([api,file,ibkr],new(){FileLinks=new(){{"file","file"}}});
        if (pending.Unconfirmed!=1 || pending.Accounts.Length!=2 || linked.Accounts.Length!=2 ||
            separate.Accounts.Length!=3 || linked.Accounts.Single(a=>a.Key=="api").Lines.Count(x=>x.Section=="成交")!=2)
            throw new Exception("富途账户关联错误");
        Console.WriteLine("PASS 跨账户持仓、币种估值、同日交叉汇率、历史重叠与富途账户关联");
    }
}
