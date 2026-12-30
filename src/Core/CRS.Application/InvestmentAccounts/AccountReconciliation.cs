namespace CRS.Application;

public sealed record FillAmounts(decimal Gross,decimal Fee,string Currency,bool Allocated,decimal Net)
{
    public override string ToString() => "FillAmounts";
}

// 行号只在本次快照内有效。相同内容的两笔流水也必须分别匹配。
public sealed record SettlementCheck(int[] Trades,int[] Cash,string Status,string Reason,string Currency,
    decimal? Gross=null,decimal? Fees=null,decimal? Expected=null,decimal? Actual=null,bool ReportOnly=false)
{
    public decimal? Difference
    {
        get
        {
            if (Status=="币种待核") return null;
            try { return Actual-Expected; }
            catch (OverflowException) { return null; }
        }
    }
    public bool NeedsReview => Status is not ("已匹配" or "报表相符");
    public override string ToString() => Status;
}

public sealed record AccountReconciliation(FillAmounts?[] Fills,SettlementCheck[] Checks)
{
    private static decimal Money(decimal value) => decimal.Round(value,2,MidpointRounding.AwayFromZero);

    private static string? Side(AccountLine row) => row.Kind.Trim().ToUpperInvariant() switch
    {
        "BUY" or "BUY OK" or "买入" or "股票买入成交" or "买入成交" or "股票买入" => "BUY",
        "SELL" or "SELL OK" or "卖出" or "股票卖出成交" or "卖出成交" or "股票卖出" => "SELL",
        _ => null
    };

    private static string Code(AccountLine row)
    {
        var code=row.Symbol.Trim().ToUpperInvariant();
        if (code.StartsWith("HK.") || code.StartsWith("US.")) code=code[3..];
        return code.Length is >0 and <=5 && code.All(char.IsAsciiDigit) ? code.PadLeft(5,'0') : code;
    }

    private static string Venue(AccountLine line) => line.Symbol.Trim().ToUpperInvariant() switch
    {
        var s when s.StartsWith("HK.") => "HK",
        var s when s.StartsWith("US.") => "US",
        _ => line.Market switch { "HK" or "SEHK" or "HKEX" => "HK", "US" or "NASDAQ" or "NYSE" => "US", _ => "" }
    };

    public static AccountReconciliation Calculate(AccountSnapshot account)
    {
        var lines=account.Lines;
        var amounts=new FillAmounts?[lines.Length];
        var fees=(account.OrderFees??[]).ToDictionary(x=>x.OrderKey);
        string Source(int i) => lines[i].Origin??account.Source;
        var orders=Enumerable.Range(0,lines.Length).Where(i=>lines[i].Section=="成交")
            .GroupBy(i=>(Source:Source(i),Key:lines[i].OrderKey,Single:lines[i].OrderKey==null?i:-1));
        var results=new List<SettlementCheck>();
        foreach (var order in orders)
        {
            var indices=order.OrderBy(i=>lines[i].Time,StringComparer.Ordinal)
                .ThenBy(i=>lines[i].EventKey,StringComparer.Ordinal).ToArray();
            var fee=order.Key.Source=="富途 API" && order.Key.Key is {} key ? fees.GetValueOrDefault(key) : null;
            try { results.Add(Price(lines,indices,order.Key.Source,fee,amounts)); }
            catch (OverflowException)
            {
                foreach (var i in indices) amounts[i]=null;
                results.Add(new(indices,[],"待核对","金额超出计算范围",""));
            }
        }
        MatchCash(lines,amounts,results);
        return new(amounts,results.ToArray());
    }

