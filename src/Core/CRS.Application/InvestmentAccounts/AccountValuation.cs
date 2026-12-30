using System.Globalization;
using System.Text.RegularExpressions;

namespace CRS.Application;

public sealed record AccountScopeResult(AccountSnapshot[] Accounts,int Unconfirmed,int Linked);

public static class AccountPortfolio
{
    /// <summary>已确认同一账户时保留当前资产。年报覆盖的交易年度采用原件，API 补其余区间。</summary>
    public static AccountScopeResult Combine(AccountSnapshot[] saved, AccountPreferences settings)
    {
        var apis=saved.Where(a=>a.Source=="富途 API").ToDictionary(a=>a.Key);
        if (apis.Count==0) return new(saved,0,0);
        var output=saved.Where(a=>a.Source!="年度 XLSX" && a.Source!="富途 API").ToList();
        var pending=0;
        var linked=0;
        var assigned=new HashSet<string>();
        foreach (var file in saved.Where(a=>a.Source=="年度 XLSX"))
        {
            var link=settings.FileLinks.GetValueOrDefault(file.Key);
            if (link==file.Key) { output.Add(file); continue; }
            if (link==null || !apis.TryGetValue(link,out var api) || !assigned.Add(link)) { pending++; continue; }
            linked++;
            var years=file.FileYears??[file.To.Year];
            var cashYears=AccountHistory.CashCoverage(file);
            var latest=api.To>=file.To || file.HistoryOnly ? api : file;
            bool Covered(AccountLine l) => EventDate(l) is {} day && (l.Section=="流水"?cashYears:years).Contains(day.Year);
            var apiEvents=api.Lines.Where(l=>AccountHistory.IsEvent(l) && !Covered(l));
            // 年报替换了订单中的部分成交时，不能把原整单费用全摊给余下的 API 成交。
            var replaced=api.Lines.Where(l=>l.Section=="成交" && l.OrderKey!=null && Covered(l))
                .Select(l=>l.OrderKey).ToHashSet();
            apis[link]=latest with
            {
                Key=link, Label=api.Label, Source="富途 API + 年报", Sync=api.Sync,
                OrderFees=api.OrderFees?.Where(f=>!replaced.Contains(f.OrderKey)).ToArray(),
                Lines=[..latest.Lines.Where(l=>!AccountHistory.IsEvent(l)).Select(l=>l with {Origin=latest.Source}),
                    ..apiEvents.Select(l=>l with {Origin=api.Source}),
                    ..file.Lines.Where(AccountHistory.IsEvent).Select(l=>l with {Origin=file.Source})],
                Coverage=latest.Coverage+" · 历史以 "+string.Join("、",years)+" 年报为准"
            };
        }
        return new([..output,..apis.Values],pending,linked);
    }

    public static DateOnly? EventDate(AccountLine line) => line.Time is {Length:>=10} time &&
        DateOnly.TryParseExact(time[..10],"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var d) ? d : null;

    // 仅当来源能确认上市地和证券类别时跨账户归并。ADR、期权、不同币种与无市场证据的记录不推断同一证券。
    public static string? Listing(AccountLine row)
    {
        var category=row.Kind.Trim().ToUpperInvariant().Split(' ',StringSplitOptions.RemoveEmptyEntries);
        var explicitMarket=Market(row.Market);
        var venue=explicitMarket ?? category.Select(Market).FirstOrDefault(m=>m!=null);
        var listed=category is ["STK" or "STOCK" or "ETF", ..] or ["LONG","STOCK" or "ETF"] ||
            category.Length==1 && Market(category[0])!=null;
        if (!listed || row.Quantity is <0) return null;
        var listing=ListingCode(row.Symbol,venue);
        return listing!=null && (listing.StartsWith("HK.") ? row.Currency=="HKD" : row.Currency=="USD") ? listing : null;
    }

    internal static string? ListingCode(string symbol,string? venue)
    {
        var code=symbol.Trim().ToUpperInvariant();
        if (code.StartsWith("HK.") || code.StartsWith("US."))
        {
            if (venue!=null && venue!=code[..2]) return null;
            venue=code[..2];
            code=code[3..];
        }
        if (venue=="HK" && code.Length is >0 and <=5 && code.All(char.IsAsciiDigit))
            return "HK."+code.PadLeft(5,'0');
        if (venue=="US" && Regex.IsMatch(code,@"^[A-Z][A-Z0-9.\-]{0,13}$"))
            return "US."+code;
        return null;
    }

    internal static string? Market(string? name) => name?.Trim().ToUpperInvariant() switch
    {
        "HK" or "HKEX" or "SEHK" or "XHKG" or "港股" or "香港" or "港交所" or "香港联合交易所" => "HK",
        "US" or "USA" or "美股" or "美国" or "NYSE" or "NASDAQ" or "NASDAQ.NMS" or "ISLAND" or "AMEX" or "ARCA" or "NYSEARCA" or "BATS" or "XNAS" or "XNYS" => "US",
        _ => null
    };
}

public sealed record AccountHolding(string Symbol,string Currency,string[] Accounts,decimal? Quantity,
    decimal? NativeValue,decimal? ReportValue,decimal? Weight,string Note,DateOnly Earliest,DateOnly Latest);
public sealed record AccountTotal(decimal? Amount,bool Complete);

/// <summary>按各账户资产截点分别折算。同日、同优先级汇率冲突时不拼接出一个可用数字。</summary>
public sealed class AccountValuation
{
    public string Currency { get; }
    private readonly Dictionary<(DateOnly,string,string),InvestmentRate?> quotes=new();

