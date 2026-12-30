using System.Security.Cryptography;
using System.Text;
using CRS.Application;
using CRS.Application.Abstractions;
using CRS.Domain;
using static CRS.Infrastructure.XmlFields;

namespace CRS.Infrastructure;

public static class AccountReports
{
    public static Task<AccountSnapshot[]> FileAsync(string path, CancellationToken token) => Task.Run(() =>
    {
        var input = FrozenInput.Read(path,token);
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".xlsx" => Futu(input,token),
            ".xml" => Ibkr(input,token),
            _ => throw new CrsException("请选择 Activity Flex XML 或富途年度交易工作簿。")
        };
    },token);

    // 设置页只做小范围连接测试，投资账户页按计划传入明确的报表区间。
    public static Task<AccountSnapshot[]> DownloadAsync(IbkrFlexCredential credential, CancellationToken token)
    {
        var end=DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
        return DownloadAsync(credential,new(end.AddDays(-2),end),token);
    }

    public static async Task<AccountSnapshot[]> DownloadAsync(IbkrFlexCredential credential, TransactionWindow window, CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false })
            { Timeout=TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CRS/1.0");
        var bytes = await new FlexClient(client).DownloadAsync(IbkrFlexEdit.ValidQueryId(credential.QueryId),
            IbkrFlexEdit.ValidToken(credential.Token),window.From,window.To,token).ConfigureAwait(false);
        try { return Ibkr(FrozenInput.FromBytes("Activity.xml",bytes),token); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static async Task<InvestmentRate[]> DownloadRatesAsync(DateOnly day,CancellationToken token)
    {
        if (day.Year<2000 || day>DateOnly.FromDateTime(DateTime.Today))
            throw new CrsException("请选择有效的估值日期。");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        async Task<InvestmentRate> Download(string from)
        {
            var response=await YahooPerformanceMarketData.FetchFxAsync(from,"CNY",day,day,timeout.Token).ConfigureAwait(false);
            var quotes=response.Quotes.Where(q=>q.Date==day).Select(q=>q.Close).Distinct().ToArray();
            if (quotes.Length!=1) throw new CrsException("当日没有唯一有效的汇率，未沿用其他日期。可手工补录。");
            return new(day,from,"CNY",quotes[0],"Yahoo Finance");
        }
        try { return await Task.WhenAll(Download("USD"),Download("HKD")).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { throw new CrsException("未能取得当日两组公开汇率。已保留原数据，可核对日期后手工补录。"); }
    }

    private static string Key(string broker,string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(broker+"/"+id)));
    private static string Mask(string id) => "••••" + (id.Length > 4 ? id[^4..] : "");
    private static decimal? Amount(BrokerSourceRecord row,string name) => Optional(row,name)=="" ? null : Number(row,name);

    private static AccountSnapshot[] Ibkr(FrozenInput input,CancellationToken token)
    {
        var statements = IbkrSourceReader.Read(input,token).Root.Section("FlexStatements")!;
        var snapshots = new List<AccountSnapshot>();
        foreach (var s in statements.Rows("FlexStatement"))
        {
            token.ThrowIfCancellationRequested();
            var id = Required(s,"accountId");
            var from = Date(Required(s,"fromDate"));
            var to = Date(Required(s,"toDate"));
            if (from > to) throw new CrsException("IBKR 报表日期范围无效。");
            var lines = new List<AccountLine>();
            var gaps = new List<string>();
            var seen = new Dictionary<string,AccountLine>();
            var currency = s.Section("AccountInformation") is {} info ? Optional(info,"currency") : "";
            if (currency.Length!=3) { gaps.Add("基础币"); currency=""; }
            decimal? nav = null;
            var rates = new HashSet<InvestmentRate>();
            void Rate(string fromCurrency,string toCurrency,decimal? rate)
            {
                if (fromCurrency.Length==3 && toCurrency.Length==3 && fromCurrency!=toCurrency && rate is >0)
                    rates.Add(new(to,fromCurrency,toCurrency,rate.Value,"IBKR"));
            }
            foreach (var section in s.Rows())
            {
                Verify(section);
                foreach (var row in section.Rows())
                {
                    token.ThrowIfCancellationRequested();
                    Verify(row);
                    var ccy = Optional(row,"currency");
                    var symbol = Optional(row,"symbol");
                    var detail = Optional(row,"levelOfDetail").ToUpperInvariant();
                    var time = Optional(row,"dateTime",Optional(row,"tradeDate",Optional(row,"reportDate")));
                    if (time!="" && (row.Name=="Trade" && detail=="EXECUTION" || row.Name=="CashTransaction" && detail=="DETAIL"))
                    {
                        var (stamp,offset) = Time(time);
                        time = stamp.ToString(time.Length<=10 ? "yyyy-MM-dd" : offset ? "yyyy-MM-dd HH:mm:ss zzz" : "yyyy-MM-dd HH:mm:ss");
                    }
                    switch (section.Name,row.Name)
                    {
                        case ("EquitySummaryInBase","EquitySummaryByReportDateInBase") when
                            Optional(row,"reportDate")!="" && Date(Required(row,"reportDate"))==to:
                            nav = Amount(row,"total");
                            break;
                        case ("ConversionRates","ConversionRate") when Optional(row,"reportDate")!="" &&
                            Date(Required(row,"reportDate"))==to:
                            Rate(Optional(row,"fromCurrency"),Optional(row,"toCurrency"),Amount(row,"rate"));
                            break;
                        case ("OpenPositions","OpenPosition" or "OpenPositionsSummary") when detail=="SUMMARY":
                            if (Optional(row,"reportDate")!="" && Date(Required(row,"reportDate"))!=to) break;
                            Rate(ccy,currency,Amount(row,"fxRateToBase"));
                            lines.Add(new("持仓",symbol,Optional(row,"assetCategory")+" "+Optional(row,"listingExchange"),ccy,
                                Amount(row,"position"),Amount(row,"markPrice"),Amount(row,"positionValue"),Amount(row,"costBasisPrice"),Market:Optional(row,"listingExchange")));
                            break;
                        case ("CashReport","CashReportCurrency") when detail=="CURRENCY" && ccy!="BASE_SUMMARY":
                            lines.Add(new("余额","","期末现金",ccy,Value:Amount(row,"endingCash")));
                            break;
                        case ("Trades","Trade") when detail=="EXECUTION":
                            var corrected = Optional(row,"origTradeID") is not ("" or "0");
                            if (corrected) gaps.Add("更正成交待核对");
                            Add(Optional(row,"tradeID"),new("成交",symbol,Optional(row,"buySell")+(corrected?" · 更正":""),
                                ccy,Amount(row,"quantity"),Amount(row,"tradePrice"),Amount(row,"proceeds"),Time:time,
                                Commission:Amount(row,"ibCommission"),CommissionCurrency:Optional(row,"ibCommissionCurrency"),Market:Optional(row,"listingExchange"),
                                Evidence:new(Optional(row,"assetCategory"),Amount(row,"multiplier"),Amount(row,"taxes"),Amount(row,"netCash"))));
                            break;
                        case ("CashTransactions","CashTransaction") when detail=="DETAIL":
                            Add(Optional(row,"transactionID"),new("流水",symbol,Optional(row,"type"),ccy,Value:Amount(row,"amount"),Time:time));
                            break;
                    }
                }
            }
            void Verify(BrokerSourceRecord row)
            {
                if (Optional(row,"accountId",id)!=id) throw new CrsException("IBKR 明细账户与报表不一致，已停止读取。");
            }
            void Add(string reference,AccountLine line)
            {
                var key = line.Section+"/"+reference;
                if (reference=="") gaps.Add("部分流水或成交缺少编号");
                else if (!seen.TryAdd(key,line))
                {
                    if (seen[key]!=line) throw new CrsException("同一笔成交或流水存在冲突，请核对报表。");
                    return;
                }
                lines.Add(reference=="" ? line : line with { EventKey=Key("IBKR/"+line.Section,reference) });
            }
            void Check(string name,string section,string description)
            {
                if (s.Section(name) is not {} part || part.HasElements && !lines.Any(x=>x.Section==section)) gaps.Add(description);
            }
            Check("OpenPositions","持仓","持仓 SUMMARY");
            Check("Trades","成交","成交 EXECUTION");
            Check("CashTransactions","流水","流水 DETAIL");
            if (!lines.Any(x=>x.Section=="余额")) gaps.Add("期末现金");
            if (nav==null) gaps.Add("期末净值");
            snapshots.Add(new(Key("IBKR",id),"IBKR "+Mask(id),"Activity Flex",from,to,currency,nav,
                lines.ToArray(),gaps.Count==0 ? "已读取报表" : "待核对 · "+string.Join("、",gaps.Distinct()),DateTimeOffset.Now,rates.ToArray(),
                HistoryOnly:nav==null && s.Section("OpenPositions") is not {HasElements:false} && lines.All(AccountHistory.IsEvent),
                ExecutionSection:s.Section("Trades") is {} trades && (!trades.HasElements || lines.Any(l=>l.Section=="成交"))));
        }
        return snapshots.ToArray();
    }

    private static AccountSnapshot[] Futu(FrozenInput input,CancellationToken token)
    {
        using var table = new FutuTable(input,token);
        var accounts = table.Read("账户信息",true,"年份","账户号码","账户名称")!;
        if (accounts.Count==0) throw new CrsException("富途工作簿缺少账户记录。");
        var data = new ImportData { Broker="FUTU" };
        new FutuTradeExcelImporter().Read(input,table,data,FutuFields.Year(accounts[0]["年份"]),token);
        // 只使用同账户、同市场、同币种和同数量的唯一期末原件市值，缺少列时不猜测价格。
        var values=(table.Read("持仓总览",false)??[]).Where(r=>r["时期类型"]=="期末" && r["品类"]=="证券")
            .ToLookup(r=>(FutuFields.Key("FUTU:"+r["账户号码"],r["代码名称"],r["币种"],r["交易所/市场"]),
                FutuFields.Date(r["日期"]),FutuFields.Money(r["数量/面值"],"数量/面值")));
        var result = new List<AccountSnapshot>();
        var amounts=data.TradeAmountChecks.ToDictionary(x=>x.TradeId);
        var missingFees=data.Issues.Where(i=>i.Code=="MISSING_TRADE_FEES").Select(i=>i.RecordId).ToHashSet();
        foreach (var source in data.Sources)
        {
            token.ThrowIfCancellationRequested();
            var id = source.Account;
            var lines = new List<AccountLine>();
            foreach (var p in data.Positions.Where(x=>x.Key.Account==id && x.Date==source.End))
            {
                var matches=values[(p.Key,p.Date,p.Quantity)].Take(2).ToArray();
                var value=matches.Length==1 ? FutuFields.OptionalMoney(matches[0]["市值"],"期末市值") : null;
                lines.Add(new("持仓",p.Key.Instrument,p.Key.Market,p.Key.Currency,p.Quantity,Value:value,Market:p.Key.Market));
            }
            foreach (var t in data.Trades.Where(x=>x.Key.Account==id))
            {
                var check=amounts[t.Id];
                lines.Add(new("成交",t.Key.Instrument,t.Side,t.Key.Currency,t.Quantity,t.Price,t.Gross,
                    Time:t.Time.ToString(t.HasOffset ? "yyyy-MM-dd HH:mm:ss zzz" : "yyyy-MM-dd HH:mm:ss"),Commission:t.Fee,CommissionCurrency:t.Key.Currency,Market:t.Key.Market,
                    Evidence:new(t.Asset,1,0,check.ReportedNet,missingFees.Contains(t.Id),
                        check.ReportedGross is {} gross && Math.Abs(check.ExpectedGross-gross)>0.01m)));
            }
            foreach (var f in data.FundMovements.Where(x=>x.Account==id))
                lines.Add(new("流水",f.Symbol,f.Type,f.Currency,Value:f.Amount,Time:f.Date.ToString("yyyy-MM-dd")));
            foreach (var c in data.CashChecks.Where(x=>x.Account==id))
                lines.Add(new("余额","","期末现金",c.Currency,Value:c.ReportedEnding));
            var gaps = "年度文件 · 无统一净值"+(lines.Any(x=>x.Section=="持仓" && x.Value==null)?" · 市值不全":"") + (source.HasPositions?"":" · 缺持仓") +
                (source.HasCash?"":" · 缺流水") + (data.Issues.Count>0?" · 部分记录待核对":"");
            result.Add(new(Key("FUTU-XLSX",id),"富途 "+Mask(id.Replace("FUTU:","")),"年度 XLSX",source.Start,source.End,
                "",null,lines.ToArray(),gaps,DateTimeOffset.Now,CashYears:source.HasCash?[source.End.Year]:[],
                HistoryOnly:!source.HasPositions && lines.All(AccountHistory.IsEvent)));
        }
        return result.ToArray();
    }
}