    private static SettlementCheck Price(AccountLine[] lines,int[] ids,string source,OrderFee? order,FillAmounts?[] amounts)
    {
        var first=lines[ids[0]];
        var side=Side(first);
        var ccy=first.Currency;
        var flex=source=="Activity Flex";
        var api=source=="富途 API";
        var currencyMissing=ccy.Length==0;
        if (currencyMissing && api && order!=null) ccy=order.Currency;
        SettlementCheck Missing(string reason) => new(ids,[],"待核对",reason,ccy);
        if (side==null || Code(first)=="") return Missing("缺少证券、方向或成交状态异常");
        if (ids.Any(i=>Side(lines[i])!=side || lines[i].Symbol!=first.Symbol || lines[i].Market!=first.Market ||
            lines[i].Currency!=first.Currency)) return Missing("同单证券、市场、币种或方向不一致");
        var actualCount=ids.Count(i=>lines[i].Commission!=null && lines[i].Evidence?.MissingFee!=true);
        if (actualCount>0 && actualCount<ids.Length) return Missing("仅部分成交有分笔费用");
        var allocate=actualCount==0;
        if (allocate && order==null) return Missing(api?"待查询整单费用":"报表缺少分笔费用");
        if (ccy is not ("USD" or "HKD" or "CNY")) return Missing("缺少币种或币种暂不支持");
        if (allocate && (order!.Currency!=ccy || Money(order.Total)!=order.Total))
            return Missing("订单费用币种不同或精度超出分位");
        var weights=new decimal[ids.Length];
        var costs=new decimal[ids.Length];
        for (var n=0;n<ids.Length;n++)
        {
            var row=lines[ids[n]];
            if (row.Evidence is { } evidence)
            {
                if (evidence.Asset is not ("STK" or "ETF") || evidence.Multiplier!=1)
                    return Missing("证券类型或合约乘数未确认");
                if (evidence.GrossMismatch) return Missing("成交金额与量价不符");
                if (flex && evidence.Taxes==null) return Missing("报表缺少税费");
            }
            else if (flex || source=="年度 XLSX") return Missing("旧报表缺少结算字段，请重新导入");
            if (!allocate && row.CommissionCurrency!=ccy) return Missing("分笔费用币种缺失或不同");
            if (flex && (row.Value==null || (side=="BUY"?row.Value>=0:row.Value<=0)))
                return Missing("报表成交金额缺失或方向不符");
            if (row.Value is {} gross) weights[n]=Math.Abs(gross);
            else if (api && row.Quantity is >0 && row.Price is >0 && IsEquityCode(row))
                weights[n]=row.Quantity.Value*row.Price.Value;
            if (weights[n]<=0) return Missing("缺少有效成交额或无法确认量价口径");
            if (!allocate) costs[n]=flex ? -row.Commission!.Value-row.Evidence!.Taxes!.Value : row.Commission!.Value;
        }
        var grossTotal=weights.Sum();
        if (allocate)
        {
            // 先按来源时间和成交标识排序，逐笔四舍五入。多笔微额费用不能把尾笔分成负数。
            var remaining=Math.Abs(order!.Total);
            for (var n=0;n<ids.Length;n++)
            {
                var share=n==ids.Length-1?remaining:Math.Min(remaining,Money(Math.Abs(order.Total)*weights[n]/grossTotal));
                remaining-=share;
                costs[n]=order.Total<0?-share:share;
            }
        }
        decimal Signed(decimal gross) => side=="BUY"?-gross:gross;
        var total=costs.Sum();
        var net=Money(Signed(grossTotal)-total);
        var remainder=net;
        for (var n=0;n<ids.Length;n++)
        {
            var part=n==ids.Length-1 ? remainder : Money(Signed(weights[n])-costs[n]);
            amounts[ids[n]]=new(weights[n],costs[n],ccy,allocate,part);
            remainder-=part;
        }
        SettlementCheck Result(string status,string reason,decimal? actual=null) =>
            new(ids,[],status,reason,ccy,grossTotal,total,net,actual,actual!=null);
        if (!allocate && order!=null && (order.Currency!=ccy || order.Total!=total))
            return Result("费用差异","沿用分笔费用，合计与整单费用不符");
        if (ids.Any(i=>AccountPortfolio.EventDate(lines[i]) is null)) return Result("待核对","缺少成交日期");
        if (ids.Any(i=>AccountPortfolio.EventDate(lines[i])!=AccountPortfolio.EventDate(first)))
            return Result("待核对","同单跨日，需按实际结算批次核对");
        if (currencyMissing) return Result("币种待核","按订单费用币种试算，成交未列币种");
        if (ids.Length==1 && first.Evidence?.ReportedNet is {} reported)
            return Money(reported)==net ? Result("报表相符","与成交行净额相符，未匹配独立流水",Money(reported))
                : Result("报表差异","成交行净额与计算值不符",Money(reported));
        return Result("缺流水","未找到同证券、同方向的结算流水");
    }

    private static bool IsEquityCode(AccountLine line)
    {
        var code=Code(line);
        return Venue(line) switch
        {
            "HK"=>code.Length==5 && code.All(char.IsAsciiDigit),
            "US"=>code.Length is >0 and <=14 && char.IsAsciiLetter(code[0]) &&
                code.All(c=>char.IsAsciiLetter(c) || c is '.' or '-'),
            _=>false
        };
    }

