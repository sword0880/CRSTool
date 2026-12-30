using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Worker.Ipc;
using System.IO;

namespace CRS.DesktopClient.ViewModels;

public partial class InvestmentAccountsViewModel
{
    private sealed record Trade(AccountSnapshot Account,AccountLine Line,int Index)
    {
        public string Source => Line.Origin??Account.Source;
        public (string Account,string? Order) Group => (Account.Key,Line.OrderKey);
    }
    private Trade[] tradeRows=[];
    private (string Account,string? Order)? focusedOrder;
    [ObservableProperty] private AccountDetail? selectedTrade;
    [ObservableProperty] private string feeHint="";
    [ObservableProperty] private string orderHint="";
    [ObservableProperty] private bool showFeeAction;
    public string FocusLabel => focusedOrder==null ? "只看同单" : "返回列表";
    private Trade? Selection => SelectedTrade is {TradeIndex:>=0} row && row.TradeIndex<tradeRows.Length
        && row.TradeIndex<Trades.Length && ReferenceEquals(Trades[row.TradeIndex],row) ? tradeRows[row.TradeIndex] : null;

    private static AccountLine FutuFill(FutuAccountRow row,string market,TransactionWindow window) =>
        new("成交",row.Symbol,row.Kind,row.Currency,row.Quantity,row.Price,row.Value,row.Cost,row.Time,
            EventKey:row.EventKey==null?null:market+"/"+row.EventKey,Market:market,OrderKey:row.OrderKey,FillWindow:window);

    private void RefreshTrades(AccountSnapshot[] accounts)
    {
        var prior=Selection;
        SelectedTrade=null;
        tradeRows=accounts.SelectMany(a=>a.Lines.Select((l,i)=>new Trade(a,l,i)).Where(t=>t.Line.Section=="成交"))
            .Where(t=>focusedOrder is {} group ? t.Group==group : Matches(t.Line))
            .OrderByDescending(t=>t.Line.Time,StringComparer.Ordinal).ThenBy(t=>t.Account.Key,StringComparer.Ordinal).ToArray();
        Trades=tradeRows.Select((t,i)=>
        {
            var l=t.Line;
            var fill=settlements[t.Account.Key].Fills[t.Index];
            var fee=fill is {Allocated:true} ? "估算 "+Format(fill.Fee,fill.Currency)
                : l.Evidence?.MissingFee==true || t.Source=="年度 XLSX" && l.Evidence==null && l.Commission==0 ? "待核对"
                : l.Commission!=null ? Format(l.Commission,l.CommissionCurrency)
                : t.Source=="富途 API" ? (l.OrderKey!=null && orderKeys.Contains((t.Account.Key,l.OrderKey))?"见订单":"待查询") : "—";
            return new AccountDetail(t.Account.Label,l.Symbol,l.Kind,l.Currency==""?"—":l.Currency,
                Format(l.Quantity),Format(l.Price),Format(l.Value is {} total?Math.Abs(total):null),Format(l.Cost),
                l.Time??"",fee,"",t.Source,i,SettlementLabel(t.Account.Key,t.Index),Format(fill?.Net,fill?.Currency));
        }).ToArray();
        TradeCount=focusedOrder!=null?$"同单 {Trades.Length} 笔":HistoryFrom>HistoryTo?"日期范围无效":$"{Trades.Length} 笔";
        if (prior?.Line.EventKey is {} id)
        {
            var index=Array.FindIndex(tradeRows,t=>t.Account.Key==prior.Account.Key && t.Line.EventKey==id && t.Source==prior.Source);
            if (index>=0) SelectedTrade=Trades[index];
        }
        UpdateFeePanel();
        OnPropertyChanged(nameof(FocusLabel));
    }

    partial void OnSelectedTradeChanged(AccountDetail? value) => UpdateFeePanel();
    private void UpdateFeePanel()
    {
        var trade=Selection;
        ShowFeeAction=trade?.Source=="富途 API";
        QueryFeeCommand.NotifyCanExecuteChanged();
        FocusOrderCommand.NotifyCanExecuteChanged();
        OrderHint="";
        FeeHint=closed ? "" : trade==null ? "选中富途 API 成交可核对订单费用。" :
            ShowFeeAction ? "可按成交编号核对订单。缺少编号或市场时请先同步历史。" :
            "报表费用按原始记录列示，缺失项显示 —。";
        if (!ShowFeeAction || trade?.Line.OrderKey is not {} key) return;
        var trades=trade.Account.Lines.Where(l=>l.Section=="成交" && l.OrderKey==key).ToArray();
        OrderHint=$"本地同单 {trades.Length} 笔";
        if (trades.All(x=>x.Quantity!=null && x.Symbol==trade.Line.Symbol))
        {
            // 未确认合约乘数时只列算式，不作为券商成交额或结算款。
            try
            {
                OrderHint+=" · 数量 "+Format(trades.Sum(x=>x.Quantity));
                if (trades.All(x=>x.Price!=null && x.Currency==trade.Line.Currency))
                    OrderHint+=" · 数量 × 成交价合计 "+Format(trades.Sum(x=>x.Quantity*x.Price),trade.Line.Currency);
            }
            catch (OverflowException) { OrderHint+=" · 数据超出计算范围"; }
        }
        var fee=trade.Account.OrderFees?.SingleOrDefault(x=>x.OrderKey==key);
        if (fee==null) { FeeHint="订单费用尚未取得。查询时会向富途重新核对该笔成交。"; return; }
        var parts=fee.Items.Length==0?"未提供分项":string.Join(" · ",fee.Items.Select(x=>x.Kind+" "+Format(x.Amount)));
        string warning;
        try { warning=fee.Items.Length>0 && fee.Items.Sum(x=>x.Amount)!=fee.Total?" · 分项与总额不符，请核对":""; }
        catch (OverflowException) { warning=" · 分项合计超出计算范围"; }
        FeeHint=$"整单费用 {Format(fee.Total,fee.Currency)} · {parts}{warning} · {fee.Checked.ToLocalTime():yyyy-MM-dd HH:mm} 核对";
        if (settlements[trade.Account.Key].Fills[trade.Index] is {Allocated:true} fill)
            FeeHint+=" · 本笔按本地成交额估算 "+Format(fill.Fee,fill.Currency);
    }

