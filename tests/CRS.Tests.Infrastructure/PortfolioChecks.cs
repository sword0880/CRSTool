using CRS.Application;

internal static class PortfolioChecks
{
    public static void Run(AccountSnapshot ibkr)
    {
        var date=ibkr.To;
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
        var pending=AccountPortfolio.Combine([api,file,ibkr],new());
        var linked=AccountPortfolio.Combine([api,file,ibkr],new(){FileLinks=new(){{"file","api"}}});
        var separate=AccountPortfolio.Combine([api,file,ibkr],new(){FileLinks=new(){{"file","file"}}});
        if (pending.Unconfirmed!=1 || pending.Accounts.Length!=2 || linked.Accounts.Length!=2 ||
            separate.Accounts.Length!=3 || linked.Accounts.Single(a=>a.Key=="api").Lines.Count(x=>x.Section=="成交")!=2)
            throw new Exception("富途账户关联错误");
        Console.WriteLine("PASS 跨账户持仓、币种估值、同日交叉汇率、历史重叠与富途账户关联");
    }
}