    private static void MatchCash(AccountLine[] lines,FillAmounts?[] amounts,List<SettlementCheck> checks)
    {
        // 白名单排除出入金、利息、分红和独立费用。按账户内证券及来源日建立索引。
        var cash=Enumerable.Range(0,lines.Length).Where(i=>lines[i].Section=="流水" && Side(lines[i])!=null).ToArray();
        var byDay=cash.Where(i=>AccountPortfolio.EventDate(lines[i])!=null)
            .ToLookup(i=>(Code(lines[i]),Side(lines[i]),AccountPortfolio.EventDate(lines[i])!.Value.DayNumber));
        var candidates=new Dictionary<int,int[]>();
        var claims=new int[lines.Length];
        var exact=new Dictionary<int,int[]>();
        var ambiguous=new HashSet<int>();
        for (var n=0;n<checks.Count;n++)
        {
            var item=checks[n];
            if (item.Status is not ("缺流水" or "报表相符" or "币种待核")) continue;
            var line=lines[item.Trades[0]];
            var day=AccountPortfolio.EventDate(line)!.Value.DayNumber;
            var code=Code(line);
            var side=Side(line);
            var venue=Venue(line);
            var possible=Enumerable.Range(day,6).SelectMany(d=>byDay[(code,side,d)])
                .Where(i=>lines[i].Value!=null && (lines[i].Currency=="" || lines[i].Currency==item.Currency) &&
                    (venue=="" || Venue(lines[i])=="" || venue==Venue(lines[i]))).Take(513).ToArray();
            if (possible.Length==0) continue;
            if (possible.Length>512)
            {
                checks[n]=item with {Status="多候选",Reason="同证券流水过多，需人工核对",Actual=null,ReportOnly=false};
                continue;
            }
            candidates[n]=possible;
            var matches=possible.Where(i=>Money(lines[i].Value!.Value)==item.Expected).ToArray();
            if (matches.Length>1) ambiguous.Add(n);
            // 独立逐笔流水须与每一笔净额唯一对应，不能碰巧凑出一个合计。
            if (item.Trades.Length>1 && possible.Length>=item.Trades.Length)
            {
                var parts=item.Trades.Select(i=>amounts[i]!.Net).ToArray();
                var lookup=possible.ToLookup(i=>Money(lines[i].Value!.Value));
                if (parts.All(lookup.Contains))
                {
                    if (matches.Length!=0 || parts.Distinct().Count()!=parts.Length || parts.Any(p=>lookup[p].Count()!=1))
                        ambiguous.Add(n);
                    else matches=parts.Select(p=>lookup[p].Single()).ToArray();
                }
            }
            if (matches.Length>0 && !ambiguous.Contains(n)) exact[n]=matches;
            if (ambiguous.Contains(n)) foreach (var i in possible) claims[i]++;
            else foreach (var i in matches) claims[i]++;
        }
        // 先锁定金额完全一致且双方唯一的配对。金额不符的弱候选不能挤掉已核对的流水。
        var weakClaims=new int[lines.Length];
        foreach (var (n,possible) in candidates)
            if (!exact.ContainsKey(n) && !ambiguous.Contains(n))
                foreach (var i in possible) weakClaims[i]++;
        var used=new HashSet<int>();
        foreach (var (n,possible) in candidates)
        {
            var item=checks[n];
            var matched=exact.TryGetValue(n,out var indices);
            indices??=possible.Where(i=>claims[i]==0).ToArray();
            if (ambiguous.Contains(n) || !matched && (indices.Length!=1 || weakClaims[indices[0]]>1) ||
                matched && indices.Any(i=>claims[i]>1))
            {
                checks[n]=item with {Status="多候选",Reason="无法唯一配对，未占用流水",Actual=null,ReportOnly=false};
                continue;
            }
            var uncertain=item.Status=="币种待核" || indices.Any(i=>lines[i].Currency=="");
            var actual=indices.Sum(i=>Money(lines[i].Value!.Value));
            checks[n]=item with
            {
                Cash=indices, Actual=actual, ReportOnly=false,
                Status=uncertain?"币种待核":matched?"已匹配":"金额差异",
                Reason=uncertain?(matched?"金额相符，成交或流水缺币种":"金额不同且币种未确认"):
                    !matched?"唯一候选与预计净额不符":indices.Length>1?"各笔净额与流水逐一相符":"与结算流水净额相符"
            };
            used.UnionWith(indices);
        }
        foreach (var i in cash)
        {
            if (used.Contains(i)) continue;
            checks.Add(new([], [i],"仅流水",claims[i]+weakClaims[i]>0?"存在待核候选":"未找到可配对的成交",
                lines[i].Currency,Actual:lines[i].Value));
        }
    }
}
