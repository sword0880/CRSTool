using System.Security.Cryptography;
using System.Text;
using CRS.Application;
using CRS.Domain;
using CRS.Domain.Performance;
using CRS.Infrastructure;

internal static class CrossModuleChecks
{
    private static string Key(string broker,string raw) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(broker+"/"+raw)));

    public static async Task Run(bool synthetic=false, bool includeIbkr2026=false)
    {
        int count=0,errors=0;
        if(synthetic)
        {
            await Compare("tests/fixtures/ibkr_activity.xml",2025,true);
            await Compare("tests/fixtures/ibkr_reconciliation.xml",2025,true);
        }
        else
        {
            foreach(var year in Enumerable.Range(2021,5))
                await Compare(Directory.GetFiles("Sample/FUTU",$"{year}_*.xlsx").Single(),year,false);
            await Compare("Sample/IBKR/IBKR_2025.xml",2025,true);
            if (includeIbkr2026) await Compare("Sample/IBKR/IBKR_2026.xml",2026,true);
        }
        Console.WriteLine($"三模块核对 {count} 条，差异 {errors}。");
        if(errors!=0 || count!=(synthetic?4:includeIbkr2026?1116:1016))throw new Exception($"跨模块成交核验未通过，成交 {count}，差异 {errors}。");

        async Task Compare(string file,int year,bool ib)
        {
            var input=FrozenInput.Read(file,default);
            var broker=ib?"IBKR":"FUTU";
            var perf=ib?IbkrPerformanceAdapter.Read(input,default):FutuPerformanceAdapter.Read(input,default);
            var reports=await AccountReports.FileAsync(file,default);
            var tax=new ImportData{Broker=broker};
            if(ib)tax=new IbkrXmlParser().Parse([file]);
            else
            {
                using var table=new FutuTable(input);
                new FutuTradeExcelImporter(useTaxEvidence:true).Read(input,table,tax,year,default);
            }
            var (expected, fxCount) = (synthetic, ib, year) switch
            {
                (true, _, _) => (2, 0),
                (_, true, 2025) => (146, 103),
                (_, true, 2026) => (100, 76),
                (_, false, _) => (year switch {2021=>209,2022=>42,2023=>90,2024=>106,2025=>423,
                    _=>throw new ArgumentOutOfRangeException(nameof(year))}, 0),
                _ => throw new ArgumentOutOfRangeException(nameof(year))
            };
            if(tax.Trades.Count!=expected || ib && tax.Trades.Count(t=>t.Asset=="CASH")!=fxCount)
                throw new Exception("原件成交覆盖与独立工作表不一致。");
            int index=0;
            foreach(var raw in tax.Sources.Select(s=>s.Account).Distinct())
            {
                var account=PerformanceBrokerMapping.AccountId(broker,raw);
                var snapshot=reports.Single(s=>s.Key==Key(ib?"IBKR":"FUTU-XLSX",raw));
                var rows=snapshot.Lines.Where(l=>l.Section=="成交").ToList();
                var events=perf.Events.Where(e=>e.AccountId==account && (ib?e.Id.StartsWith(account+":Trade:",StringComparison.Ordinal):e.Kind is InvestmentEventKind.Buy or InvestmentEventKind.Sell)).ToList();
                var trades=tax.Trades.Where(t=>t.Key.Account==raw).ToArray();
                int missingAccount=0,missingPerf=0;
                foreach(var t in trades)
                {
                    var buy=t.Side=="BUY";
                    var e=events.SingleOrDefault(x=>x.Id==(ib?account+":Trade:":"FUTU:")+t.Id);
                    var fx=t.Asset=="CASH";
                    var expectedKind=fx?InvestmentEventKind.FxExchange:buy?InvestmentEventKind.Buy:InvestmentEventKind.Sell;
                    var currencyMismatch=fx && rows.Any(l=>l.EventKey==Key("IBKR/成交",t.Id) && l.CommissionCurrency!=t.Key.Currency);
                    if(currencyMismatch)expectedKind=InvestmentEventKind.Unsupported;
                    if(e==null || e.Security!=t.Key.Instrument || (!ib && e.Market!=t.Key.Market) ||
                       !e.Time.EqualsExact(t.Time) || e.Currency!=t.Key.Currency || e.Quantity!=t.Quantity ||
                       e.Kind!=expectedKind ||
                       e.Amount!=(buy?-t.Gross:t.Gross) || e.Fees!=t.Fee) missingPerf++;
                    if(e!=null)events.Remove(e);
                    // 逐笔消费，防止同价同量的两笔交易误用同一行。
                    var row=rows.FirstOrDefault(l=>l.Kind==t.Side && l.Currency==t.Key.Currency &&
                        (ib?l.EventKey==Key("IBKR/成交",t.Id):l.Market==t.Key.Market && l.Symbol==t.Key.Instrument) &&
                        l.Time==t.Time.ToString(t.HasOffset?"yyyy-MM-dd HH:mm:ss zzz":"yyyy-MM-dd HH:mm:ss") &&
                        l.Quantity==(ib && !buy?-t.Quantity:t.Quantity) && l.Price==t.Price &&
                        (currencyMismatch || l.CommissionCurrency==t.Key.Currency) && l.Commission==(ib?-t.Fee:t.Fee) &&
                        l.Value==(ib && buy?-t.Gross:t.Gross));
                    if(row==null)missingAccount++;
                    else rows.Remove(row);
                }
                count+=trades.Length;
                errors+=missingPerf+missingAccount+events.Count+rows.Count;
                var result=PerformanceCalculator.Calculate(perf,new([account],snapshot.From.AddDays(ib?0:-1),snapshot.To,"USD"));
                if(result.Metrics.Any(m=>m.Id is "Twr" or "Xirr" && m.Value.HasValue))
                    throw new Exception("缺少完整估值资料的原件发布了收益率。");
                var flags=result.Issues.Select(i=>i.Code).Distinct().Order();
                Console.WriteLine($"{broker} {year} #{++index} 成交 {trades.Length} 账户差异 {missingAccount}/{rows.Count} 绩效差异 {missingPerf}/{events.Count} 待核 {string.Join(',',flags)}");
            }
            if(FrozenInput.Read(file,default).Sha256!=input.Sha256)throw new Exception("原件摘要变化。");
        }
    }
}