    public AccountValuation(string currency,IEnumerable<InvestmentRate> rates)
    {
        Currency=currency;
        foreach (var group in rates.Where(r=>r.Rate>0 && r.From!=r.To)
            .GroupBy(r=>(r.Date,Pair(r.From,r.To))))
        {
            var preferred=group.GroupBy(r=>r.Source switch { "手工"=>0, "Yahoo Finance"=>1, "IBKR"=>2, _=>3 })
                .OrderBy(g=>g.Key).First();
            var first=preferred.First();
            var conflict=preferred.Any(r=>r.From==first.From ? r.Rate!=first.Rate : Math.Abs(r.Rate*first.Rate-1)>0.000001m);
            quotes[(group.Key.Date,group.Key.Item2.Item1,group.Key.Item2.Item2)]=conflict?null:first;
        }
    }

    private static (string,string) Pair(string from,string to) =>
        string.CompareOrdinal(from,to)<0 ? (from,to) : (to,from);

    private (bool Found,decimal? Value,string Source) Direct(DateOnly date,string from,string to)
    {
        var (a,b)=Pair(from,to);
        if (!quotes.TryGetValue((date,a,b),out var quote)) return (false,null,"缺汇率");
        if (quote==null) return (true,null,"汇率冲突");
        return (true,quote.From==from ? quote.Rate : 1m/quote.Rate,quote.Source);
    }

    public (decimal? Rate,string Source) Resolve(DateOnly date,string from)
    {
        if (from==Currency) return (1m,"原币");
        if (from=="") return (null,"缺币种");
        var direct=Direct(date,from,Currency);
        if (direct.Found) return (direct.Value,direct.Source);
        foreach (var via in new[]{"CNY","USD","HKD"})
        {
            if (via==from || via==Currency) continue;
            var left=Direct(date,from,via);
            var right=Direct(date,via,Currency);
            if (left.Value!=null && right.Value!=null)
                return (left.Value*right.Value,$"{left.Source} / {right.Source} 经 {via}");
        }
        return (null,"缺当日汇率");
    }

    public decimal? Convert(DateOnly date,string from,decimal? amount) =>
        amount==null ? null : amount*Resolve(date,from).Rate;

    public static AccountTotal Total(IEnumerable<decimal?> values)
    {
        decimal? sum=null;
        var complete=true;
        foreach (var value in values)
        {
            if (value==null) complete=false;
            else sum=(sum??0)+value;
        }
        return new(sum,complete && sum!=null);
    }

    public AccountHolding[] Holdings(AccountSnapshot[] accounts, AccountTotal net)
    {
        var rows=accounts.SelectMany(a=>a.Lines.Where(l=>l.Section=="持仓").Select((line,index)=>
            (Account:a,Line:line,Index:index,Code:AccountPortfolio.Listing(line))));
        var sameDate=accounts.Select(a=>a.To).Distinct().Count()==1;
        return rows.GroupBy(x=>(x.Code,x.Line.Currency,Isolated:x.Code==null ? x.Account.Key+"#"+x.Index : ""))
            .Select(group=>
            {
                var parts=group.ToArray();
                var qty=Total(parts.Select(x=>x.Line.Quantity));
                var native=Total(parts.Select(x=>x.Line.Value));
                var converted=Total(parts.Select(x=>Convert(x.Account.To,x.Line.Currency,x.Line.Value)));
                var earliest=parts.Min(x=>x.Account.To);
                var latest=parts.Max(x=>x.Account.To);
                var notes=new List<string>();
                if (group.Key.Code==null) notes.Add("单列");
                if (!qty.Complete) notes.Add("缺数量");
                if (!native.Complete) notes.Add("缺市值");
                if (parts.Any(x=>Resolve(x.Account.To,x.Line.Currency).Rate==null)) notes.Add("汇率待核对");
                if (earliest!=latest) notes.Add("跨日期");
                return new AccountHolding(group.Key.Code??parts[0].Line.Symbol,group.Key.Currency,
                    parts.Select(x=>x.Account.Label).Distinct().ToArray(),qty.Complete?qty.Amount:null,
                    native.Complete?native.Amount:null,converted.Complete?converted.Amount:null,
                    sameDate && net.Complete && net.Amount>0 && converted.Complete ? converted.Amount/net.Amount : null,
                    string.Join(" · ",notes),earliest,latest);
            }).OrderByDescending(x=>Math.Abs(x.ReportValue??0)).ThenBy(x=>x.Symbol).ToArray();
    }
}