    // 成交页的筛选不改变整单范围，也不重跑或重置对账页。
    private void ResetOrderFocus() { focusedOrder=null; RefreshTrades(scopedAccounts); }
    private bool CanFocusOrder() => focusedOrder!=null || Selection?.Line.OrderKey!=null;
    [RelayCommand(CanExecute=nameof(CanFocusOrder))]
    private void FocusOrder()
    {
        focusedOrder=focusedOrder==null ? Selection?.Group : null;
        RefreshTrades(scopedAccounts);
    }

    private bool CanQueryFee() => !Busy && !Choosing && !closed &&
        Selection is {Source:"富途 API",Line:{EventKey:not null,Market:"HK" or "US"}};
    [RelayCommand(CanExecute=nameof(CanQueryFee))]
    private Task QueryFeeAsync()
    {
        if (!CanQueryFee() || Selection is not {} trade) return Task.CompletedTask;
        return Run(async token=>
        {
            var account=saved.Single(a=>a.Key==trade.Account.Key && a.Source=="富途 API");
            var line=trade.Line;
            var market=line.Market!;
            var window=line.FillWindow;
            if (window==null && AccountPortfolio.EventDate(line) is {} date) window=new(date,date);
            if (window==null) throw new CrsException("缺少成交日期，请先同步历史。");
            Status="正在核对富途授权账户…";
            var choice=await FindFutuAsync(account.Key,token);
            if (!choice.Markets.Contains(market)) throw new CrsException("当前授权没有覆盖该成交市场。");
            // 富途按更新时间分页。核对原查询窗口，只有已在本机的成交可以补记订单关系。
            var local=account.Lines.Where(l=>l.Section=="成交" && l.Market==market && l.EventKey!=null)
                .ToDictionary(l=>l.EventKey!);
            var verified=new Dictionary<string,AccountLine>();
            DateTimeOffset? stamp=null;
            string? cursor=null;
            var pages=0;
            do
            {
                token.ThrowIfCancellationRequested();
                if (++pages>600) throw new InvalidDataException();
                Status=$"正在核对富途成交 · {window} · 第 {pages} 页";
                var page=await ReadFutuPage(new(market,choice.Reference,cursor,window.From,window.To),token);
                token.ThrowIfCancellationRequested();
                RequireSuccess(page);
                stamp??=page.AsOf;
                if (page.AccountKey!=account.Key || stamp==null || page.AsOf!=stamp || page.From!=window.From ||
                    page.To!=window.To || page.Rows==null) throw new InvalidDataException();
                foreach (var row in page.Rows)
                {
                    var fill=FutuFill(row,market,window);
                    if (fill.EventKey is not {} id || !local.ContainsKey(id)) continue;
                    if (!verified.TryAdd(id,fill) && verified[id]!=fill) throw new CrsException("成交编号存在冲突，请核对富途记录。");
                }
                cursor=page.Cursor;
            } while (cursor!=null);
            if (!verified.TryGetValue(line.EventKey!,out var match) || match.OrderKey is not {} order)
                throw new CrsException("原区间未找到可核对的订单。请检查富途记录、历史覆盖及 Worker 版本。");
            var related=verified.Values.Where(l=>l.OrderKey==order).ToArray();
            foreach (var fill in related)
            {
                var prior=local[fill.EventKey!];
                if (prior.OrderKey!=null && prior.OrderKey!=order || prior with {OrderKey=order,FillWindow=window}!=fill)
                    throw new CrsException("成交内容已变更，请先核对富途记录。");
            }
            Status="正在读取富途订单费用…";
            var result=await ReadFutuPage(new("fees",choice.Reference,OrderKey:order),token);
            token.ThrowIfCancellationRequested();
            if (result.Status=="BusinessError") throw new CrsException("富途未提供该订单费用，请核对账户及品种是否支持。");
            RequireSuccess(result);
            if (result.AccountKey!=account.Key || result.AsOf!=stamp || result.Fee is not {} fee || fee.OrderKey!=order ||
                fee.Items==null || result.Cursor!=null) throw new InvalidDataException();
            var update=new OrderFee(order,fee.Currency,fee.Total,fee.Items.Select(x=>new OrderFeeItem(x.Kind,x.Amount)).ToArray(),DateTimeOffset.UtcNow);
            var delta=account with {HistoryOnly=true,Lines=related,Sync=null,OrderFees=[update]};
            await vault!.StoreAccountAsync(account.Key,delta,token);
            var accounts=await vault.ReadAccountsAsync(token);
            token.ThrowIfCancellationRequested();
            // 保留当前范围和筛选，避免重读后的账户排列变化影响选中的账户。
            var updated=accounts.Single(a=>a.Key==account.Key);
            saved=Array.ConvertAll(saved,a=>a.Key==account.Key ? updated : a);
            Refresh();
            Status="已保存整单费用。分项仅供核对，不重复计入成交和流水。";
        });
    }
}
