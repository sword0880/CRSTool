namespace CRS.Application;

/// <summary>同一富途账户两个来源的只读数量核对。证据来自合并前的原始行。</summary>
public sealed record AccountQuantityCheck(string FileLabel,string ApiLabel,DateOnly? Day,string Symbol,
    string Category,string Currency,decimal? FileQuantity,decimal? ApiQuantity,decimal? Difference,
    string Status,string Reason,AccountLine[] FileRows,AccountLine[] ApiRows)
{
    public bool NeedsReview => Status!="数量相符";
    public override string ToString() => Status;
}

public static class AccountQuantityReview
{
    private readonly record struct GroupKey(DateOnly Day,string Listing,string Category);
    private sealed class Pair
    {
        public List<AccountLine> File { get; }=[];
        public List<AccountLine> Api { get; }=[];
    }

    // 同一上市证券下先按方向和来源日期归组。年报与接口的拆单粒度可以不同。
    public static AccountQuantityCheck[] Compare(AccountSnapshot file,AccountSnapshot api)
    {
        if (file.Source!="年度 XLSX" || api.Source!="富途 API" || file.Key==api.Key)
            throw new ArgumentException("需要已关联的富途年报与 API 快照。");
        var results=new List<AccountQuantityCheck>();
        var groups=new Dictionary<GroupKey,Pair>();
        var years=(file.FileYears??[file.To.Year]).ToHashSet();
        var positions=!file.HistoryOnly && !api.HistoryOnly && !file.Coverage.Contains("缺持仓") &&
            !api.Coverage.Contains("缺持仓");
        var sameDay=file.To==api.To;
        if (!positions || !sameDay)
            results.Add(new(file.Label,api.Label,null,"—","持仓","",null,null,null,
                !positions?"缺持仓":"截点不同",
                $"年报 {file.To:yyyy-MM-dd}，API {api.To:yyyy-MM-dd}。仅核对两侧均有持仓栏目且快照日期相同的记录。",[],[]));

        Collect(file,true);
        Collect(api,false);
        foreach (var (key,pair) in groups)
        {
            var a=pair.File.ToArray();
            var b=pair.Api.ToArray();
            var ccy=a.Concat(b).Select(l=>l.Currency).Where(c=>c!="").Distinct().ToArray();
            var unknown=a.Concat(b).Any(l=>l.Currency=="");
            var category=key.Category;
            var isPosition=category=="持仓";
            decimal? annual=null,online=null,difference=null;
            void Add(string status,string reason) => results.Add(new(file.Label,api.Label,key.Day,key.Listing,
                category,string.Join("/",ccy),annual,online,difference,status,reason,a,b));
            try
            {
                annual=Total(a,isPosition);
                online=Total(b,isPosition);
                if (ccy.Length>1)
                {
                    Add("币种不同","两个来源的币种不一致，请核对上市市场与交易通道。");
                    continue;
                }
                if (a.Length==0 || b.Length==0)
                {
                    if (!isPosition && b.Length==0 && !Queried(api.Sync,key))
                        Add("覆盖待核","API 未记录该市场当日的完整查询区间。请核对授权市场与历史同步起点。");
                    else Add(a.Length==0?"仅 API":"仅年报","另一来源没有同日同方向的对应记录。请核对覆盖范围、来源时区和原件。");
                    continue;
                }
                if (!annual.HasValue || !online.HasValue)
                {
                    Add("数量待核","缺少有效数量，不能按零计算。");
                    continue;
                }
                difference=online-annual;
                var hint=unknown?"部分记录未列币种，按相同上市代码比较股数。":"";
                if (difference!=0)
                    Add("数量差异",hint+(isPosition?"同日持仓快照不同，请核对截点、转仓和公司行动。":
                        "请核对成交拆单、历史覆盖和两侧来源日期。"));
                else if (unknown) Add("币种待核",hint+"股数相同，仍需确认币种。");
                else Add("数量相符",isPosition?"同日快照数量相同，未核对成本和市值。":"同日同方向合计数量相同，未认定逐笔成交完全一致。");
            }
            catch (OverflowException) { Add("数量待核","数量超出计算范围。"); }
        }
        return results.ToArray();

        void Collect(AccountSnapshot source,bool annual)
        {
            foreach (var row in source.Lines)
            {
                var position=row.Section=="持仓";
                if (position ? !positions || !sameDay : row.Section!="成交") continue;
                var day=position ? source.To : AccountPortfolio.EventDate(row);
                if (!position && day.HasValue && !years.Contains(day.Value.Year)) continue;
                var category=position?"持仓":row.Kind.Trim().ToUpperInvariant() switch
                {
                    "BUY" or "BUY OK"=>"买入", "SELL" or "SELL OK"=>"卖出", _=>"成交"
                };
                var listing=Listing(row,position);
                if (day==null || listing==null || category=="成交")
                {
                    results.Add(new(file.Label,api.Label,day,row.Symbol,category,row.Currency,
                        annual?row.Quantity:null,annual?null:row.Quantity,null,"资料待核",
                        day==null?"来源日期缺失。":listing==null?"证券类别、交易市场或代码无法可靠识别。":"成交状态或方向无法确认。",
                        annual?[row]:[],annual?[]:[row]));
                    continue;
                }
                var key=new GroupKey(day.Value,listing,category);
                if (!groups.TryGetValue(key,out var pair)) groups[key]=pair=new();
                (annual?pair.File:pair.Api).Add(row);
            }
        }
    }

    private static bool Queried(TransactionCoverage? sync,GroupKey key) =>
        sync!=null && sync.Partition.Split('/').Skip(2).Contains(key.Listing[..2]) &&
        sync.Windows.Any(window=>window.From<=key.Day && key.Day<=window.To);

    private static decimal? Total(AccountLine[] lines,bool positions) =>
        lines.Length==0 || lines.Any(l=>l.Quantity is null or <0 || !positions && l.Quantity==0)
            ? null : lines.Sum(l=>l.Quantity);

    private static string? Listing(AccountLine row,bool position)
    {
        if (position) return AccountPortfolio.Listing(row);
        if (row.Evidence is {} evidence && (evidence.Asset is not ("STK" or "ETF") || evidence.Multiplier!=1))
            return null;
        // 仅用于构造市场和上市代码，不为成交补写或推断币种。
        var market=AccountPortfolio.Market(row.Market);
        if (market==null && !string.IsNullOrWhiteSpace(row.Market)) return null;
        return AccountPortfolio.ListingCode(row.Symbol,market);
    }
}
