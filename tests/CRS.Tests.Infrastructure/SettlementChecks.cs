using CRS.Application;

internal static class SettlementChecks
{
    internal static void Run(AccountSnapshot template)
    {
        static void Require(bool ok,string message)
        {
            if (!ok) throw new Exception(message);
        }
        var buy=new AccountLine("成交","US.TEST","BUY OK","USD",40,10,Time:"2026-01-05",Market:"US",OrderKey:"a",EventKey:"1");
        var split=buy with {Quantity=60,EventKey="2"};
        var payment=new AccountLine("流水","TEST","股票买入成交","USD",Value:-1001,Time:"2026-01-07");
        var fee=new OrderFee("a","USD",1,[new("佣金",0.75m),new("其他",0.25m)],DateTimeOffset.UtcNow);
        AccountReconciliation Run(AccountLine[] lines,OrderFee? total=null,string source="富途 API") =>
            AccountReconciliation.Calculate(template with {Lines=lines,Source=source,OrderFees=total==null?null:[total]});
        var both=Run([split,buy,payment,payment with {Kind="Withholding Tax"},payment with {Kind="出金"}],fee);
        Require(both.Checks is [{Status:"已匹配",Gross:1000,Fees:1,Expected:-1001,Actual:-1001,Difference:0,Cash:[2]}] &&
            both.Fills[0] is {Allocated:true,Fee:0.60m,Net:-600.60m} && both.Fills[1]?.Fee==0.40m,"拆单合计、符号及非交易流水隔离");
        var thirds=Run([buy with {EventKey="3"},buy,buy with {EventKey="2"}],fee);
        Require(thirds.Fills.Select(f=>f!.Fee).SequenceEqual([0.34m,0.33m,0.33m]),"尾差给稳定排序的最后成交");
        var tiny=Run(Enumerable.Range(0,10).Select(i=>buy with {EventKey=i.ToString()}).ToArray(),fee with {Total=0.05m});
        Require(tiny.Fills.Sum(x=>x!.Fee)==0.05m && tiny.Fills.All(x=>x!.Fee>=0),"微额尾差不可变为返佣");
        var ratios=Run([buy,buy with {EventKey="2",Price=30}],fee);
        Require(ratios.Fills[0]?.Fee==0.25m && ratios.Fills[1]?.Fee==0.75m,"不同成交价格按金额分摊");
        var actual=buy with {Commission=0.22m,CommissionCurrency="USD"};
        var actual2=split with {Commission=0.78m,CommissionCurrency="USD"};
        Require(Run([actual,actual2,payment],fee).Fills[0] is {Fee:0.22m,Allocated:false},"实费优先");
        Require(Run([actual,actual2,payment],fee with {Total=2}).Checks[0].Status=="费用差异","分笔与整单冲突");
        Require(Run([actual,split],fee).Checks[0].Expected==null && Run([buy,split]).Fills.All(f=>f==null),"部分费用与缺费不可补零");
        Require(Run([buy,split,payment with {Value=-1002}],fee).Checks is [{Status:"金额差异",Difference:-1}],"实际减预计");
        Require(Run([buy,split,payment with {Currency=""}],fee).Checks is [{Status:"币种待核",Difference:null}],"流水币种未知");
        Require(Run([buy with {Currency=""},split with {Currency=""},payment],fee).Checks is [{Status:"币种待核"}],"成交币种未知");
        Require(Run([buy,split,payment,payment],fee).Checks is [{Status:"多候选"},{Status:"仅流水"},{Status:"仅流水"}],"重复同额流水不得抢占");
        Require(Run([buy,split,payment with {Value=-400.4m},payment with {Value=-600.6m}],fee).Checks is
            [{Status:"已匹配",Cash.Length:2}],"两笔独立流水逐一匹配");
        var single=actual with {OrderKey=null,Quantity=100,Commission=1};
        Require(Run([single,single with {EventKey="2"},payment]).Checks.Count(c=>c.Status=="多候选")==2,"两个订单不能重复使用流水");
        Require(Run([single,single with {Quantity=110,EventKey="2"},payment,payment with {Value=-1102}]).Checks is
            [{Status:"已匹配"},{Status:"金额差异",Difference:-1}],"精确匹配先于差额候选");
        foreach (var unrelated in new[]{payment with {Time="2026-01-04"},payment with {Time="2026-01-11"},
            payment with {Currency="HKD"},payment with {Symbol="HK.TEST"},payment with {Kind="股票卖出成交"}})
            Require(Run([single,unrelated]).Checks is [{Status:"缺流水"},{Status:"仅流水"}],"币种、方向、市场和日期不得串配");
        var hk=single with {Symbol="HK.00700",Market="HK",Kind="SELL OK",Currency="HKD",CommissionCurrency="HKD"};
        Require(Run([hk,payment with {Symbol="700",Currency="HKD",Kind="股票卖出成交",Value=999}]).Checks.Single().Status=="已匹配",
            "港股补零及卖出扣费");
        var flex=single with {Kind="SELL",Quantity=-100,Value=1000,Commission=-1,Evidence=new("STK",1,-2,997)};
        Require(Run([flex],source:"Activity Flex").Checks is [{Status:"报表相符",Fees:3,Expected:997,ReportOnly:true}],"Flex 佣金及税项原符号");
        Require(Run([flex with {Evidence=flex.Evidence with {ReportedNet=996}}],source:"Activity Flex").Checks is
            [{Status:"报表差异",Difference:-1}],"Flex 报表差额");
        Require(Run([flex with {Evidence=flex.Evidence with {Multiplier=100}}],source:"Activity Flex").Checks[0].Expected==null,"禁止套用合约");
        Require(Run([single with {Value=1000,Commission=0,Evidence=new("STK",1,0,-1000,true)}],source:"年度 XLSX")
            .Checks[0].Expected==null,"年报缺费不能等于零");
        var old=template with {Lines=[flex with {Evidence=null}]};
        var updated=AccountHistory.Merge(old,old with {Lines=[flex]});
        Require(updated.Lines is [{Evidence.ReportedNet:997}] && AccountHistory.Merge(updated,old).Lines.Single()==flex,
            "旧快照补证据不重复，旧文件不抹去证据");
        var sparse=old with {Lines=[flex with {Evidence=new("STK",null,null,null)}]};
        Require(AccountHistory.Merge(sparse,updated).Lines.Single()==flex,"缺少的结算字段可再次补齐");
        try
        {
            AccountHistory.Merge(updated,updated with {Lines=[flex with {Evidence=flex.Evidence with {ReportedNet=996}}]});
            throw new Exception("同一编号的结算冲突未拦截");
        }
        catch (CRS.Domain.CrsException) { }
        var api=template with {Key="api",Source="富途 API",Lines=[buy,split with {Time="2025-12-31"},payment],OrderFees=[fee]};
        var annual=template with {Key="annual",Source="年度 XLSX",FileYears=[2025],CashYears=[],
            Lines=[actual2 with {OrderKey=null,Time="2025-12-31",Value=600,Evidence=new("STK",1,0,-600.78m)}]};
        var linked=AccountPortfolio.Combine([api,annual],new(){FileLinks=new(){{"annual","api"}}}).Accounts.Single();
        Require(linked.OrderFees is [] && linked.Lines.Count(l=>l.Section=="成交")==2 &&
            AccountReconciliation.Calculate(linked).Checks.Any(c=>c.Status=="待核对"),"关联年报后不能将跨年订单费用摊给剩余成交");
        Console.WriteLine("PASS 分笔实费、订单分摊与尾差、单笔及拆单结算、歧义隔离、净额差异和旧记录补充");
    }
}
