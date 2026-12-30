using CRS.Application;

internal static class QuantityReviewChecks
{
    internal static void Run(AccountSnapshot template)
    {
        static void Check(bool condition,string label)
        {
            if (!condition) throw new Exception("数量核对失败 "+label);
        }
        var day=new DateOnly(2025,12,31);
        var annual=new AccountLine("成交","700","BUY","HKD",90,10,Time:"2025-12-29 10:00:00",Market:"港股");
        var first=annual with {Symbol="HK.00700",Kind="BUY OK",Quantity=40,Market="HK"};
        var last=first with {Time="2025-12-29 10:03:00",Quantity=60};
        var holding=new AccountLine("持仓","00700","港股","HKD",90,Market:"港股");
        var file=template with {Key="annual",Label="年报",Source="年度 XLSX",To=day,FileYears=[2025],
            Lines=[annual,holding],Coverage="年度文件",HistoryOnly=false};
        var api=template with {Key="api",Label="接口",Source="富途 API",To=day,HistoryOnly=false,Coverage="已同步",
            Lines=[first,last,holding with {Symbol="HK.00700",Kind="LONG STOCK",Market=null,Quantity=100}]};
        var result=AccountQuantityReview.Compare(file,api);
        Check(result.Length==2 && result.All(r=>r is {Status:"数量差异",FileQuantity:90,ApiQuantity:100,Difference:10}) &&
            result.Single(r=>r.Category=="买入").ApiRows.Length==2,"拆单和同日持仓分别少十股");
        var merged=AccountPortfolio.Combine([file,api],new(){FileLinks=new(){{file.Key,api.Key}}}).Accounts.Single();
        Check(merged.Lines.Single(x=>x.Section=="成交").Quantity==90 &&
            merged.Lines.Single(x=>x.Section=="持仓").Quantity==100,"差额不回填至正式视图");
        var equal=AccountQuantityReview.Compare(file with {Lines=[annual with {Quantity=100}]},
            api with {Lines=[last,first,first with {Time="2026-01-01"}]});
        Check(equal is [{Status:"数量相符",Difference:0,ApiRows.Length:2}],"排除年报范围外的成交");
        var unrelated=AccountQuantityReview.Compare(file,api with {To=day.AddDays(1),Lines=[
            first with {Kind="SELL OK"},first with {Time="2025-12-30"},first with {Kind="BUY CANCELLED"}]});
        Check(unrelated.All(x=>x.Difference==null) && unrelated.Count(x=>x.Status=="仅 API")==2 &&
            unrelated.Any(x=>x.Status=="截点不同") && unrelated.Any(x=>x.Status=="覆盖待核") &&
            unrelated.Any(x=>x.Status=="资料待核"),"日期方向、撤销、覆盖和异日持仓隔离");
        AccountQuantityCheck Trade(AccountLine row) =>
            AccountQuantityReview.Compare(file,api with {Lines=[row]}).Single(r=>r.Category=="买入");
        Check(Trade(first with {Quantity=90,Currency=""}) is {Status:"币种待核",Difference:0},"无币种不能报相符");
        Check(Trade(first with {Currency="USD"}) is {Status:"币种不同",Difference:null},"不同币种不得合并");
        Check(Trade(first with {Quantity=null}) is {Status:"数量待核",Difference:null},"缺量不可当作零");
        Check(Trade(first with {Quantity=89.9999m}).Difference==-0.0001m,"碎股差额与方向");
        var coverage=new TransactionCoverage("Futu/1/HK",[new(day.AddDays(-3),day)],DateTimeOffset.UtcNow);
        Check(AccountQuantityReview.Compare(file,api with {Sync=coverage,Lines=[]})
            .Single(x=>x.Category=="买入") is {Status:"仅年报",Difference:null},"已查询但缺行不补零");
        Check(AccountQuantityReview.Compare(file,api with {HistoryOnly=true}).Any(x=>x.Status=="缺持仓"),"缺持仓不与空仓混淆");
        Console.WriteLine("PASS 富途拆单数量、同日持仓、覆盖隔离、币种缺口、碎股精度和合并不重复");
    }
}
