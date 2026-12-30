using CRS.Domain;

namespace CRS.Application;

/// <summary>账户内按执行编号去重。没有编号或升级前未保留编号的记录按相同内容的出现次数对齐。</summary>
public static class AccountHistory
{
    public static bool IsEvent(AccountLine row) => row.Section is "成交" or "流水";

    public static AccountSnapshot Merge(AccountSnapshot? previous, AccountSnapshot incoming, CancellationToken token=default)
    {
        if (previous!=null && (previous.Key!=incoming.Key || previous.Source!=incoming.Source))
            throw new CrsException("账户或来源不一致，无法合并。");
        // 纯交易报表只补历史。明确报送的空持仓仍可更新资产。
        var latest = previous!=null && (previous.HistoryOnly!=incoming.HistoryOnly ? incoming.HistoryOnly :
            previous.To>incoming.To || previous.To==incoming.To && previous.Received>incoming.Received)
            ? previous : incoming;
        var events = new List<AccountLine>();
        var ids = new Dictionary<(string Section,string Id),int>();
        var occurrences = new Dictionary<AccountLine,Queue<int>>();
        var withoutId = new Dictionary<AccountLine,Queue<int>>();
        // 旧版未保存 Market。仅旧行缺少该字段时允许补齐，不能跨已知市场匹配。
        static AccountLine Content(AccountLine line) => line with { EventKey=null, Market=null, OrderKey=null, FillWindow=null, Evidence=null };
        static bool Conflicts(AccountLine a,AccountLine b) =>
            a.OrderKey!=null && b.OrderKey!=null && a.OrderKey!=b.OrderKey;
        static TradeEvidence? MergeEvidence(TradeEvidence? a,TradeEvidence? b)
        {
            if (a==null || b==null || a==b) return a??b;
            if (a.Asset!="" && b.Asset!="" && a.Asset!=b.Asset ||
                a.Multiplier!=null && b.Multiplier!=null && a.Multiplier!=b.Multiplier ||
                a.ReportedNet!=null && b.ReportedNet!=null && a.ReportedNet!=b.ReportedNet ||
                a.Taxes!=null && b.Taxes!=null && a.Taxes!=b.Taxes || a.GrossMismatch!=b.GrossMismatch)
                throw new CrsException("同一成交的结算依据发生变化，已保留原记录，请核对报表。");
            return new(a.Asset==""?b.Asset:a.Asset,a.Multiplier??b.Multiplier,a.Taxes??b.Taxes,
                a.ReportedNet??b.ReportedNet,a.MissingFee && b.MissingFee,a.GrossMismatch);
        }
        static AccountLine Enrich(AccountLine prior,AccountLine next) => prior with
        {
            OrderKey=next.OrderKey??prior.OrderKey, FillWindow=next.FillWindow??prior.FillWindow,
            EventKey=next.EventKey??prior.EventKey, Market=next.Market??prior.Market, Evidence=MergeEvidence(prior.Evidence,next.Evidence)
        };
        void Add(AccountLine line)
        {
            if (line.EventKey is {} id)
            {
                if (ids.TryGetValue((line.Section,id),out var index))
                {
                    var prior=events[index];
                    if (Conflicts(prior,line) || prior with { OrderKey=line.OrderKey, FillWindow=line.FillWindow, Evidence=line.Evidence }!=line)
                        throw new CrsException("同一编号的成交或流水内容有变化，已保留原记录，请核对更正报表。");
                    events[index]=Enrich(prior,line);
                    return;
                }
                ids.Add((line.Section,id),events.Count);
            }
            events.Add(line);
        }
        foreach (var row in previous?.Lines ?? [])
        {
            token.ThrowIfCancellationRequested();
            if (!IsEvent(row)) continue;
            var index=events.Count;
            Add(row);
            if (events.Count==index) continue;
            var map = row.EventKey==null ? withoutId : occurrences;
            var key = Content(row);
            if (!map.TryGetValue(key,out var queue)) map[key]=queue=new();
            queue.Enqueue(index);
        }
        // 先处理有编号的行，避免同一行被既有编号和弱匹配重复消费。
        var consumed=new HashSet<int>();
        foreach (var row in incoming.Lines.Where(IsEvent).OrderBy(r=>r.EventKey==null))
        {
            token.ThrowIfCancellationRequested();
            if (row.EventKey is {} id && ids.TryGetValue((row.Section,id),out var existing))
            {
                consumed.Add(existing);
                Add(row);
                continue;
            }
            var key = Content(row);
            int? Match(Dictionary<AccountLine,Queue<int>> map)
            {
                if (!map.TryGetValue(key,out var candidates)) return null;
                for (var n=candidates.Count;n>0;n--)
                {
                    var i=candidates.Dequeue();
                    if (consumed.Contains(i)) continue;
                    if (Conflicts(events[i],row) || row.Market!=null && events[i].Market!=null && events[i].Market!=row.Market)
                    { candidates.Enqueue(i); continue; }
                    return i;
                }
                return null;
            }
            var matched = Match(withoutId) ?? (row.EventKey==null ? Match(occurrences) : null);
            if (matched is not {} index) { Add(row); continue; }
            consumed.Add(index);
            if (row.EventKey is {} upgraded) ids.Add((row.Section,upgraded),index);
            events[index]=Enrich(events[index],row);
        }
        int[]? Years(Func<AccountSnapshot,int[]> select) => latest.Source=="年度 XLSX"
            ? new[]{previous,incoming}.OfType<AccountSnapshot>().SelectMany(select).Distinct().Order().ToArray() : null;
        var fees=previous?.OrderFees;
        if (incoming.OrderFees is {Length:>0} updates)
        {
            var orders=events.Where(x=>x.Section=="成交" && x.OrderKey!=null).Select(x=>x.OrderKey).ToHashSet();
            var byOrder=(fees??[]).ToDictionary(x=>x.OrderKey);
            foreach (var fee in updates)
            {
                if (incoming.Source!="富途 API" || !orders.Contains(fee.OrderKey))
                    throw new CrsException("订单费用未匹配到账户成交，已保留原记录。");
                if (!byOrder.TryGetValue(fee.OrderKey,out var saved) || fee.Checked>saved.Checked)
                    byOrder[fee.OrderKey]=fee;
            }
            fees=byOrder.Values.ToArray();
        }
        return latest with { Lines=[..latest.Lines.Where(x=>!IsEvent(x)),..events], OrderFees=fees,
            Sync=TransactionCoverage.Merge(previous?.Sync,incoming.Sync),
            FileYears=Years(x=>x.FileYears??[x.To.Year]), CashYears=Years(CashCoverage) };
    }

    internal static int[] CashCoverage(AccountSnapshot file) => file.CashYears ??
        (file.Coverage.Contains("缺流水") ? [] : [file.To.Year]);
}

public sealed record InvestmentRate(DateOnly Date,string From,string To,decimal Rate,string Source);
public sealed record AccountPreferences
{
    public string Currency { get; init; } = "CNY";
    public DateOnly? SyncFrom { get; init; }
    public bool SyncOnOpen { get; init; }
    public InvestmentRate[] Rates { get; init; } = [];
    // 年报键 -> API 键。值为自身表示已确认独立账户，未登记时全局视图暂不纳入可能重复的年报。
    public Dictionary<string,string> FileLinks { get; init; } = new();

    public AccountPreferences WithoutAccount(string key) => this with
    {
        FileLinks=FileLinks.Where(x=>x.Key!=key && x.Value!=key).ToDictionary()
    };
}
